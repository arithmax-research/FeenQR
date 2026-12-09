#nullable enable

namespace FeenQR.Core.Terminal;

public sealed record PanelInstanceState(
    string InstanceId,
    string ScreenId,
    int StateVersion,
    string StateJson,
    SymbolGroup LinkGroup);

public sealed record FrameLayout(
    string FrameId,
    int Version,
    List<PanelInstanceState> Panels,
    bool FocusMode = false);

public sealed record WorkspaceVariant(
    string TopologyKey,
    int MonitorCount,
    Dictionary<string, string> FrameGeometries);

public sealed record WorkspaceDocument(
    string Id,
    string Name,
    string Kind,
    int Version,
    List<FrameLayout> Frames,
    List<WorkspaceVariant> Variants);

/// <summary>
/// 3-layer versioned workspace schema and boot-order-independent multi-monitor topology matcher
/// modeled on Fincept's LayoutTypes.h + WorkspaceMatcher.h.
/// </summary>
public static class WorkspaceSchema
{
    public const int PanelStateVersion = 1;
    public const int FrameLayoutVersion = 1;
    public const int WorkspaceVersion = 1;

    public static string BuildTopologyKey(IEnumerable<string> monitorIds) =>
        string.Join(',', monitorIds
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .OrderBy(m => m, StringComparer.Ordinal));

    public static WorkspaceVariant? MatchVariant(
        IReadOnlyList<WorkspaceVariant> variants,
        IEnumerable<string> connectedMonitorIds)
    {
        if (variants.Count == 0) return null;
        var list = connectedMonitorIds.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        string key = BuildTopologyKey(list);

        // Tier 1: exact topology key match
        var exact = variants.FirstOrDefault(v => string.Equals(v.TopologyKey, key, StringComparison.Ordinal));
        if (exact != null) return exact;

        // Tier 2: nearest monitor count (first-saved tie-break)
        int targetCount = Math.Max(1, list.Count);
        return variants
            .OrderBy(v => Math.Abs(v.MonitorCount - targetCount))
            .FirstOrDefault();
    }
}

/// <summary>
/// Single-instance vs multi-instance (#dup&lt;N&gt;) panel duplication guard modeled on DockInstanceGuard.h.
/// Explicitly prevents cloning live order-ticket screens.
/// </summary>
public static class DockInstanceGuard
{
    public static readonly IReadOnlySet<string> MultiInstanceScreens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "backtesting", "equity_research", "portfolio", "screener", "markets",
        "watchlist", "charts", "research", "report_builder", "surface_analytics",
        "relationship_map", "fundamental_analysis", "technical_analysis"
    };

    public static readonly IReadOnlySet<string> OrderTicketScreens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "equity_trading", "crypto_trading", "fno"
    };

    public static bool HoldsOrderTicket(string screenId) =>
        !string.IsNullOrWhiteSpace(screenId) && OrderTicketScreens.Contains(screenId.Trim());

    public static bool CanDuplicate(string screenId) =>
        !string.IsNullOrWhiteSpace(screenId) &&
        !HoldsOrderTicket(screenId) &&
        MultiInstanceScreens.Contains(screenId.Trim());

    public static string NextDuplicateId(string baseScreenId, IEnumerable<string> existingIds)
    {
        var existing = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
        int n = 1;
        while (existing.Contains($"{baseScreenId}#dup{n}"))
        {
            n++;
        }
        return $"{baseScreenId}#dup{n}";
    }
}

public enum SnapshotKind
{
    Auto,
    NamedSave,
    CrashRecovery
}

public sealed record WorkspaceSnapshot(
    string Id,
    SnapshotKind Kind,
    DateTimeOffset CapturedAtUtc,
    WorkspaceDocument Document);

/// <summary>
/// 3-tier crash-recovery snapshot ring modeled on Fincept's WorkspaceSnapshotRing.h:
/// - Auto snapshots are rate-limited (default 60s) and capped to maxAuto (default 5)
/// - NamedSave and CrashRecovery snapshots are never throttled or auto-trimmed
/// </summary>
public sealed class WorkspaceSnapshotRing
{
    private readonly object _sync = new();
    private readonly int _maxAuto;
    private readonly TimeSpan _minAutoInterval;
    private readonly TimeProvider _time;
    private readonly List<WorkspaceSnapshot> _snapshots = new();
    private DateTimeOffset? _lastAutoAt;

    public WorkspaceSnapshotRing(
        int maxAuto = 5,
        TimeSpan? minAutoInterval = null,
        TimeProvider? timeProvider = null)
    {
        _maxAuto = Math.Max(1, maxAuto);
        _minAutoInterval = minAutoInterval ?? TimeSpan.FromSeconds(60);
        _time = timeProvider ?? TimeProvider.System;
    }

    public bool WouldThrottleAuto()
    {
        lock (_sync)
        {
            if (!_lastAutoAt.HasValue) return false;
            return (_time.GetUtcNow() - _lastAutoAt.Value) < _minAutoInterval;
        }
    }

    public bool TryRecord(SnapshotKind kind, WorkspaceDocument doc, out WorkspaceSnapshot? recorded)
    {
        recorded = null;
        var now = _time.GetUtcNow();

        lock (_sync)
        {
            if (kind == SnapshotKind.Auto && _lastAutoAt.HasValue && (now - _lastAutoAt.Value) < _minAutoInterval)
            {
                return false;
            }

            recorded = new WorkspaceSnapshot($"snap_{Guid.NewGuid():N}"[..12], kind, now, doc);
            _snapshots.Add(recorded);

            if (kind == SnapshotKind.Auto)
            {
                _lastAutoAt = now;
                var autoIndices = _snapshots
                    .Select((s, idx) => (s, idx))
                    .Where(x => x.s.Kind == SnapshotKind.Auto)
                    .Select(x => x.idx)
                    .ToList();

                int excess = autoIndices.Count - _maxAuto;
                for (int i = 0; i < excess; i++)
                {
                    _snapshots.RemoveAt(autoIndices[i] - i);
                }
            }
            return true;
        }
    }

    public IReadOnlyList<WorkspaceSnapshot> List(SnapshotKind? kind = null)
    {
        lock (_sync)
        {
            return _snapshots
                .Where(s => !kind.HasValue || s.Kind == kind.Value)
                .OrderByDescending(s => s.CapturedAtUtc)
                .ToList();
        }
    }
}

public enum DirectionPalette
{
    GreenUp,
    RedUp,
    ColorBlindSafe
}

public enum DensityMode
{
    Compact,
    Default,
    Comfortable
}

public sealed record SemanticThemeTokens(
    bool IsDark,
    DirectionPalette Direction,
    DensityMode Density,
    string PositiveHex,
    string NegativeHex,
    string StatusSuccessHex,
    string StatusDangerHex,
    IReadOnlyList<string> ChartPalette);

/// <summary>
/// Semantic theme token resolver modeled on Fincept's ThemeTokens.h:
/// - Strictly separates price direction (GreenUp / RedUp / ColorBlindSafe) from invariant system status
/// - Ships a 12-color CVD-validated categorical chart palette containing zero price-direction hues
/// </summary>
public static class ThemeTokenResolver
{
    public static readonly IReadOnlyList<string> CategoricalChartPalette =
    [
        "#6366F1", "#06B6D4", "#A855F7", "#EC4899",
        "#F59E0B", "#14B8A6", "#84CC16", "#E879F9",
        "#38BDF8", "#FB7185", "#FACC15", "#94A3B8"
    ];

    public static SemanticThemeTokens Resolve(
        bool isDark,
        DirectionPalette direction,
        DensityMode density = DensityMode.Default)
    {
        var (pos, neg) = direction switch
        {
            DirectionPalette.RedUp => ("#FF5252", "#00C853"),
            DirectionPalette.ColorBlindSafe => ("#2979FF", "#FF9100"),
            _ => ("#00C853", "#FF5252"),
        };

        return new SemanticThemeTokens(
            IsDark: isDark,
            Direction: direction,
            Density: density,
            PositiveHex: pos,
            NegativeHex: neg,
            StatusSuccessHex: "#22C55E",
            StatusDangerHex: "#EF4444",
            ChartPalette: CategoricalChartPalette);
    }

    public static string ToCssVariables(SemanticThemeTokens tokens)
    {
        string bg = tokens.IsDark ? "#0d1117" : "#ffffff";
        string surface = tokens.IsDark ? "#161b22" : "#f6f8fa";
        string text = tokens.IsDark ? "#e6edf3" : "#1f2328";
        string muted = tokens.IsDark ? "#8b949e" : "#57606a";
        string border = tokens.IsDark ? "rgba(240,246,252,0.12)" : "#d0d7de";
        string pad = tokens.Density switch
        {
            DensityMode.Compact => "4px 8px",
            DensityMode.Comfortable => "10px 14px",
            _ => "6px 10px",
        };

        var sb = new System.Text.StringBuilder();
        sb.Append($"--feen-bg:{bg};--feen-surface:{surface};--feen-text:{text};--feen-muted:{muted};--feen-border:{border};");
        sb.Append($"--feen-dir-pos:{tokens.PositiveHex};--feen-dir-neg:{tokens.NegativeHex};");
        sb.Append($"--feen-status-ok:{tokens.StatusSuccessHex};--feen-status-err:{tokens.StatusDangerHex};");
        sb.Append($"--feen-cell-pad:{pad};");
        for (int i = 0; i < tokens.ChartPalette.Count; i++)
        {
            sb.Append($"--feen-chart-{i + 1}:{tokens.ChartPalette[i]};");
        }
        return sb.ToString();
    }
}
