using MathNet.Numerics.Distributions;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Statistics;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed class RegimeCorrelationRequest
{
    public List<string>? Symbols { get; set; }
    public int LookbackDays { get; set; } = 126;
    public string ShockPreset { get; set; } = "equity_crash"; // equity_crash | rate_spike | oil_shock | usd_surge
}

public sealed record AssetRegimeRow(
    string Symbol,
    double LastPrice,
    double Ret21dPct,
    double Ret63dPct,
    double AnnVolPct,
    double BetaToSpy,
    string Regime,
    double ShockImpactPct);

public sealed class RegimeCorrelationResult
{
    public List<string> Symbols { get; set; } = new();
    public int LookbackDays { get; set; }
    public int AlignedDays { get; set; }
    public string ShockName { get; set; } = string.Empty;
    public double AvgPairwiseCorrelation { get; set; }
    public List<List<double>> CorrelationMatrix { get; set; } = new();
    public List<AssetRegimeRow> Regimes { get; set; } = new();
}

public sealed class MonteCarloFanRequest
{
    public Dictionary<string, double>? Weights { get; set; }
    public double InitialCapital { get; set; } = 100_000;
    public int HorizonDays { get; set; } = 252;
    public int Paths { get; set; } = 2000;
    public int LookbackDays { get; set; } = 252;
}

public sealed record MonteCarloFanPoint(
    int Day,
    double P5,
    double P25,
    double P50,
    double P75,
    double P95);

public sealed class MonteCarloFanResult
{
    public Dictionary<string, double> Weights { get; set; } = new();
    public double InitialCapital { get; set; }
    public int HorizonDays { get; set; }
    public int PathsSimulated { get; set; }
    public double ExpectedAnnualReturnPct { get; set; }
    public double ExpectedAnnualVolPct { get; set; }
    public double MedianTerminalValue { get; set; }
    public double MeanTerminalValue { get; set; }
    public double P5TerminalValue { get; set; }
    public double P95TerminalValue { get; set; }
    public double Cvar95TerminalValue { get; set; }
    public double ProbOfProfitPct { get; set; }
    public double ProbOf20PctDrawdownPct { get; set; }
    public List<MonteCarloFanPoint> FanSeries { get; set; } = new();
}

public sealed class QuantRegimeMonteCarloEngine
{
    private readonly MarketDataService _marketData;

    public static readonly string[] DefaultCrossAsset =
    {
        "SPY", "QQQ", "IWM", "TLT", "GLD", "USO", "UUP", "BTC-USD", "NVDA", "XOM"
    };

    public QuantRegimeMonteCarloEngine(MarketDataService marketData)
    {
        _marketData = marketData;
    }

    public async Task<RegimeCorrelationResult> RunRegimeAndCorrelationAsync(RegimeCorrelationRequest req, CancellationToken ct = default)
    {
        var syms = (req.Symbols != null && req.Symbols.Count >= 2 ? req.Symbols : DefaultCrossAsset.ToList())
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .Take(14)
            .ToList();

        var shockSpec = (req.ShockPreset ?? "equity_crash").Trim().ToLowerInvariant() switch
        {
            "rate_spike" => ("10Y Rates +75bp (TLT -6%)", "TLT", -0.06),
            "oil_shock" => ("Oil Supply Shock (USO +20%)", "USO", 0.20),
            "usd_surge" => ("USD Liquidity Squeeze (UUP +5%)", "UUP", 0.05),
            _ => ("Equity Risk-Off (SPY -10%)", "SPY", -0.10),
        };

        var fetchSet = new HashSet<string>(syms, StringComparer.OrdinalIgnoreCase) { "SPY", shockSpec.Item2 };
        int lookback = Math.Clamp(req.LookbackDays, 30, 504);

        var tasks = fetchSet.ToDictionary(s => s, s => _marketData.GetHistoricalDataAsync(s, Math.Max(300, lookback + 100)));
        await Task.WhenAll(tasks.Values);

        var priceMaps = new Dictionary<string, Dictionary<DateTime, double>>();
        foreach (var (sym, task) in tasks)
        {
            var bars = task.Result;
            if (bars == null || bars.Count < 40) continue;
            priceMaps[sym] = bars
                .Where(b => b.Close > 0 || b.Price > 0)
                .GroupBy(b => b.Timestamp.Date)
                .ToDictionary(g => g.Key, g => { var last = g.OrderBy(x => x.Timestamp).Last(); return last.Close > 0 ? last.Close : last.Price; });
        }

        var active = syms.Where(priceMaps.ContainsKey).ToList();
        if (active.Count < 2)
            throw new InvalidOperationException("Need at least 2 symbols with daily history for correlation & regime analysis.");

        var cal = active
            .Select(s => priceMaps[s].Keys.AsEnumerable())
            .Aggregate((a, b) => a.Intersect(b))
            .OrderBy(d => d)
            .ToList();

        if (cal.Count < 30)
            throw new InvalidOperationException($"Insufficient aligned trading days ({cal.Count}) across requested assets.");

        int T = cal.Count;
        int win = Math.Min(lookback, T - 1);
        int startIdx = T - 1 - win;

        // Build daily return arrays over trailing window
        var retSeries = new Dictionary<string, double[]>();
        foreach (var sym in fetchSet.Where(priceMaps.ContainsKey))
        {
            var map = priceMaps[sym];
            var arr = new double[win];
            for (int i = 0; i < win; i++)
            {
                double p0 = map.TryGetValue(cal[startIdx + i], out var v0) ? v0 : 0;
                double p1 = map.TryGetValue(cal[startIdx + i + 1], out var v1) ? v1 : 0;
                arr[i] = (p0 > 0 && p1 > 0) ? (p1 / p0) - 1.0 : 0.0;
            }
            retSeries[sym] = arr;
        }

        // NxN Correlation matrix
        int N = active.Count;
        var matrix = new List<List<double>>(N);
        var offDiag = new List<double>();
        for (int i = 0; i < N; i++)
        {
            var row = new List<double>(N);
            for (int j = 0; j < N; j++)
            {
                if (i == j) { row.Add(1.0); continue; }
                var c = Correlation.Pearson(retSeries[active[i]], retSeries[active[j]]);
                double clean = double.IsFinite(c) ? Math.Round(c, 3) : 0.0;
                row.Add(clean);
                if (j > i) offDiag.Add(clean);
            }
            matrix.Add(row);
        }

        var spyRets = retSeries.GetValueOrDefault("SPY") ?? retSeries[active[0]];
        double spyVar = Math.Max(1e-10, spyRets.Variance());
        var shockRets = retSeries.GetValueOrDefault(shockSpec.Item2) ?? spyRets;
        double shockVar = Math.Max(1e-10, shockRets.Variance());

        var regimes = new List<AssetRegimeRow>(N);
        foreach (var sym in active)
        {
            var map = priceMaps[sym];
            var prices = cal.Select(d => map[d]).ToArray();
            var rets = retSeries[sym];
            double lastPx = prices[^1];
            double r21 = T > 22 ? ((lastPx / prices[T - 22]) - 1.0) * 100.0 : 0;
            double r63 = T > 64 ? ((lastPx / prices[T - 64]) - 1.0) * 100.0 : 0;
            double annVol = rets.StandardDeviation() * Math.Sqrt(252.0) * 100.0;

            double covSpy = Covariance(rets, spyRets);
            double betaSpy = covSpy / spyVar;

            double covShock = Covariance(rets, shockRets);
            double betaShock = covShock / shockVar;
            double shockImpact = betaShock * shockSpec.Item3 * 100.0;

            // Regime detection: Trend (Price vs SMA50 & SMA200) + Volatility Regime
            double sma50 = prices.TakeLast(Math.Min(50, T)).Average();
            double sma200 = prices.TakeLast(Math.Min(200, T)).Average();
            double recentVol20 = rets.TakeLast(Math.Min(20, rets.Length)).StandardDeviation() * Math.Sqrt(252.0) * 100.0;
            bool highVol = recentVol20 > annVol * 1.15 || recentVol20 > 30.0;

            string regime = (lastPx > sma50 && lastPx > sma200)
                ? (highVol ? "BULL_VOLATILE" : "BULL_QUIET")
                : (lastPx < sma50 && lastPx < sma200)
                    ? (highVol ? "BEAR_CRASH" : "BEAR_TREND")
                    : "MEAN_REVERTING";

            regimes.Add(new AssetRegimeRow(
                sym,
                Math.Round(lastPx, 2),
                Math.Round(r21, 2),
                Math.Round(r63, 2),
                Math.Round(annVol, 1),
                Math.Round(betaSpy, 2),
                regime,
                Math.Round(shockImpact, 2)));
        }

        return new RegimeCorrelationResult
        {
            Symbols = active,
            LookbackDays = win,
            AlignedDays = T,
            ShockName = shockSpec.Item1,
            AvgPairwiseCorrelation = offDiag.Count > 0 ? Math.Round(offDiag.Average(), 3) : 0,
            CorrelationMatrix = matrix,
            Regimes = regimes,
        };
    }

    public async Task<MonteCarloFanResult> RunMonteCarloFanAsync(MonteCarloFanRequest req, CancellationToken ct = default)
    {
        var rawWeights = (req.Weights != null && req.Weights.Count > 0)
            ? req.Weights
            : new Dictionary<string, double> { ["NVDA"] = 0.30, ["MSFT"] = 0.25, ["GLD"] = 0.25, ["TLT"] = 0.20 };

        double wSum = rawWeights.Values.Where(v => v > 0).Sum();
        var weights = rawWeights
            .Where(kv => kv.Value > 0 && !string.IsNullOrWhiteSpace(kv.Key))
            .ToDictionary(kv => kv.Key.Trim().ToUpperInvariant(), kv => Math.Round(kv.Value / Math.Max(1e-9, wSum), 4));

        var assets = weights.Keys.ToList();
        int lookback = Math.Clamp(req.LookbackDays, 60, 756);
        int horizon = Math.Clamp(req.HorizonDays, 21, 504);
        int paths = Math.Clamp(req.Paths, 250, 5000);
        double capital = req.InitialCapital > 0 ? req.InitialCapital : 100_000;

        var tasks = assets.ToDictionary(s => s, s => _marketData.GetHistoricalDataAsync(s, lookback + 40));
        await Task.WhenAll(tasks.Values);

        var maps = new Dictionary<string, Dictionary<DateTime, double>>();
        foreach (var (sym, task) in tasks)
        {
            var bars = task.Result;
            if (bars == null || bars.Count < 40) continue;
            maps[sym] = bars
                .Where(b => b.Close > 0 || b.Price > 0)
                .GroupBy(b => b.Timestamp.Date)
                .ToDictionary(g => g.Key, g => { var last = g.OrderBy(x => x.Timestamp).Last(); return last.Close > 0 ? last.Close : last.Price; });
        }

        assets = assets.Where(maps.ContainsKey).ToList();
        if (assets.Count == 0)
            throw new InvalidOperationException("No valid historical data found for Monte Carlo portfolio assets.");

        // Re-normalize weights for loaded assets
        double activeSum = assets.Sum(a => weights[a]);
        weights = assets.ToDictionary(a => a, a => weights[a] / Math.Max(1e-9, activeSum));

        var cal = assets.Select(s => maps[s].Keys.AsEnumerable()).Aggregate((a, b) => a.Intersect(b)).OrderBy(d => d).ToList();
        int n = Math.Min(lookback, cal.Count - 1);
        if (n < 20)
            throw new InvalidOperationException($"Insufficient aligned history ({n} days) for Monte Carlo covariance estimation.");

        int m = assets.Count;
        var means = Vector<double>.Build.Dense(m);
        var centered = Matrix<double>.Build.Dense(n, m);

        int start = cal.Count - 1 - n;
        for (int j = 0; j < m; j++)
        {
            var map = maps[assets[j]];
            var logRets = new double[n];
            for (int i = 0; i < n; i++)
            {
                logRets[i] = Math.Log(map[cal[start + i + 1]] / map[cal[start + i]]);
            }
            double mu = logRets.Average();
            means[j] = mu;
            for (int i = 0; i < n; i++) centered[i, j] = logRets[i] - mu;
        }

        var cov = (centered.TransposeThisAndMultiply(centered)) / Math.Max(1, n - 1);
        var cholL = (cov + (Matrix<double>.Build.DenseIdentity(m) * 1e-10)).Cholesky().Factor;
        var wVec = Vector<double>.Build.Dense(m, j => weights[assets[j]]);

        double portDailyMean = wVec.DotProduct(means);
        double portDailyVar = wVec.DotProduct(cov * wVec);
        double portAnnRetPct = portDailyMean * 252.0 * 100.0;
        double portAnnVolPct = Math.Sqrt(Math.Max(0, portDailyVar)) * Math.Sqrt(252.0) * 100.0;

        // Sample checkpoints along horizon (~40 points for crisp SVG fan chart)
        int numChecks = Math.Min(42, horizon);
        var checkDays = Enumerable.Range(0, numChecks + 1)
            .Select(i => (int)Math.Round((double)i * horizon / numChecks))
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        var checkSet = new Dictionary<int, int>();
        for (int idx = 0; idx < checkDays.Count; idx++) checkSet[checkDays[idx]] = idx;

        var snapshots = new double[checkDays.Count][];
        for (int idx = 0; idx < checkDays.Count; idx++) snapshots[idx] = new double[paths];

        var normal = new Normal(0.0, 1.0);
        var z = Vector<double>.Build.Dense(m);
        int dd20Hits = 0;

        for (int p = 0; p < paths; p++)
        {
            double val = capital;
            double peak = capital;
            bool hit20Dd = false;
            snapshots[0][p] = val;

            for (int d = 1; d <= horizon; d++)
            {
                for (int j = 0; j < m; j++) z[j] = normal.Sample();
                var assetLogRet = means + (cholL * z);
                // Portfolio single-day return (weighted arithmetic approximation from correlated GBM)
                double dayPortRet = 0;
                for (int j = 0; j < m; j++) dayPortRet += weights[assets[j]] * (Math.Exp(assetLogRet[j]) - 1.0);
                val *= Math.Max(0.01, 1.0 + dayPortRet);
                if (val > peak) peak = val;
                if (((peak - val) / peak) >= 0.20) hit20Dd = true;

                if (checkSet.TryGetValue(d, out int snapIdx))
                    snapshots[snapIdx][p] = val;
            }
            if (hit20Dd) dd20Hits++;
        }

        var fan = new List<MonteCarloFanPoint>(checkDays.Count);
        for (int idx = 0; idx < checkDays.Count; idx++)
        {
            var arr = snapshots[idx];
            Array.Sort(arr);
            fan.Add(new MonteCarloFanPoint(
                checkDays[idx],
                Math.Round(Quantile(arr, 0.05), 0),
                Math.Round(Quantile(arr, 0.25), 0),
                Math.Round(Quantile(arr, 0.50), 0),
                Math.Round(Quantile(arr, 0.75), 0),
                Math.Round(Quantile(arr, 0.95), 0)));
        }

        var terminal = snapshots[^1]; // already sorted!
        int tailCount = Math.Max(1, (int)(paths * 0.05));
        double cvar95 = terminal.Take(tailCount).Average();
        int profitCount = terminal.Count(v => v > capital);

        return new MonteCarloFanResult
        {
            Weights = weights.ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 4)),
            InitialCapital = Math.Round(capital, 2),
            HorizonDays = horizon,
            PathsSimulated = paths,
            ExpectedAnnualReturnPct = Math.Round(portAnnRetPct, 2),
            ExpectedAnnualVolPct = Math.Round(portAnnVolPct, 2),
            MedianTerminalValue = Math.Round(Quantile(terminal, 0.50), 0),
            MeanTerminalValue = Math.Round(terminal.Average(), 0),
            P5TerminalValue = Math.Round(Quantile(terminal, 0.05), 0),
            P95TerminalValue = Math.Round(Quantile(terminal, 0.95), 0),
            Cvar95TerminalValue = Math.Round(cvar95, 0),
            ProbOfProfitPct = Math.Round((profitCount * 100.0) / paths, 1),
            ProbOf20PctDrawdownPct = Math.Round((dd20Hits * 100.0) / paths, 1),
            FanSeries = fan,
        };
    }

    private static double Covariance(double[] x, double[] y)
    {
        int n = Math.Min(x.Length, y.Length);
        if (n < 2) return 0;
        double mx = x.Take(n).Average(), my = y.Take(n).Average();
        double sum = 0;
        for (int i = 0; i < n; i++) sum += (x[i] - mx) * (y[i] - my);
        return sum / (n - 1);
    }

    private static double Quantile(double[] sorted, double q)
    {
        int idx = Math.Clamp((int)Math.Floor(q * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[idx];
    }
}
