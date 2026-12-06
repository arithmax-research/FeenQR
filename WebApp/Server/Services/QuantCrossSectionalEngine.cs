using MathNet.Numerics.Statistics;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed class FactorIcRequest
{
    public List<string>? Symbols { get; set; }
    public string Factor { get; set; } = "momentum_12_1"; // momentum_12_1 | momentum_3m | low_volatility | short_reversal | risk_adjusted_mom | trend_strength
    public int ForwardDays { get; set; } = 21;
    public int RebalanceStepDays { get; set; } = 21;
}

public sealed record FactorSummaryRow(
    string FactorId,
    string FactorName,
    double MeanRankIc,
    double IcStdDev,
    double Icir,
    double TStat,
    double PositiveIcPct,
    double LongShortAnnPct,
    double Q5AnnPct,
    double Q1AnnPct);

public sealed record FactorDecayPoint(int HorizonDays, double MeanRankIc, double TStat);

public sealed record QuantileSpreadPoint(string Date, double LongQ5, double ShortQ1, double LongShortSpread);

public sealed record LiveAssetRank(
    string Symbol,
    double FactorValue,
    double ZScore,
    int Quintile,
    string Bucket,
    double Ret21dPct,
    double AnnVolPct);

public sealed class FactorIcResult
{
    public string SelectedFactor { get; set; } = string.Empty;
    public string SelectedFactorName { get; set; } = string.Empty;
    public int UniverseSize { get; set; }
    public int RebalancePeriods { get; set; }
    public int ForwardDays { get; set; }
    public double MeanRankIc { get; set; }
    public double Icir { get; set; }
    public double TStat { get; set; }
    public double PositiveIcPct { get; set; }
    public double LongShortTotalPct { get; set; }
    public double LongShortSharpe { get; set; }
    public List<FactorSummaryRow> AllFactors { get; set; } = new();
    public List<FactorDecayPoint> DecayCurve { get; set; } = new();
    public List<QuantileSpreadPoint> SpreadCurve { get; set; } = new();
    public List<LiveAssetRank> LatestRankings { get; set; } = new();
}

public sealed class QuantCrossSectionalEngine
{
    private readonly MarketDataService _marketData;
    private readonly ILogger<QuantCrossSectionalEngine> _logger;

    public static readonly string[] DefaultUniverse =
    {
        "NVDA", "AAPL", "MSFT", "AMZN", "GOOGL", "META", "AVGO", "AMD",
        "JPM", "BAC", "GS", "UNH", "LLY", "JNJ", "XOM", "CVX",
        "CAT", "GE", "WMT", "COST", "PG", "HD", "NFLX", "TSLA"
    };

    private static readonly (string Id, string Name)[] FactorDefs =
    {
        ("momentum_12_1", "12-1 Momentum"),
        ("momentum_3m", "3M Momentum (63D)"),
        ("low_volatility", "Low Volatility (-63D Vol)"),
        ("risk_adjusted_mom", "Risk-Adj Momentum (Sharpe)"),
        ("short_reversal", "Short-Term Reversal (-5D)"),
        ("trend_strength", "Trend Strength (Px/SMA200)"),
    };

    public QuantCrossSectionalEngine(MarketDataService marketData, ILogger<QuantCrossSectionalEngine> logger)
    {
        _marketData = marketData;
        _logger = logger;
    }

    public async Task<FactorIcResult> RunFactorResearchAsync(FactorIcRequest req, CancellationToken ct = default)
    {
        var universe = (req.Symbols != null && req.Symbols.Count >= 5 ? req.Symbols : DefaultUniverse.ToList())
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .Take(35)
            .ToList();

        // Fetch 2Y+ daily closes in parallel (max 6 concurrent)
        using var sem = new SemaphoreSlim(6);
        var fetched = new Dictionary<string, Dictionary<DateTime, double>>();
        var tasks = universe.Select(async sym =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var bars = await _marketData.GetHistoricalDataAsync(sym, 650);
                if (bars == null || bars.Count < 220) return (sym, (Dictionary<DateTime, double>?)null);
                var map = bars
                    .Where(b => (b.Close > 0 || b.Price > 0))
                    .GroupBy(b => b.Timestamp.Date)
                    .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Timestamp).Last().Close > 0 ? g.OrderBy(x => x.Timestamp).Last().Close : g.OrderBy(x => x.Timestamp).Last().Price);
                return (sym, map);
            }
            catch
            {
                return (sym, (Dictionary<DateTime, double>?)null);
            }
            finally { sem.Release(); }
        });

        foreach (var (sym, map) in await Task.WhenAll(tasks))
        {
            if (map != null && map.Count >= 220) fetched[sym] = map;
        }

        if (fetched.Count < 5)
            throw new InvalidOperationException($"Need at least 5 assets with 1Y+ history for cross-sectional factor research (loaded {fetched.Count}).");

        // Build common sorted trading calendar
        var dateCounts = new Dictionary<DateTime, int>();
        foreach (var map in fetched.Values)
            foreach (var dt in map.Keys)
                dateCounts[dt] = dateCounts.GetValueOrDefault(dt) + 1;

        int minCoverage = Math.Max(5, (int)(fetched.Count * 0.85));
        var calendar = dateCounts.Where(kv => kv.Value >= minCoverage).Select(kv => kv.Key).OrderBy(d => d).ToList();
        if (calendar.Count < 230)
            throw new InvalidOperationException($"Insufficient aligned trading days ({calendar.Count}) across universe.");

        var symbols = fetched.Keys.OrderBy(s => s).ToList();
        int T = calendar.Count;
        int N = symbols.Count;

        // Build price matrix P[t, s] with forward-fill for isolated missing days
        var P = new double[T, N];
        for (int s = 0; s < N; s++)
        {
            var map = fetched[symbols[s]];
            double last = 0;
            for (int t = 0; t < T; t++)
            {
                if (map.TryGetValue(calendar[t], out var px) && px > 0) last = px;
                P[t, s] = last;
            }
        }

        int fwd = Math.Clamp(req.ForwardDays, 5, 63);
        int step = Math.Clamp(req.RebalanceStepDays, 5, 42);
        string selectedId = FactorDefs.Any(f => f.Id.Equals(req.Factor, StringComparison.OrdinalIgnoreCase))
            ? req.Factor.ToLowerInvariant()
            : "momentum_12_1";

        var summaries = new List<FactorSummaryRow>();
        List<QuantileSpreadPoint> selectedCurve = new();
        double selLongShortTotal = 0;
        double selLongShortSharpe = 0;
        int selPeriods = 0;

        foreach (var (fid, fname) in FactorDefs)
        {
            var eval = EvaluateFactor(fid, fname, P, calendar, N, T, fwd, step);
            summaries.Add(eval.Summary);
            if (fid == selectedId)
            {
                selectedCurve = eval.Curve;
                selLongShortTotal = eval.TotalSpreadPct;
                selLongShortSharpe = eval.SpreadSharpe;
                selPeriods = eval.Periods;
            }
        }

        // Factor decay curve for selected factor across 5D, 10D, 21D, 42D, 63D horizons
        var decay = new List<FactorDecayPoint>();
        foreach (int h in new[] { 5, 10, 21, 42, 63 })
        {
            var dEval = EvaluateFactor(selectedId, selectedId, P, calendar, N, T, h, Math.Min(h, 21));
            decay.Add(new FactorDecayPoint(h, dEval.Summary.MeanRankIc, dEval.Summary.TStat));
        }

        // Latest cross-sectional rankings at t = T - 1
        var latestRaw = new List<(int Idx, double Val)>();
        for (int s = 0; s < N; s++)
        {
            double? v = ComputeFactorValue(selectedId, P, T - 1, s);
            if (v.HasValue && double.IsFinite(v.Value)) latestRaw.Add((s, v.Value));
        }
        double meanF = latestRaw.Count > 0 ? latestRaw.Average(x => x.Val) : 0;
        double stdF = latestRaw.Count > 1 ? latestRaw.Select(x => x.Val).StandardDeviation() : 1.0;
        if (stdF < 1e-9) stdF = 1.0;

        var sortedLatest = latestRaw.OrderByDescending(x => x.Val).ToList();
        var latestRankings = new List<LiveAssetRank>(sortedLatest.Count);
        for (int rank = 0; rank < sortedLatest.Count; rank++)
        {
            var (s, val) = sortedLatest[rank];
            int q = Math.Clamp(5 - (int)Math.Floor((rank * 5.0) / sortedLatest.Count), 1, 5);
            double ret21 = (T > 22 && P[T - 22, s] > 0) ? ((P[T - 1, s] / P[T - 22, s]) - 1.0) * 100.0 : 0;
            double vol63 = ComputeVol(P, T - 1, s, 63) * 100.0;
            latestRankings.Add(new LiveAssetRank(
                symbols[s],
                Math.Round(val * 100.0, 2),
                Math.Round((val - meanF) / stdF, 2),
                q,
                q == 5 ? "LONG (Q5)" : q == 1 ? "SHORT (Q1)" : $"Q{q}",
                Math.Round(ret21, 2),
                Math.Round(vol63, 1)));
        }

        var selSum = summaries.First(x => x.FactorId == selectedId);
        return new FactorIcResult
        {
            SelectedFactor = selectedId,
            SelectedFactorName = selSum.FactorName,
            UniverseSize = N,
            RebalancePeriods = selPeriods,
            ForwardDays = fwd,
            MeanRankIc = selSum.MeanRankIc,
            Icir = selSum.Icir,
            TStat = selSum.TStat,
            PositiveIcPct = selSum.PositiveIcPct,
            LongShortTotalPct = Math.Round(selLongShortTotal, 2),
            LongShortSharpe = Math.Round(selLongShortSharpe, 2),
            AllFactors = summaries.OrderByDescending(s => Math.Abs(s.Icir)).ToList(),
            DecayCurve = decay,
            SpreadCurve = selectedCurve,
            LatestRankings = latestRankings,
        };
    }

    private static (FactorSummaryRow Summary, List<QuantileSpreadPoint> Curve, double TotalSpreadPct, double SpreadSharpe, int Periods) EvaluateFactor(
        string factorId, string factorName, double[,] P, List<DateTime> cal, int N, int T, int fwd, int step)
    {
        int startT = Math.Min(210, Math.Max(65, T - fwd - 40));
        var ics = new List<double>();
        var q5Rets = new List<double>();
        var q1Rets = new List<double>();
        var lsRets = new List<double>();
        var curve = new List<QuantileSpreadPoint>();

        double eqQ5 = 100.0, eqQ1 = 100.0, eqLs = 100.0;
        curve.Add(new QuantileSpreadPoint(cal[startT].ToString("yyyy-MM-dd"), 100, 100, 100));

        for (int t = startT; t + fwd < T; t += step)
        {
            var scores = new List<(double Score, double FwdRet)>(N);
            for (int s = 0; s < N; s++)
            {
                if (P[t, s] <= 0 || P[t + fwd, s] <= 0) continue;
                var fv = ComputeFactorValue(factorId, P, t, s);
                if (!fv.HasValue || !double.IsFinite(fv.Value)) continue;
                double fwdRet = (P[t + fwd, s] / P[t, s]) - 1.0;
                scores.Add((fv.Value, fwdRet));
            }
            if (scores.Count < 5) continue;

            double ic = Correlation.Spearman(scores.Select(x => x.Score), scores.Select(x => x.FwdRet));
            if (double.IsFinite(ic)) ics.Add(ic);

            var ordered = scores.OrderByDescending(x => x.Score).ToList();
            int bucketSize = Math.Max(1, ordered.Count / 5);
            double r5 = ordered.Take(bucketSize).Average(x => x.FwdRet);
            double r1 = ordered.TakeLast(bucketSize).Average(x => x.FwdRet);
            double rLs = r5 - r1;

            q5Rets.Add(r5);
            q1Rets.Add(r1);
            lsRets.Add(rLs);

            eqQ5 *= (1.0 + r5);
            eqQ1 *= (1.0 + r1);
            eqLs *= (1.0 + rLs);
            curve.Add(new QuantileSpreadPoint(cal[t + fwd].ToString("yyyy-MM-dd"), Math.Round(eqQ5, 2), Math.Round(eqQ1, 2), Math.Round(eqLs, 2)));
        }

        double meanIc = ics.Count > 0 ? ics.Average() : 0;
        double stdIc = ics.Count > 1 ? ics.StandardDeviation() : 0;
        double icir = stdIc > 1e-9 ? meanIc / stdIc : 0;
        double tStat = stdIc > 1e-9 ? meanIc * Math.Sqrt(ics.Count) / stdIc : 0;
        double posPct = ics.Count > 0 ? (ics.Count(x => x > 0) * 100.0) / ics.Count : 0;

        double periodsPerYear = 252.0 / Math.Max(1, step);
        double q5Ann = q5Rets.Count > 0 ? q5Rets.Average() * periodsPerYear * 100.0 : 0;
        double q1Ann = q1Rets.Count > 0 ? q1Rets.Average() * periodsPerYear * 100.0 : 0;
        double lsAnn = lsRets.Count > 0 ? lsRets.Average() * periodsPerYear * 100.0 : 0;
        double lsStd = lsRets.Count > 1 ? lsRets.StandardDeviation() : 0;
        double lsSharpe = lsStd > 1e-9 ? (lsRets.Average() / lsStd) * Math.Sqrt(periodsPerYear) : 0;

        var summary = new FactorSummaryRow(
            factorId,
            factorName,
            Math.Round(meanIc, 4),
            Math.Round(stdIc, 4),
            Math.Round(icir, 2),
            Math.Round(tStat, 2),
            Math.Round(posPct, 1),
            Math.Round(lsAnn, 2),
            Math.Round(q5Ann, 2),
            Math.Round(q1Ann, 2));

        return (summary, curve, eqLs - 100.0, lsSharpe, ics.Count);
    }

    private static double? ComputeFactorValue(string factorId, double[,] P, int t, int s)
    {
        double cur = P[t, s];
        if (cur <= 0) return null;
        return factorId switch
        {
            "momentum_12_1" when t >= 210 && P[t - 210, s] > 0 && P[t - 21, s] > 0
                => (P[t - 21, s] / P[t - 210, s]) - 1.0,
            "momentum_3m" when t >= 63 && P[t - 63, s] > 0
                => (cur / P[t - 63, s]) - 1.0,
            "short_reversal" when t >= 5 && P[t - 5, s] > 0
                => -((cur / P[t - 5, s]) - 1.0),
            "low_volatility" when t >= 64
                => -ComputeVol(P, t, s, 63),
            "risk_adjusted_mom" when t >= 126 && P[t - 126, s] > 0
                => ((cur / P[t - 126, s]) - 1.0) / Math.Max(0.05, ComputeVol(P, t, s, 126)),
            "trend_strength" when t >= 200
                => ComputeSmaGap(P, t, s, 200),
            _ => t >= 63 && P[t - 63, s] > 0 ? (cur / P[t - 63, s]) - 1.0 : null,
        };
    }

    private static double ComputeVol(double[,] P, int t, int s, int win)
    {
        int start = Math.Max(1, t - win + 1);
        var rets = new List<double>(win);
        for (int i = start; i <= t; i++)
        {
            if (P[i - 1, s] > 0 && P[i, s] > 0) rets.Add((P[i, s] / P[i - 1, s]) - 1.0);
        }
        return rets.Count > 2 ? rets.StandardDeviation() * Math.Sqrt(252.0) : 0.25;
    }

    private static double ComputeSmaGap(double[,] P, int t, int s, int win)
    {
        double sum = 0;
        int cnt = 0;
        for (int i = Math.Max(0, t - win + 1); i <= t; i++)
        {
            if (P[i, s] > 0) { sum += P[i, s]; cnt++; }
        }
        double sma = cnt > 0 ? sum / cnt : P[t, s];
        return sma > 0 ? (P[t, s] / sma) - 1.0 : 0;
    }
}
