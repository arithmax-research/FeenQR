#nullable enable

namespace FeenQR.Core.Terminal;

public sealed record DecimatedPoint(double X, double Y);

public enum RebaseMode
{
    Absolute,
    Rebased100,
    Percent
}

/// <summary>
/// High-density charting &amp; multi-pane math modeled on Fincept's ChartKit.h + TsChartPanes.h:
/// - Pixel-column min/max decimation ([first, min, max, last] + NaN breaks) preserving every spike at 10k+ bars
/// - Viewport-relative rebasing (Absolute | Rebased100 | Percent anchored to first visible bar)
/// </summary>
public static class ChartKitMath
{
    public static List<DecimatedPoint> DecimateMinMax(
        IReadOnlyList<double> xs,
        IReadOnlyList<double> ys,
        int pixelColumns)
    {
        int n = Math.Min(xs.Count, ys.Count);
        var output = new List<DecimatedPoint>();
        if (n == 0 || pixelColumns <= 0) return output;

        // If series already fits cleanly within 4 points per pixel column, emit raw
        if (n <= pixelColumns * 2)
        {
            for (int i = 0; i < n; i++) output.Add(new DecimatedPoint(xs[i], ys[i]));
            return output;
        }

        double minX = double.MaxValue;
        double maxX = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(xs[i])) continue;
            if (xs[i] < minX) minX = xs[i];
            if (xs[i] > maxX) maxX = xs[i];
        }

        double span = maxX - minX;
        if (span <= 0) span = 1.0;

        int curBucket = -1;
        int firstIdx = -1, minIdx = -1, maxIdx = -1, lastIdx = -1;
        double bucketMinY = double.MaxValue, bucketMaxY = double.MinValue;

        void FlushBucket()
        {
            if (firstIdx < 0) return;
            var indices = new SortedSet<int> { firstIdx, minIdx, maxIdx, lastIdx };
            foreach (int idx in indices)
            {
                output.Add(new DecimatedPoint(xs[idx], ys[idx]));
            }
            firstIdx = minIdx = maxIdx = lastIdx = -1;
            bucketMinY = double.MaxValue;
            bucketMaxY = double.MinValue;
        }

        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(xs[i]) || !double.IsFinite(ys[i]))
            {
                FlushBucket();
                curBucket = -1;
                output.Add(new DecimatedPoint(xs[i], double.NaN));
                continue;
            }

            int bucket = (int)Math.Clamp(Math.Floor(((xs[i] - minX) / span) * pixelColumns), 0, pixelColumns - 1);
            if (bucket != curBucket)
            {
                FlushBucket();
                curBucket = bucket;
                firstIdx = minIdx = maxIdx = lastIdx = i;
                bucketMinY = bucketMaxY = ys[i];
            }
            else
            {
                lastIdx = i;
                if (ys[i] < bucketMinY) { bucketMinY = ys[i]; minIdx = i; }
                if (ys[i] > bucketMaxY) { bucketMaxY = ys[i]; maxIdx = i; }
            }
        }

        FlushBucket();
        return output;
    }

    public static List<double> RebaseVisible(
        IReadOnlyList<double> values,
        int startIdx,
        int endIdx,
        RebaseMode mode)
    {
        if (values.Count == 0 || mode == RebaseMode.Absolute) return values.ToList();

        int s = Math.Clamp(startIdx, 0, values.Count - 1);
        int e = Math.Clamp(endIdx, s, values.Count - 1);
        double baseVal = double.NaN;
        for (int i = s; i <= e; i++)
        {
            if (double.IsFinite(values[i]) && Math.Abs(values[i]) > 1e-12)
            {
                baseVal = values[i];
                break;
            }
        }

        if (!double.IsFinite(baseVal)) return values.ToList();

        var res = new List<double>(values.Count);
        foreach (double v in values)
        {
            if (!double.IsFinite(v))
            {
                res.Add(double.NaN);
            }
            else if (mode == RebaseMode.Rebased100)
            {
                res.Add(100.0 * (v / baseVal));
            }
            else // Percent
            {
                res.Add(((v / baseVal) - 1.0) * 100.0);
            }
        }
        return res;
    }
}

public sealed record PaneSlot(int PaneId, string Title, int TopPx, int HeightPx);

/// <summary>
/// Tombstone-indexed multi-pane chart layout math modeled on Fincept's TsChartPanes.h:
/// - Pane IDs remain permanently stable when sibling panes are hidden or removed
/// - Refuses hiding or removing the last visible pane
/// - Allocates pixel heights cleanly with remainder absorbed into the primary visible pane
/// </summary>
public sealed class TsChartPanes
{
    private sealed class PaneEntry
    {
        public int Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public double Weight { get; set; }
        public bool Visible { get; set; } = true;
        public bool Tombstoned { get; set; }
    }

    private readonly List<PaneEntry> _panes = new();
    private int _nextId;

    public int AddPane(string title, double weight = 1.0)
    {
        int id = _nextId++;
        _panes.Add(new PaneEntry { Id = id, Title = title, Weight = Math.Max(0.1, weight) });
        return id;
    }

    public int VisibleCount => _panes.Count(p => !p.Tombstoned && p.Visible);

    public bool CanHide(int paneId)
    {
        var p = _panes.FirstOrDefault(x => x.Id == paneId && !x.Tombstoned);
        return p != null && p.Visible && VisibleCount > 1;
    }

    public bool HidePane(int paneId)
    {
        if (!CanHide(paneId)) return false;
        _panes.First(x => x.Id == paneId).Visible = false;
        return true;
    }

    public bool ShowPane(int paneId)
    {
        var p = _panes.FirstOrDefault(x => x.Id == paneId && !x.Tombstoned);
        if (p == null) return false;
        p.Visible = true;
        return true;
    }

    public bool CanRemove(int paneId)
    {
        var p = _panes.FirstOrDefault(x => x.Id == paneId && !x.Tombstoned);
        if (p == null) return false;
        return !p.Visible || VisibleCount > 1;
    }

    public bool RemovePane(int paneId)
    {
        if (!CanRemove(paneId)) return false;
        _panes.First(x => x.Id == paneId).Tombstoned = true;
        return true;
    }

    public List<PaneSlot> LayoutSlots(int totalHeightPx, int gapPx = 4)
    {
        var visible = _panes.Where(p => !p.Tombstoned && p.Visible).ToList();
        var slots = new List<PaneSlot>(visible.Count);
        if (visible.Count == 0 || totalHeightPx <= 0) return slots;

        int totalGaps = Math.Max(0, (visible.Count - 1) * gapPx);
        int usableHeight = Math.Max(visible.Count, totalHeightPx - totalGaps);
        double weightSum = visible.Sum(p => p.Weight);

        int allocated = 0;
        var heights = new int[visible.Count];
        for (int i = 0; i < visible.Count; i++)
        {
            heights[i] = (int)Math.Floor(usableHeight * (visible[i].Weight / weightSum));
            allocated += heights[i];
        }

        // Absorb rounding remainder into primary visible pane (index 0)
        heights[0] += Math.Max(0, usableHeight - allocated);

        int top = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            slots.Add(new PaneSlot(visible[i].Id, visible[i].Title, top, heights[i]));
            top += heights[i] + gapPx;
        }

        return slots;
    }
}

public sealed record CellChange(int RowIndex, string RowKey, int ColIndex, object? NewValue, double FlashIntensity);

public sealed record TableDiff(bool StructuralReset, List<CellChange> ChangedCells);

/// <summary>
/// Keyed streaming table model modeled on Fincept's LiveTableModel.h:
/// emits cell-level diffs with signed FlashIntensity (-1..+1) when row keys are unchanged,
/// preventing full grid rebuilds, scroll jumps, and sort resets on streaming ticks.
/// </summary>
public sealed class LiveTableModel<TRow>
{
    private readonly Func<TRow, string> _keySelector;
    private readonly IReadOnlyList<Func<TRow, object?>> _extractors;

    private List<string> _keys = new();
    private List<object?[]> _cells = new();

    public LiveTableModel(Func<TRow, string> keySelector, IReadOnlyList<Func<TRow, object?>> columnExtractors)
    {
        _keySelector = keySelector;
        _extractors = columnExtractors;
    }

    public int RowCount => _keys.Count;

    public TableDiff Upsert(IReadOnlyList<TRow> rows)
    {
        var nextKeys = new List<string>(rows.Count);
        var nextCells = new List<object?[]>(rows.Count);

        foreach (var row in rows)
        {
            nextKeys.Add(_keySelector(row));
            var vals = new object?[_extractors.Count];
            for (int c = 0; c < _extractors.Count; c++)
            {
                vals[c] = _extractors[c](row);
            }
            nextCells.Add(vals);
        }

        bool sameStructure = nextKeys.Count == _keys.Count &&
                             nextKeys.SequenceEqual(_keys, StringComparer.Ordinal);

        if (!sameStructure)
        {
            _keys = nextKeys;
            _cells = nextCells;
            return new TableDiff(StructuralReset: true, new List<CellChange>());
        }

        var changes = new List<CellChange>();
        for (int r = 0; r < nextCells.Count; r++)
        {
            for (int c = 0; c < _extractors.Count; c++)
            {
                var oldVal = _cells[r][c];
                var newVal = nextCells[r][c];
                if (!Equals(oldVal, newVal))
                {
                    double flash = ComputeFlash(oldVal, newVal);
                    changes.Add(new CellChange(r, nextKeys[r], c, newVal, flash));
                    _cells[r][c] = newVal;
                }
            }
        }

        return new TableDiff(StructuralReset: false, changes);
    }

    private static double ComputeFlash(object? oldVal, object? newVal)
    {
        if (TryAsDouble(oldVal, out double o) && TryAsDouble(newVal, out double n))
        {
            if (n > o) return 1.0;
            if (n < o) return -1.0;
        }
        return 0.0;
    }

    private static bool TryAsDouble(object? v, out double result)
    {
        switch (v)
        {
            case double d: result = d; return double.IsFinite(d);
            case float f: result = f; return float.IsFinite(f);
            case decimal m: result = (double)m; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            default: result = 0; return false;
        }
    }
}
