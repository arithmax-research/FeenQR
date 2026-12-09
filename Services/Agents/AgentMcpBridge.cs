#nullable enable

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuantResearchAgent.Services.DataPlatform;

namespace QuantResearchAgent.Services.Agents;

/// <summary>
/// AsyncLocal execution flag propagating across await/thread-pool boundaries during agent MCP dispatch,
/// modeled on Fincept's ScopedCallFlags.
/// </summary>
public static class AgentExecutionScope
{
    private static readonly AsyncLocal<bool> InAgentDispatch = new();

    public static bool IsInAgentDispatch => InAgentDispatch.Value;

    public static IDisposable Enter()
    {
        bool prior = InAgentDispatch.Value;
        InAgentDispatch.Value = true;
        return new ScopeRestore(prior);
    }

    private sealed class ScopeRestore : IDisposable
    {
        private readonly bool _prior;
        private int _disposed;

        public ScopeRestore(bool prior) => _prior = prior;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                InAgentDispatch.Value = _prior;
            }
        }
    }
}

public enum ToolRiskClass
{
    Normal,
    Destructive,
    Blocked
}

public sealed record McpToolDescriptor(
    string Name,
    string Description,
    ToolRiskClass RiskClass = ToolRiskClass.Normal,
    string InputSchemaJson = "{}");

public sealed record McpRunHandle(
    string RunId,
    string Token,
    string? DestructiveToken,
    HashSet<string>? AllowedTools);

public sealed record McpDispatchResult(
    bool Allowed,
    bool Success,
    string? OutputJson = null,
    string? RefId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Capability-scoped MCP dispatch bridge modeled on Fincept's TerminalMcpBridge.h:
/// - Per-run cryptographic X-MCP-Token + separate DestructiveToken
/// - Constant-time token checks enforced at dispatch boundary (never just catalog listing)
/// - Propagates AgentExecutionScope across async continuations
/// - Shapes tool outputs through ToolResultStore (24 KB budget + overflow ref)
/// - Registers built-in read_result, job_status, and connector_meta tools
/// </summary>
public sealed class AgentMcpBridge
{
    private delegate Task<string> RunAwareToolHandler(McpRunHandle run, JsonElement args, CancellationToken ct);

    private sealed record RegisteredTool(McpToolDescriptor Descriptor, RunAwareToolHandler Handler);

    private readonly object _sync = new();
    private readonly ToolResultStore _resultStore;
    private readonly AgentJobRegistry _jobRegistry;
    private readonly ConnectorCatalogService? _connectors;
    private readonly Dictionary<string, RegisteredTool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, McpRunHandle> _runs = new(StringComparer.Ordinal);

    public AgentMcpBridge(
        ToolResultStore resultStore,
        AgentJobRegistry jobRegistry,
        ConnectorCatalogService? connectors = null)
    {
        _resultStore = resultStore;
        _jobRegistry = jobRegistry;
        _connectors = connectors;
        RegisterBuiltInTools();
    }

    public void RegisterTool(McpToolDescriptor descriptor, Func<JsonElement, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(handler);
        lock (_sync)
        {
            _tools[descriptor.Name] = new RegisteredTool(descriptor, (_, args, ct) => handler(args, ct));
        }
    }

    public McpRunHandle BeginRun(IEnumerable<string>? allowedTools = null, bool allowDestructive = false)
    {
        string runId = $"run_{Guid.NewGuid():N}"[..12];
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        string? destructiveToken = allowDestructive
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : null;

        HashSet<string>? allowedSet = allowedTools != null
            ? new HashSet<string>(allowedTools, StringComparer.OrdinalIgnoreCase)
            : null;

        var handle = new McpRunHandle(runId, token, destructiveToken, allowedSet);
        lock (_sync)
        {
            _runs[runId] = handle;
        }
        return handle;
    }

    public void EndRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return;
        lock (_sync)
        {
            _runs.Remove(runId);
        }
    }

    public IReadOnlyList<McpToolDescriptor> ListToolsForRun(string token)
    {
        var run = ValidateRunToken(token);
        if (run == null) return Array.Empty<McpToolDescriptor>();

        lock (_sync)
        {
            return _tools.Values
                .Select(t => t.Descriptor)
                .Where(d => d.RiskClass != ToolRiskClass.Blocked)
                .Where(d => run.AllowedTools == null || run.AllowedTools.Contains(d.Name))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public async Task<McpDispatchResult> DispatchAsync(
        string token,
        string toolName,
        JsonElement args,
        string? destructiveToken = null,
        CancellationToken ct = default)
    {
        var run = ValidateRunToken(token);
        if (run == null)
        {
            return new McpDispatchResult(false, false, ErrorCode: "INVALID_TOKEN", ErrorMessage: "Invalid or revoked MCP run token.");
        }

        RegisteredTool? tool;
        lock (_sync)
        {
            _tools.TryGetValue(toolName, out tool);
        }

        if (tool == null)
        {
            return new McpDispatchResult(false, false, ErrorCode: "UNKNOWN_TOOL", ErrorMessage: $"Tool '{toolName}' is not registered.");
        }

        if (tool.Descriptor.RiskClass == ToolRiskClass.Blocked)
        {
            return new McpDispatchResult(false, false, ErrorCode: "TOOL_BLOCKED", ErrorMessage: $"Tool '{toolName}' is blocked by security policy.");
        }

        if (run.AllowedTools != null && !run.AllowedTools.Contains(tool.Descriptor.Name))
        {
            return new McpDispatchResult(false, false, ErrorCode: "TOOL_NOT_ALLOWED", ErrorMessage: $"Tool '{toolName}' is outside this run's allowlist.");
        }

        if (tool.Descriptor.RiskClass == ToolRiskClass.Destructive)
        {
            if (string.IsNullOrEmpty(run.DestructiveToken) ||
                string.IsNullOrEmpty(destructiveToken) ||
                !ConstantTimeEquals(destructiveToken, run.DestructiveToken))
            {
                return new McpDispatchResult(false, false, ErrorCode: "DESTRUCTIVE_NOT_AUTHORIZED",
                    ErrorMessage: $"Tool '{toolName}' requires a valid destructive capability token.");
            }
        }

        try
        {
            string rawOutput;
            using (AgentExecutionScope.Enter())
            {
                rawOutput = await tool.Handler(run, args, ct);
            }

            // Do not re-shrink read_result pages (avoids wrapping paged reads)
            if (string.Equals(tool.Descriptor.Name, "read_result", StringComparison.OrdinalIgnoreCase))
            {
                return new McpDispatchResult(true, true, OutputJson: rawOutput);
            }

            var shaped = _resultStore.ShapeAndStore(rawOutput);
            return new McpDispatchResult(true, true, OutputJson: shaped.Json, RefId: shaped.RefId);
        }
        catch (OperationCanceledException)
        {
            return new McpDispatchResult(true, false, ErrorCode: "CANCELLED", ErrorMessage: "Tool execution cancelled.");
        }
        catch (Exception ex)
        {
            return new McpDispatchResult(true, false, ErrorCode: "EXECUTION_ERROR", ErrorMessage: ex.Message);
        }
    }

    private McpRunHandle? ValidateRunToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        List<McpRunHandle> snapshot;
        lock (_sync)
        {
            snapshot = _runs.Values.ToList();
        }

        McpRunHandle? matched = null;
        foreach (var candidate in snapshot)
        {
            if (ConstantTimeEquals(token, candidate.Token))
            {
                matched = candidate;
            }
        }
        return matched;
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private void RegisterBuiltInTools()
    {
        lock (_sync)
        {
            _tools["read_result"] = new RegisteredTool(
                new McpToolDescriptor("read_result", "Read a page of an oversized tool result by refId.", ToolRiskClass.Normal),
                (_, args, _) =>
                {
                    string refId = args.TryGetProperty("refId", out var r) ? r.GetString() ?? "" : "";
                    int offset = args.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0;
                    int limit = args.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 8192;
                    var page = _resultStore.ReadPage(refId, offset, limit);
                    if (page == null)
                        return Task.FromResult(JsonSerializer.Serialize(new { error = $"Result ref '{refId}' not found or expired." }));
                    return Task.FromResult(JsonSerializer.Serialize(page));
                });

            _tools["job_status"] = new RegisteredTool(
                new McpToolDescriptor("job_status", "Long-poll status of an async job owned by this run.", ToolRiskClass.Normal),
                async (run, args, ct) =>
                {
                    string jobId = args.TryGetProperty("jobId", out var j) ? j.GetString() ?? "" : "";
                    int waitSec = args.TryGetProperty("waitSeconds", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0;
                    var snap = await _jobRegistry.WaitForStatusAsync(jobId, run.RunId, TimeSpan.FromSeconds(waitSec), ct);
                    if (snap == null)
                        return JsonSerializer.Serialize(new { error = $"Job '{jobId}' not found for this owner." });
                    return JsonSerializer.Serialize(snap);
                });

            _tools["connector_meta"] = new RegisteredTool(
                new McpToolDescriptor("connector_meta", "Single meta-tool to search, inspect, or run non-broken data connectors.", ToolRiskClass.Normal),
                async (_, args, ct) =>
                {
                    if (_connectors == null)
                        return JsonSerializer.Serialize(new { error = "Connector catalog not attached." });

                    string action = args.TryGetProperty("action", out var a) ? (a.GetString() ?? "search").ToLowerInvariant() : "search";
                    string name = args.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";

                    if (action == "search")
                    {
                        string q = args.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
                        var list = _connectors.ListForAgent()
                            .Where(c => string.IsNullOrWhiteSpace(q) ||
                                        c.Descriptor.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                        c.Descriptor.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
                            .Select(c => new
                            {
                                c.Descriptor.Name,
                                c.Descriptor.DisplayName,
                                c.Descriptor.Category,
                                keyStatus = c.KeyStatus.ToString(),
                                commands = c.Descriptor.Commands.Select(cmd => cmd.Name),
                            });
                        return JsonSerializer.Serialize(list);
                    }

                    if (action == "info")
                    {
                        if (_connectors.TryGetDescriptor(name, out var desc) && !desc.Broken)
                            return JsonSerializer.Serialize(desc);
                        return JsonSerializer.Serialize(new { error = $"Connector '{name}' unavailable." });
                    }

                    if (action == "run")
                    {
                        string cmd = args.TryGetProperty("command", out var cEl) ? cEl.GetString() ?? "" : "";
                        var runArgs = new Dictionary<string, string?>(StringComparer.Ordinal);
                        if (args.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in argsEl.EnumerateObject())
                            {
                                runArgs[prop.Name] = prop.Value.ToString();
                            }
                        }
                        var res = await _connectors.RunAsync(name, cmd, runArgs, ct);
                        return JsonSerializer.Serialize(res);
                    }

                    return JsonSerializer.Serialize(new { error = $"Unsupported connector_meta action '{action}'." });
                });
        }
    }
}
