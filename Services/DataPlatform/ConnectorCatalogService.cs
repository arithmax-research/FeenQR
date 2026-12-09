#nullable enable

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Services.Security;
using QuantResearchAgent.Services.Storage;

namespace QuantResearchAgent.Services.DataPlatform;

public sealed record ConnectorArgSpec(
    string Name,
    string Type = "string",
    bool Required = false,
    string? Default = null,
    List<string>? Choices = null,
    string? Description = null);

public sealed record ConnectorCommandSpec(
    string Name,
    string Description,
    List<ConnectorArgSpec> Args);

public sealed record ConnectorDescriptor(
    string Name,
    string DisplayName,
    string Category,
    List<ConnectorCommandSpec> Commands,
    List<string> EnvKeys,
    bool KeyRequired,
    int TtlSeconds = 300,
    bool Broken = false,
    string? BrokenReason = null,
    string? SampleCommand = null);

public sealed record ConnectorStatusRow(
    ConnectorDescriptor Descriptor,
    KeyPresence KeyStatus);

public delegate Task<TabularResult> ConnectorHandler(
    string command,
    IReadOnlyDictionary<string, string?> args,
    CancellationToken ct);

/// <summary>
/// Declarative data connector catalog modeled on Fincept's ConnectorCatalog.h + ConnectorService.h:
/// - Single catalog driving UI discovery, agent/MCP tool lists, and workflow data nodes
/// - Filters Broken=true connectors from ListForAgent() while preserving manual inspection
/// - Deterministic SHA-1 args hash into SqliteCacheStore
/// - Reference-counted in-flight request deduplication (cancels upstream only when last waiter cancels)
/// - Closed-set SourceError normalization with regex secret scrubbing
/// </summary>
public sealed class ConnectorCatalogService
{
    private const int CacheSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SqliteCacheStore _cacheStore;
    private readonly SecureCredentialVault _vault;
    private readonly ILogger<ConnectorCatalogService>? _logger;

    private readonly object _sync = new();
    private readonly Dictionary<string, ConnectorEntry> _connectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InFlightEntry> _inFlight = new(StringComparer.Ordinal);

    private sealed class ConnectorEntry
    {
        public ConnectorDescriptor Descriptor { get; set; }
        public ConnectorHandler? Handler { get; set; }

        public ConnectorEntry(ConnectorDescriptor descriptor, ConnectorHandler? handler)
        {
            Descriptor = descriptor;
            Handler = handler;
        }
    }

    private sealed class InFlightEntry
    {
        public int WaiterCount;
        public CancellationTokenSource SharedCts { get; } = new();
        public Task<TabularResult> Task { get; set; } = default!;
    }

    public ConnectorCatalogService(
        SqliteCacheStore cacheStore,
        SecureCredentialVault vault,
        ILogger<ConnectorCatalogService>? logger = null)
    {
        _cacheStore = cacheStore;
        _vault = vault;
        _logger = logger;
        RegisterBuiltInDescriptors();
    }

    public void RegisterConnector(ConnectorDescriptor descriptor, ConnectorHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_sync)
        {
            if (_connectors.TryGetValue(descriptor.Name, out var existing))
            {
                existing.Descriptor = descriptor;
                if (handler != null) existing.Handler = handler;
            }
            else
            {
                _connectors[descriptor.Name] = new ConnectorEntry(descriptor, handler);
            }
        }
    }

    public void AttachHandler(string connectorName, ConnectorHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_sync)
        {
            if (_connectors.TryGetValue(connectorName, out var existing))
            {
                existing.Handler = handler;
            }
        }
    }

    public IReadOnlyList<ConnectorStatusRow> ListAll()
    {
        List<ConnectorDescriptor> descriptors;
        lock (_sync)
        {
            descriptors = _connectors.Values.Select(c => c.Descriptor).OrderBy(d => d.Category).ThenBy(d => d.Name).ToList();
        }

        return descriptors
            .Select(d => new ConnectorStatusRow(d, _vault.CheckKeys(d.EnvKeys, d.KeyRequired)))
            .ToList();
    }

    public IReadOnlyList<ConnectorStatusRow> ListForAgent() =>
        ListAll().Where(row => !row.Descriptor.Broken).ToList();

    public bool TryGetDescriptor(string name, out ConnectorDescriptor descriptor)
    {
        lock (_sync)
        {
            if (_connectors.TryGetValue(name, out var entry))
            {
                descriptor = entry.Descriptor;
                return true;
            }
        }
        descriptor = default!;
        return false;
    }

    public static string ComputeArgsHash(IReadOnlyDictionary<string, string?> args)
    {
        if (args.Count == 0) return "00000000";
        var ordered = args
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={kv.Value ?? string.Empty}");
        var canonical = string.Join('\u001f', ordered);
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    public async Task<TabularResult> RunAsync(
        string connectorName,
        string command,
        IReadOnlyDictionary<string, string?>? args = null,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        var sw = Stopwatch.StartNew();
        var cleanArgs = args ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        ConnectorDescriptor descriptor;
        ConnectorHandler? handler;
        lock (_sync)
        {
            if (!_connectors.TryGetValue(connectorName, out var entry))
            {
                return TabularResult.Fail(
                    new SourceError(SourceErrorKind.NotSupported, $"Unknown connector '{connectorName}'."),
                    sw.ElapsedMilliseconds,
                    connectorName);
            }
            descriptor = entry.Descriptor;
            handler = entry.Handler;
        }

        // Validate command exists
        var cmdSpec = descriptor.Commands.FirstOrDefault(c => string.Equals(c.Name, command, StringComparison.OrdinalIgnoreCase));
        if (cmdSpec == null)
        {
            return TabularResult.Fail(
                new SourceError(SourceErrorKind.BadArgs, $"Connector '{descriptor.Name}' does not support command '{command}'."),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }

        // Validate required args
        foreach (var argSpec in cmdSpec.Args.Where(a => a.Required))
        {
            if (!cleanArgs.TryGetValue(argSpec.Name, out var val) || string.IsNullOrWhiteSpace(val))
            {
                return TabularResult.Fail(
                    new SourceError(SourceErrorKind.BadArgs, $"Missing required argument '{argSpec.Name}' for '{descriptor.Name}.{cmdSpec.Name}'."),
                    sw.ElapsedMilliseconds,
                    descriptor.Name);
            }
        }

        // Credential preflight
        var keyStatus = _vault.CheckKeys(descriptor.EnvKeys, descriptor.KeyRequired);
        if (keyStatus == KeyPresence.Unreadable)
        {
            return TabularResult.Fail(
                new SourceError(SourceErrorKind.AuthFailed, "Credential vault is unreadable.", EnvKeys: descriptor.EnvKeys),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }
        if (descriptor.KeyRequired && keyStatus is KeyPresence.Missing or KeyPresence.Partial)
        {
            return TabularResult.Fail(
                new SourceError(
                    SourceErrorKind.MissingKey,
                    $"Missing required credentials for '{descriptor.DisplayName}': {string.Join(", ", descriptor.EnvKeys)}",
                    EnvKeys: descriptor.EnvKeys),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }

        if (handler == null)
        {
            return TabularResult.Fail(
                new SourceError(SourceErrorKind.NotSupported, $"Connector '{descriptor.Name}' has no runtime handler attached."),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }

        string argsHash = ComputeArgsHash(cleanArgs);
        string topic = $"connector:{descriptor.Name}:{cmdSpec.Name}:{argsHash}";

        if (!forceRefresh && descriptor.TtlSeconds > 0 &&
            _cacheStore.TryGet(topic, CacheSchemaVersion, out var cachedJson, out _, allowStale: false))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<TabularResult>(cachedJson, JsonOpts);
                if (cached != null && cached.Success)
                {
                    return cached with { FromCache = true, ElapsedMs = sw.ElapsedMilliseconds, SourceId = descriptor.Name };
                }
            }
            catch
            {
                // Ignore deserialization error and refresh upstream
            }
        }

        InFlightEntry inFlight;
        bool isOwner = false;

        lock (_sync)
        {
            if (!_inFlight.TryGetValue(topic, out inFlight!))
            {
                inFlight = new InFlightEntry();
                inFlight.Task = ExecuteAndCacheAsync(topic, descriptor, cmdSpec.Name, cleanArgs, handler, inFlight);
                _inFlight[topic] = inFlight;
                isOwner = true;
            }
            inFlight.WaiterCount++;
        }

        _ = isOwner;

        try
        {
            var result = await inFlight.Task.WaitAsync(ct);
            return result with { ElapsedMs = sw.ElapsedMilliseconds };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_sync)
            {
                inFlight.WaiterCount--;
                if (inFlight.WaiterCount <= 0)
                {
                    inFlight.SharedCts.Cancel();
                }
            }
            throw;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                lock (_sync)
                {
                    inFlight.WaiterCount--;
                }
            }
        }
    }

    private async Task<TabularResult> ExecuteAndCacheAsync(
        string topic,
        ConnectorDescriptor descriptor,
        string command,
        IReadOnlyDictionary<string, string?> args,
        ConnectorHandler handler,
        InFlightEntry inFlight)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await handler(command, args, inFlight.SharedCts.Token);
            if (!result.Success && result.Error != null)
            {
                result = result with
                {
                    Error = result.Error with { Message = SourceError.ScrubSecrets(result.Error.Message) },
                    ElapsedMs = sw.ElapsedMilliseconds,
                    SourceId = descriptor.Name
                };
            }
            else if (result.Success)
            {
                result = result with { ElapsedMs = sw.ElapsedMilliseconds, SourceId = descriptor.Name };
                if (descriptor.TtlSeconds > 0)
                {
                    var serialized = JsonSerializer.Serialize(result, JsonOpts);
                    _cacheStore.Set(topic, serialized, TimeSpan.FromSeconds(descriptor.TtlSeconds), CacheSchemaVersion);
                }
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return TabularResult.Fail(
                new SourceError(SourceErrorKind.Unknown, "Connector execution was cancelled."),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Connector {Connector}.{Command} failed", descriptor.Name, command);
            return TabularResult.Fail(
                SourceError.CreateScrubbed(SourceErrorKind.UpstreamDown, ex.Message, envKeys: descriptor.EnvKeys),
                sw.ElapsedMilliseconds,
                descriptor.Name);
        }
        finally
        {
            lock (_sync)
            {
                _inFlight.Remove(topic);
            }
            inFlight.SharedCts.Dispose();
        }
    }

    private void RegisterBuiltInDescriptors()
    {
        RegisterConnector(new ConnectorDescriptor(
            "yahoo", "Yahoo Finance", "Equities & Market Data",
            [
                new("history", "Daily OHLCV history", [new("symbol", "symbol", true), new("range", "enum", false, "1y", ["6mo", "1y", "2y", "5y", "10y", "max"])]),
                new("quote", "Latest quote snapshot", [new("symbol", "symbol", true)])
            ],
            [], KeyRequired: false, TtlSeconds: 300, SampleCommand: "history"));

        RegisterConnector(new ConnectorDescriptor(
            "sec_edgar", "SEC EDGAR", "Regulatory & Filings",
            [
                new("filings", "Recent 10-K/10-Q/8-K filings", [new("symbol", "symbol", true), new("form", "string", false, "10-K")])
            ],
            [], KeyRequired: false, TtlSeconds: 3600, SampleCommand: "filings"));

        RegisterConnector(new ConnectorDescriptor(
            "options_chain", "Options & Volatility Analytics", "Derivatives",
            [
                new("chain", "Option chain with GEX/MaxPain", [new("symbol", "symbol", true)])
            ],
            [], KeyRequired: false, TtlSeconds: 180, SampleCommand: "chain"));

        RegisterConnector(new ConnectorDescriptor(
            "global_intel", "Global Intelligence & CII", "Geopolitics & News",
            [
                new("cii", "Country Instability Index board", []),
                new("wire", "Live categorized RSS intel wire", [new("limit", "int", false, "50")])
            ],
            [], KeyRequired: false, TtlSeconds: 300, SampleCommand: "cii"));

        RegisterConnector(new ConnectorDescriptor(
            "supply_chain", "IMF PortWatch & Supply Chain", "Macro & Trade",
            [
                new("chokepoints", "Maritime chokepoint transit metrics", [])
            ],
            [], KeyRequired: false, TtlSeconds: 900, SampleCommand: "chokepoints"));

        RegisterConnector(new ConnectorDescriptor(
            "fred", "Federal Reserve Economic Data (FRED)", "Macroeconomics",
            [
                new("series", "Fetch FRED macro time series", [new("series_id", "string", true), new("limit", "int", false, "200")])
            ],
            ["FRED_API_KEY"], KeyRequired: true, TtlSeconds: 3600));

        RegisterConnector(new ConnectorDescriptor(
            "imf", "IMF DataMapper", "Macroeconomics",
            [
                new("indicator", "Country macro indicator", [new("indicator", "string", true), new("country", "country", false, "USA")])
            ],
            [], KeyRequired: false, TtlSeconds: 3600));

        RegisterConnector(new ConnectorDescriptor(
            "worldbank", "World Bank Open Data", "Macroeconomics",
            [
                new("indicator", "World Bank indicator series", [new("indicator", "string", true), new("country", "country", false, "US")])
            ],
            [], KeyRequired: false, TtlSeconds: 3600));

        RegisterConnector(new ConnectorDescriptor(
            "oecd", "OECD SDMX Stats", "Macroeconomics",
            [
                new("dataset", "OECD SDMX dataset query", [new("dataset", "string", true)])
            ],
            [], KeyRequired: false, TtlSeconds: 3600));

        RegisterConnector(new ConnectorDescriptor(
            "polygon", "Polygon.io", "Equities & Market Data",
            [
                new("aggs", "Historical aggregate bars", [new("symbol", "symbol", true), new("range", "string", false, "1y")])
            ],
            ["POLYGON_API_KEY"], KeyRequired: true, TtlSeconds: 300));

        RegisterConnector(new ConnectorDescriptor(
            "finnhub", "Finnhub", "Equities & Market Data",
            [
                new("quote", "Real-time equity quote", [new("symbol", "symbol", true)])
            ],
            ["FINNHUB_API_KEY"], KeyRequired: true, TtlSeconds: 60));

        RegisterConnector(new ConnectorDescriptor(
            "alphavantage", "Alpha Vantage", "Equities & Market Data",
            [
                new("daily", "Daily adjusted OHLCV", [new("symbol", "symbol", true)])
            ],
            ["ALPHAVANTAGE_API_KEY"], KeyRequired: true, TtlSeconds: 300));

        RegisterConnector(new ConnectorDescriptor(
            "tiingo", "Tiingo", "Equities & Market Data",
            [
                new("eod", "End-of-day price series", [new("symbol", "symbol", true)])
            ],
            ["TIINGO_API_KEY"], KeyRequired: true, TtlSeconds: 300));

        RegisterConnector(new ConnectorDescriptor(
            "alpaca", "Alpaca Markets", "Broker & Execution",
            [
                new("positions", "Account open positions", []),
                new("bars", "Historical bars", [new("symbol", "symbol", true)])
            ],
            ["ALPACA_API_KEY", "ALPACA_SECRET_KEY"], KeyRequired: true, TtlSeconds: 30));

        RegisterConnector(new ConnectorDescriptor(
            "achest", "Arithmax Chest Gateway", "Equities & Market Data",
            [
                new("ohlcv", "Routed OHLCV history", [new("symbol", "symbol", true), new("range", "string", false, "1y")])
            ],
            ["ACHEST_API_TOKEN"], KeyRequired: true, TtlSeconds: 300));
    }
}
