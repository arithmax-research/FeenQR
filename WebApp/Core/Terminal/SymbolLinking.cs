#nullable enable

namespace FeenQR.Core.Terminal;

public enum SymbolGroup
{
    None,
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J
}

public sealed record SymbolGroupProfile(
    SymbolGroup Group,
    string Name,
    string ColorHex,
    bool Enabled);

public sealed record SymbolRef(
    string Symbol,
    string AssetClass = "equity",
    string? Exchange = null,
    string? InstrumentId = null,
    string? YahooKey = null,
    DateTimeOffset? TimeRangeStart = null,
    DateTimeOffset? TimeRangeEnd = null,
    string? SelectionKey = null)
{
    private static string NormalizeAssetClass(string? assetClass)
    {
        if (string.IsNullOrWhiteSpace(assetClass)) return "equity";
        return assetClass.Trim().ToLowerInvariant() switch
        {
            "stock" or "etf" or "fund" or "equity" => "equity",
            var other => other
        };
    }

    /// <summary>
    /// Identity equality ignoring TimeRange and SelectionKey; folds stock/etf/fund -> equity
    /// and matches via canonical InstrumentId or YahooKey when available.
    /// </summary>
    public bool SameInstrument(SymbolRef? other)
    {
        if (other is null) return false;
        if (!string.IsNullOrWhiteSpace(InstrumentId) && !string.IsNullOrWhiteSpace(other.InstrumentId))
            return string.Equals(InstrumentId.Trim(), other.InstrumentId.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(YahooKey) && !string.IsNullOrWhiteSpace(other.YahooKey))
            return string.Equals(YahooKey.Trim(), other.YahooKey.Trim(), StringComparison.OrdinalIgnoreCase);

        return string.Equals(Symbol.Trim(), other.Symbol.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(NormalizeAssetClass(AssetClass), NormalizeAssetClass(other.AssetClass), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Slot-aware 10-group Symbol Link Bus modeled on Fincept's SymbolContext.h:
/// - Immutable groups A..J with editable per-profile names/colors
/// - Keyed by (SymbolGroup, slot) supporting primary/comparison/benchmark slots
/// - Passes sourcePanelId so bi-directional panels suppress echo loops
/// </summary>
public sealed class SymbolLinkBus
{
    public const string PrimarySlot = "primary";

    private readonly object _sync = new();
    private readonly Dictionary<(SymbolGroup Group, string Slot), SymbolRef> _bindings = new();
    private readonly Dictionary<SymbolGroup, SymbolGroupProfile> _profiles = new()
    {
        [SymbolGroup.None] = new(SymbolGroup.None, "Unlinked", "#6B7280", false),
        [SymbolGroup.A] = new(SymbolGroup.A, "Group A", "#F59E0B", true),
        [SymbolGroup.B] = new(SymbolGroup.B, "Group B", "#3B82F6", true),
        [SymbolGroup.C] = new(SymbolGroup.C, "Group C", "#10B981", true),
        [SymbolGroup.D] = new(SymbolGroup.D, "Group D", "#EC4899", true),
        [SymbolGroup.E] = new(SymbolGroup.E, "Group E", "#8B5CF6", true),
        [SymbolGroup.F] = new(SymbolGroup.F, "Group F", "#06B6D4", true),
        [SymbolGroup.G] = new(SymbolGroup.G, "Group G", "#EAB308", true),
        [SymbolGroup.H] = new(SymbolGroup.H, "Group H", "#F97316", false),
        [SymbolGroup.I] = new(SymbolGroup.I, "Group I", "#14B8A6", false),
        [SymbolGroup.J] = new(SymbolGroup.J, "Group J", "#A855F7", false),
    };

    public event Action<SymbolGroup, string, SymbolRef, string?>? OnGroupSlotChanged;

    public void Publish(SymbolGroup group, SymbolRef symbol, string? sourcePanelId = null, string slot = PrimarySlot)
    {
        if (group == SymbolGroup.None || string.IsNullOrWhiteSpace(symbol.Symbol)) return;
        string cleanSlot = string.IsNullOrWhiteSpace(slot) ? PrimarySlot : slot.Trim().ToLowerInvariant();
        var cleanSymbol = symbol with { Symbol = symbol.Symbol.Trim().ToUpperInvariant() };

        lock (_sync)
        {
            _bindings[(group, cleanSlot)] = cleanSymbol;
        }

        OnGroupSlotChanged?.Invoke(group, cleanSlot, cleanSymbol, sourcePanelId);
    }

    public SymbolRef? Get(SymbolGroup group, string slot = PrimarySlot)
    {
        if (group == SymbolGroup.None) return null;
        string cleanSlot = string.IsNullOrWhiteSpace(slot) ? PrimarySlot : slot.Trim().ToLowerInvariant();
        lock (_sync)
        {
            return _bindings.TryGetValue((group, cleanSlot), out var s) ? s : null;
        }
    }

    public SymbolGroupProfile GetProfile(SymbolGroup group)
    {
        lock (_sync)
        {
            return _profiles.TryGetValue(group, out var p) ? p : _profiles[SymbolGroup.None];
        }
    }

    public void UpdateProfile(SymbolGroup group, string name, string colorHex, bool enabled)
    {
        if (group == SymbolGroup.None) return;
        lock (_sync)
        {
            _profiles[group] = new SymbolGroupProfile(group, name, colorHex, enabled);
        }
    }

    public IReadOnlyList<SymbolGroupProfile> GetProfiles()
    {
        lock (_sync)
        {
            return _profiles.Values.Where(p => p.Group != SymbolGroup.None).OrderBy(p => (int)p.Group).ToList();
        }
    }

    public SymbolGroup CycleNextEnabled(SymbolGroup current)
    {
        lock (_sync)
        {
            var enabled = _profiles.Values
                .Where(p => p.Group != SymbolGroup.None && p.Enabled)
                .OrderBy(p => (int)p.Group)
                .Select(p => p.Group)
                .ToList();
            if (enabled.Count == 0) return SymbolGroup.None;
            if (current == SymbolGroup.None) return enabled[0];
            int idx = enabled.IndexOf(current);
            if (idx < 0 || idx + 1 >= enabled.Count) return SymbolGroup.None;
            return enabled[idx + 1];
        }
    }
}

/// <summary>
/// Persistent Pushpin strip model modeled on Fincept's PushpinBar.h / PushpinService.h.
/// </summary>
public sealed class PushpinCollection
{
    private readonly object _sync = new();
    private readonly List<SymbolRef> _items = new();

    public event Action? OnChanged;

    public IReadOnlyList<SymbolRef> Items
    {
        get { lock (_sync) return _items.ToList(); }
    }

    public bool Contains(SymbolRef symbol)
    {
        lock (_sync) return _items.Any(x => x.SameInstrument(symbol));
    }

    public bool Pin(SymbolRef symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol.Symbol)) return false;
        var clean = symbol with { Symbol = symbol.Symbol.Trim().ToUpperInvariant() };
        lock (_sync)
        {
            if (_items.Any(x => x.SameInstrument(clean))) return false;
            _items.Add(clean);
        }
        OnChanged?.Invoke();
        return true;
    }

    public bool Unpin(SymbolRef symbol)
    {
        bool removed;
        lock (_sync)
        {
            int idx = _items.FindIndex(x => x.SameInstrument(symbol));
            removed = idx >= 0;
            if (removed) _items.RemoveAt(idx);
        }
        if (removed) OnChanged?.Invoke();
        return removed;
    }
}
