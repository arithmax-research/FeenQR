#nullable enable

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QuantResearchAgent.Services.Agents;

public sealed record ShapedToolResult(
    string Json,
    bool WasShrunk,
    string? RefId,
    int OriginalBytes,
    int FinalBytes);

public sealed record ResultPage(
    string RefId,
    string Content,
    int Offset,
    int Limit,
    int TotalLength,
    bool HasMore,
    int? NextOffset);

/// <summary>
/// Structure-aware JSON trimmer modeled on Fincept's shrink_json() in ResultStore.h:
/// trims array tails and long strings while preserving valid JSON shape and reporting
/// exact omitted item/character counts.
/// </summary>
public static class ToolResultShaper
{
    private static readonly (int MaxStringChars, int MaxArrayItems)[] Passes =
    [
        (2048, 50),
        (512, 20),
        (200, 8),
        (80, 3),
        (40, 1),
    ];

    public static string ShrinkJson(string rawJson, int maxBytes = 24_576)
    {
        if (string.IsNullOrEmpty(rawJson)) return "{}";
        if (maxBytes < 64) maxBytes = 64;

        if (Encoding.UTF8.GetByteCount(rawJson) <= maxBytes)
            return rawJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch (JsonException)
        {
            return ShrinkPlainTextAsJson(rawJson, maxBytes);
        }

        if (root == null) return "null";

        foreach (var (maxStr, maxArr) in Passes)
        {
            var shrunk = TransformNode(root, maxStr, maxArr);
            var candidate = shrunk?.ToJsonString() ?? "null";
            if (Encoding.UTF8.GetByteCount(candidate) <= maxBytes)
                return candidate;
        }

        // Last resort for wide objects with hundreds of keys: keep top keys until under budget
        var finalNode = TransformNode(root, 40, 1);
        if (finalNode is JsonObject obj)
        {
            var compactObj = new JsonObject();
            int kept = 0;
            foreach (var kv in obj)
            {
                compactObj[kv.Key] = kv.Value?.DeepClone();
                compactObj["_omittedKeys"] = obj.Count - (kept + 1);
                var test = compactObj.ToJsonString();
                if (Encoding.UTF8.GetByteCount(test) > maxBytes)
                {
                    compactObj.Remove(kv.Key);
                    compactObj["_omittedKeys"] = obj.Count - kept;
                    break;
                }
                kept++;
            }

            var finalStr = compactObj.ToJsonString();
            if (Encoding.UTF8.GetByteCount(finalStr) <= maxBytes)
                return finalStr;
        }

        return "{\"_truncated\":true}";
    }

    private static string ShrinkPlainTextAsJson(string rawText, int maxBytes)
    {
        int take = Math.Min(rawText.Length, Math.Max(16, maxBytes - 64));
        while (take > 0)
        {
            int omitted = rawText.Length - take;
            string msg = omitted > 0 ? $"{rawText[..take]}... +{omitted} chars" : rawText;
            var obj = new JsonObject { ["text"] = msg };
            var json = obj.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= maxBytes)
                return json;
            take /= 2;
        }
        return "{\"_truncated\":true}";
    }

    private static JsonNode? TransformNode(JsonNode? node, int maxStringChars, int maxArrayItems)
    {
        if (node == null) return null;

        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out var s) && s != null && s.Length > maxStringChars)
            {
                int omitted = s.Length - maxStringChars;
                return JsonValue.Create($"{s[..maxStringChars]}... +{omitted} chars");
            }
            return val.DeepClone();
        }

        if (node is JsonArray arr)
        {
            var next = new JsonArray();
            int take = Math.Min(arr.Count, maxArrayItems);
            for (int i = 0; i < take; i++)
            {
                next.Add(TransformNode(arr[i], maxStringChars, maxArrayItems));
            }
            if (arr.Count > maxArrayItems)
            {
                next.Add(JsonValue.Create($"... +{arr.Count - maxArrayItems} more items"));
            }
            return next;
        }

        if (node is JsonObject obj)
        {
            var next = new JsonObject();
            foreach (var kv in obj)
            {
                next[kv.Key] = TransformNode(kv.Value, maxStringChars, maxArrayItems);
            }
            return next;
        }

        return node.DeepClone();
    }
}

/// <summary>
/// Bounded LRU overflow parking store for oversized tool payloads modeled on Fincept's ResultStore.h.
/// Parks full payloads under res_xxxxxx references (15m TTL, 24 entries, 32 MB cap) for paged read_result() access.
/// </summary>
public sealed class ToolResultStore
{
    private sealed class StoredEntry
    {
        public string RefId { get; init; } = string.Empty;
        public string RawJson { get; init; } = string.Empty;
        public int ByteCount { get; init; }
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public DateTimeOffset LastAccessUtc { get; set; }
    }

    private readonly object _sync = new();
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, StoredEntry> _entries = new(StringComparer.Ordinal);
    private long _totalBytes;

    public ToolResultStore(
        int maxEntries = 24,
        long maxTotalBytes = 32L * 1024 * 1024,
        TimeSpan? ttl = null,
        TimeProvider? timeProvider = null)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxTotalBytes = Math.Max(1024, maxTotalBytes);
        _ttl = ttl ?? TimeSpan.FromMinutes(15);
        _time = timeProvider ?? TimeProvider.System;
    }

    public ShapedToolResult ShapeAndStore(string rawJson, int budgetBytes = 24_576)
    {
        rawJson ??= "{}";
        int origBytes = Encoding.UTF8.GetByteCount(rawJson);
        if (origBytes <= budgetBytes)
        {
            return new ShapedToolResult(rawJson, WasShrunk: false, RefId: null, origBytes, origBytes);
        }

        var now = _time.GetUtcNow();
        string refId = $"res_{Guid.NewGuid():N}"[..10];

        lock (_sync)
        {
            SweepExpiredUnsafe(now);

            var entry = new StoredEntry
            {
                RefId = refId,
                RawJson = rawJson,
                ByteCount = origBytes,
                ExpiresAtUtc = now.Add(_ttl),
                LastAccessUtc = now,
            };

            _entries[refId] = entry;
            _totalBytes += origBytes;
            EnforceCapsUnsafe(protectRefId: refId);
        }

        int shrinkBudget = Math.Max(128, budgetBytes - 128);
        string shrunk = ToolResultShaper.ShrinkJson(rawJson, shrinkBudget);
        string finalJson = AttachOverflowRef(shrunk, refId, origBytes, budgetBytes);
        int finalBytes = Encoding.UTF8.GetByteCount(finalJson);

        return new ShapedToolResult(finalJson, WasShrunk: true, RefId: refId, origBytes, finalBytes);
    }

    private static string AttachOverflowRef(string shrunkJson, string refId, int origBytes, int budgetBytes)
    {
        try
        {
            var node = JsonNode.Parse(shrunkJson);
            if (node is JsonObject obj)
            {
                obj["_overflowRef"] = refId;
                obj["_originalBytes"] = origBytes;
                var combined = obj.ToJsonString();
                if (Encoding.UTF8.GetByteCount(combined) <= budgetBytes)
                    return combined;

                // Re-shrink with tighter headroom if adding metadata pushed past budget
                var tighter = ToolResultShaper.ShrinkJson(shrunkJson, Math.Max(96, budgetBytes - 192));
                if (JsonNode.Parse(tighter) is JsonObject obj2)
                {
                    obj2["_overflowRef"] = refId;
                    obj2["_originalBytes"] = origBytes;
                    return obj2.ToJsonString();
                }
            }

            var wrapper = new JsonObject
            {
                ["_overflowRef"] = refId,
                ["_originalBytes"] = origBytes,
                ["preview"] = node,
            };
            var wrapStr = wrapper.ToJsonString();
            if (Encoding.UTF8.GetByteCount(wrapStr) <= budgetBytes)
                return wrapStr;
        }
        catch
        {
            // Fall through to minimal ref object
        }

        return JsonSerializer.Serialize(new { _overflowRef = refId, _originalBytes = origBytes, _truncated = true });
    }

    public ResultPage? ReadPage(string refId, int offset = 0, int limit = 8192)
    {
        if (string.IsNullOrWhiteSpace(refId)) return null;
        var now = _time.GetUtcNow();

        lock (_sync)
        {
            SweepExpiredUnsafe(now);
            if (!_entries.TryGetValue(refId, out var entry))
                return null;

            entry.LastAccessUtc = now;
            int cleanOffset = Math.Clamp(offset, 0, entry.RawJson.Length);
            int cleanLimit = Math.Clamp(limit, 1, 65_536);
            int len = Math.Min(cleanLimit, entry.RawJson.Length - cleanOffset);
            string slice = entry.RawJson.Substring(cleanOffset, len);
            int nextOffset = cleanOffset + len;
            bool hasMore = nextOffset < entry.RawJson.Length;

            return new ResultPage(
                RefId: refId,
                Content: slice,
                Offset: cleanOffset,
                Limit: cleanLimit,
                TotalLength: entry.RawJson.Length,
                HasMore: hasMore,
                NextOffset: hasMore ? nextOffset : null);
        }
    }

    public int StoredCount
    {
        get
        {
            lock (_sync)
            {
                SweepExpiredUnsafe(_time.GetUtcNow());
                return _entries.Count;
            }
        }
    }

    private void SweepExpiredUnsafe(DateTimeOffset now)
    {
        var expired = _entries.Values.Where(e => now >= e.ExpiresAtUtc).Select(e => e.RefId).ToList();
        foreach (var id in expired)
        {
            if (_entries.Remove(id, out var removed))
                _totalBytes -= removed.ByteCount;
        }
    }

    private void EnforceCapsUnsafe(string protectRefId)
    {
        while (_entries.Count > _maxEntries || (_totalBytes > _maxTotalBytes && _entries.Count > 1))
        {
            var victim = _entries.Values
                .Where(e => e.RefId != protectRefId)
                .OrderBy(e => e.LastAccessUtc)
                .FirstOrDefault();

            if (victim == null) break;
            if (_entries.Remove(victim.RefId, out var removed))
                _totalBytes -= removed.ByteCount;
        }
    }
}
