using MathNet.Numerics.Statistics;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed class PortfolioBacktestRequest
{
    public List<string>? Symbols { get; set; }
    public string Strategy { get; set; } = "momentum_top_k"; // momentum_top_k | inverse_vol_parity | equal_weight_rebal | pairs_stat_arb
    public int LookbackDays { get; set; } = 504; // ~2 years
    public int RebalanceDays { get; set; } = 21; // monthly
    public int TopK { get; set; } = 3;
    public int MomentumWindow { get; set; } = 63;
    public double EntryZ { get; set; } = 2.0;
    public double ExitZ { get; set; } = 0.5;
    public double InitialCapital { get; set; } = 100_000;
    public double CostBps { get; set; } = 10.0;
}

public sealed record PortfolioEquityPoint(string Date, double Portfolio, double Benchmark, double DrawdownPct);

public sealed record PortfolioAllocationRow(string Symbol, double WeightPct, double RecentScore);

public sealed record RebalanceEventRow(string Date, string Action, string Holdings, double TurnoverPct);

public sealed class PortfolioBacktestResult
{
    public string Strategy { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Universe { get; set; } = new();
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public int TradingDays { get; set; }
    public double InitialCapital { get; set; }
    public double FinalEquity { get; set; }
    public double TotalReturnPct { get; set; }
    public double CagrPct { get; set; }
    public double BenchmarkReturnPct { get; set; }
    public double ExcessReturnPct { get; set; }
    public double AnnualizedVolPct { get; set; }
    public double SharpeRatio { get; set; }
    public double SortinoRatio { get; set; }
    public double CalmarRatio { get; set; }
    public double MaxDrawdownPct { get; set; }
    public double AvgMonthlyTurnoverPct { get; set; }
    public double TotalCosts { get; set; }
    public double? PairsHedgeRatio { get; set; }
    public double? PairsCurrentZScore { get; set; }
    public int RebalanceCount { get; set; }
    public List<PortfolioEquityPoint> EquityCurve { get; set; } = new();
    public List<PortfolioAllocationRow> LatestWeights { get; set; } = new();
    public List<RebalanceEventRow> Events { get; set; } = new();
}

public sealed class QuantPortfolioBacktestEngine
{
    private readonly MarketDataService _marketData;

    public QuantPortfolioBacktestEngine(MarketDataService marketData)
    {
        _marketData = marketData;
    }

    public async Task<PortfolioBacktestResult> RunAsync(PortfolioBacktestRequest req, CancellationToken ct = default)
    {
        var strat = (req.Strategy ?? "momentum_top_k").Trim().ToLowerInvariant();
        var symbols = (req.Symbols != null && req.Symbols.Count >= 2
                ? req.Symbols
                : new List<string> { "NVDA", "MSFT", "AAPL", "AMZN", "META", "GLD", "TLT", "XOM" })
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .Take(20)
            .ToList();

        var fetchList = new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase) { "SPY" };
        int barLimit = Math.Clamp(req.LookbackDays + 120, 300, 1500);

        var tasks = fetchList.ToDictionary(s => s, s => _marketData.GetHistoricalDataAsync(s, barLimit));
        await Task.WhenAll(tasks.Values);

        var maps = new Dictionary<string, Dictionary<DateTime, double>>();
        foreach (var (sym, task) in tasks)
        {
            var bars = task.Result;
            if (bars == null || bars.Count < 80) continue;
            maps[sym] = bars
                .Where(b => b.Close > 0 || b.Price > 0)
                .GroupBy(b => b.Timestamp.Date)
                .ToDictionary(g => g.Key, g => { var last = g.OrderBy(x => x.Timestamp).Last(); return last.Close > 0 ? last.Close : last.Price; });
        }

        var activeSymbols = symbols.Where(maps.ContainsKey).ToList();
        if (activeSymbols.Count < 2)
            throw new InvalidOperationException("Need at least 2 valid symbols with historical bars for multi-asset backtest.");
        if (!maps.ContainsKey("SPY"))
            maps["SPY"] = maps[activeSymbols[0]];

        // Common trading calendar across active symbols + SPY
        var cal = activeSymbols
            .Select(s => maps[s].Keys.AsEnumerable())
            .Append(maps["SPY"].Keys)
            .Aggregate((a, b) => a.Intersect(b))
            .OrderBy(d => d)
            .ToList();

        if (cal.Count < 90)
            throw new InvalidOperationException($"Insufficient aligned trading days ({cal.Count}) across portfolio symbols.");

        int T = cal.Count;
        int N = activeSymbols.Count;
        var P = new double[T, N];
        var spy = new double[T];
        for (int t = 0; t < T; t++)
        {
            spy[t] = maps["SPY"][cal[t]];
            for (int s = 0; s < N; s++) P[t, s] = maps[activeSymbols[s]][cal[t]];
        }

        if (strat == "pairs_stat_arb")
        {
            return RunPairsStatArb(req, activeSymbols, P, spy, cal);
        }

        int momWin = Math.Clamp(req.MomentumWindow, 10, Math.Min(126, T / 3));
        int rebalStep = Math.Clamp(req.RebalanceDays, 5, 63);
        int topK = Math.Clamp(req.TopK, 1, N);
        int warmup = Math.Min(Math.Max(momWin + 1, 64), T - 30);
        double capital = req.InitialCapital > 0 ? req.InitialCapital : 100_000;
        double costRate = Math.Max(0, req.CostBps) / 10_000.0;

        var weights = new double[N];
        var latestScores = new double[N];
        double equity = capital;
        double benchStart = spy[warmup];
        double totalCosts = 0;
        var turnovers = new List<double>();
        var events = new List<RebalanceEventRow>();
        var rawCurve = new List<(DateTime Date, double Equity, double Bench)>(T - warmup);

        for (int t = warmup; t < T; t++)
        {
            // Mark-to-market daily return using weights held since previous close
            if (t > warmup)
            {
                double dayRet = 0;
                for (int s = 0; s < N; s++)
                {
                    if (weights[s] != 0 && P[t - 1, s] > 0)
                        dayRet += weights[s] * ((P[t, s] / P[t - 1, s]) - 1.0);
                }
                equity *= (1.0 + dayRet);
            }

            // Periodic rebalance (using information strictly up to t)
            if ((t - warmup) % rebalStep == 0)
            {
                var target = new double[N];
                var scores = new double[N];

                if (strat == "equal_weight_rebal")
                {
                    for (int s = 0; s < N; s++) { target[s] = 1.0 / N; scores[s] = 1.0; }
                }
                else if (strat == "inverse_vol_parity")
                {
                    var invVols = new double[N];
                    for (int s = 0; s < N; s++)
                    {
                        double vol = TrailingVol(P, t, s, 63);
                        invVols[s] = 1.0 / Math.Max(0.05, vol);
                        scores[s] = vol * 100.0;
                    }
                    double sumInv = invVols.Sum();
                    for (int s = 0; s < N; s++) target[s] = invVols[s] / sumInv;
                }
                else // momentum_top_k
                {
                    for (int s = 0; s < N; s++)
                        scores[s] = ((P[t, s] / P[t - momWin, s]) - 1.0) * 100.0;
                    var winners = Enumerable.Range(0, N).OrderByDescending(s => scores[s]).Take(topK).ToList();
                    foreach (var s in winners) target[s] = 1.0 / winners.Count;
                }

                double turnover = 0;
                for (int s = 0; s < N; s++) turnover += Math.Abs(target[s] - weights[s]);
                double cost = equity * turnover * costRate;
                equity -= cost;
                totalCosts += cost;
                turnovers.Add(turnover * 100.0);
                weights = target;
                latestScores = scores;

                var held = Enumerable.Range(0, N)
                    .Where(s => weights[s] > 0.005)
                    .OrderByDescending(s => weights[s])
                    .Select(s => $"{activeSymbols[s]}:{weights[s] * 100:F0}%");
                events.Add(new RebalanceEventRow(cal[t].ToString("yyyy-MM-dd"), "REBALANCE", string.Join(", ", held), Math.Round(turnover * 100.0, 1)));
            }

            double bench = capital * (spy[t] / benchStart);
            rawCurve.Add((cal[t], equity, bench));
        }

        string summary = strat switch
        {
            "equal_weight_rebal" => $"Equal-Weight Rebalanced Portfolio ({N} assets, every {rebalStep}d)",
            "inverse_vol_parity" => $"Dynamic Inverse-Volatility Risk Parity ({N} assets, every {rebalStep}d)",
            _ => $"Cross-Sectional Momentum Top-{topK} Rotation ({momWin}D lookback, every {rebalStep}d)",
        };

        var latestAlloc = Enumerable.Range(0, N)
            .Select(s => new PortfolioAllocationRow(activeSymbols[s], Math.Round(weights[s] * 100.0, 2), Math.Round(latestScores[s], 2)))
            .OrderByDescending(a => a.WeightPct)
            .ToList();

        return BuildResult(strat, summary, activeSymbols, capital, totalCosts, turnovers, rawCurve, latestAlloc, events, null, null);
    }

    private static PortfolioBacktestResult RunPairsStatArb(
        PortfolioBacktestRequest req,
        List<string> symbols,
        double[,] P,
        double[] spy,
        List<DateTime> cal)
    {
        int T = cal.Count;
        int win = Math.Clamp(req.MomentumWindow, 30, Math.Min(90, T / 3));
        double entryZ = Math.Clamp(req.EntryZ, 1.0, 3.5);
        double exitZ = Math.Clamp(req.ExitZ, 0.0, entryZ - 0.3);
        double stopZ = entryZ + 1.5;
        double capital = req.InitialCapital > 0 ? req.InitialCapital : 100_000;
        double costRate = Math.Max(0, req.CostBps) / 10_000.0;

        double equity = capital;
        double benchStart = spy[win];
        int position = 0; // +1 = Long S0 / Short S1; -1 = Short S0 / Long S1
        double activeBeta = 1.0;
        double totalCosts = 0;
        double lastZ = 0;
        var turnovers = new List<double>();
        var events = new List<RebalanceEventRow>();
        var rawCurve = new List<(DateTime Date, double Equity, double Bench)>(T - win);

        for (int t = win; t < T; t++)
        {
            // Realized P&L from previous close position
            if (t > win && position != 0)
            {
                double r0 = (P[t, 0] / P[t - 1, 0]) - 1.0;
                double r1 = (P[t, 1] / P[t - 1, 1]) - 1.0;
                double grossScale = 1.0 + Math.Abs(activeBeta);
                double spreadRet = position * (r0 - activeBeta * r1) / grossScale;
                equity *= (1.0 + spreadRet);
            }

            // Rolling OLS log-price hedge ratio over trailing window
            var log0 = new double[win];
            var log1 = new double[win];
            for (int k = 0; k < win; k++)
            {
                log0[k] = Math.Log(Math.Max(1e-6, P[t - win + 1 + k, 0]));
                log1[k] = Math.Log(Math.Max(1e-6, P[t - win + 1 + k, 1]));
            }
            double mean0 = log0.Average(), mean1 = log1.Average();
            double cov = 0, var1 = 0;
            for (int k = 0; k < win; k++)
            {
                cov += (log0[k] - mean0) * (log1[k] - mean1);
                var1 += Math.Pow(log1[k] - mean1, 2);
            }
            double beta = var1 > 1e-10 ? Math.Clamp(cov / var1, 0.2, 5.0) : 1.0;
            var spread = new double[win];
            for (int k = 0; k < win; k++) spread[k] = log0[k] - beta * log1[k];
            double spMean = spread.Average();
            double spStd = spread.StandardDeviation();
            double z = spStd > 1e-8 ? (spread[^1] - spMean) / spStd : 0;
            lastZ = z;

            int nextPos = position;
            string? action = null;
            if (position == 0)
            {
                if (z <= -entryZ) { nextPos = 1; activeBeta = beta; action = $"LONG SPREAD (z={z:F2})"; }
                else if (z >= entryZ) { nextPos = -1; activeBeta = beta; action = $"SHORT SPREAD (z={z:F2})"; }
            }
            else if (Math.Abs(z) <= exitZ || Math.Abs(z) >= stopZ)
            {
                nextPos = 0;
                action = Math.Abs(z) >= stopZ ? $"STOP-LOSS (z={z:F2})" : $"MEAN-REVERT EXIT (z={z:F2})";
            }

            if (nextPos != position)
            {
                double turn = nextPos == 0 || position == 0 ? 1.0 : 2.0;
                double cost = equity * turn * costRate;
                equity -= cost;
                totalCosts += cost;
                turnovers.Add(turn * 100.0);
                position = nextPos;
                events.Add(new RebalanceEventRow(
                    cal[t].ToString("yyyy-MM-dd"),
                    action ?? "TRADE",
                    position == 0 ? "FLAT" : $"{(position > 0 ? "+" : "-")}{symbols[0]} / {(position > 0 ? "-" : "+")}{activeBeta:F2}×{symbols[1]}",
                    Math.Round(turn * 100.0, 1)));
            }

            rawCurve.Add((cal[t], equity, capital * (spy[t] / benchStart)));
        }

        double denom = 1.0 + Math.Abs(activeBeta);
        var latestAlloc = new List<PortfolioAllocationRow>
        {
            new(symbols[0], Math.Round((position / denom) * 100.0, 1), Math.Round(lastZ, 2)),
            new(symbols[1], Math.Round((-position * activeBeta / denom) * 100.0, 1), Math.Round(activeBeta, 3)),
        };

        return BuildResult(
            "pairs_stat_arb",
            $"Market-Neutral Pairs Stat-Arb: {symbols[0]} / {symbols[1]} (Entry ±{entryZ:F1}σ, Exit ±{exitZ:F1}σ)",
            symbols.Take(2).ToList(),
            capital,
            totalCosts,
            turnovers,
            rawCurve,
            latestAlloc,
            events,
            Math.Round(activeBeta, 3),
            Math.Round(lastZ, 2));
    }

    private static PortfolioBacktestResult BuildResult(
        string strategy, string summary, List<string> universe, double capital, double totalCosts,
        List<double> turnovers, List<(DateTime Date, double Equity, double Bench)> rawCurve,
        List<PortfolioAllocationRow> latestWeights, List<RebalanceEventRow> events,
        double? hedgeRatio, double? currentZ)
    {
        double finalEq = rawCurve[^1].Equity;
        double finalBench = rawCurve[^1].Bench;
        double totRet = ((finalEq / capital) - 1.0) * 100.0;
        double benchRet = ((finalBench / capital) - 1.0) * 100.0;
        double years = Math.Max(1.0 / 252.0, (rawCurve[^1].Date - rawCurve[0].Date).TotalDays / 365.25);
        double cagr = (Math.Pow(Math.Max(0.01, finalEq / capital), 1.0 / years) - 1.0) * 100.0;

        var dailyRets = new List<double>(rawCurve.Count);
        double peak = rawCurve[0].Equity;
        double maxDd = 0;
        var fullPts = new List<PortfolioEquityPoint>(rawCurve.Count);

        for (int i = 0; i < rawCurve.Count; i++)
        {
            var p = rawCurve[i];
            if (i > 0 && rawCurve[i - 1].Equity > 0) dailyRets.Add((p.Equity / rawCurve[i - 1].Equity) - 1.0);
            if (p.Equity > peak) peak = p.Equity;
            double dd = peak > 0 ? ((p.Equity - peak) / peak) * 100.0 : 0;
            if (dd < maxDd) maxDd = dd;
            fullPts.Add(new PortfolioEquityPoint(p.Date.ToString("yyyy-MM-dd"), Math.Round(p.Equity, 2), Math.Round(p.Bench, 2), Math.Round(dd, 2)));
        }

        double meanR = dailyRets.Count > 0 ? dailyRets.Average() : 0;
        double stdR = dailyRets.Count > 1 ? dailyRets.StandardDeviation() : 0;
        double annVol = stdR * Math.Sqrt(252.0) * 100.0;
        double rfD = 0.0425 / 252.0;
        double sharpe = stdR > 1e-10 ? ((meanR - rfD) / stdR) * Math.Sqrt(252.0) : 0;
        var negs = dailyRets.Where(r => r < 0).ToList();
        double downDev = negs.Count > 0 ? Math.Sqrt(negs.Average(r => r * r)) : 0;
        double sortino = downDev > 1e-10 ? ((meanR - rfD) / downDev) * Math.Sqrt(252.0) : sharpe;
        double calmar = Math.Abs(maxDd) > 0.01 ? cagr / Math.Abs(maxDd) : 0;

        // Downsample equity curve to max 180 points
        var sampled = fullPts;
        if (fullPts.Count > 180)
        {
            sampled = new List<PortfolioEquityPoint>(180);
            double step = (double)(fullPts.Count - 1) / 179.0;
            for (int i = 0; i < 180; i++) sampled.Add(fullPts[(int)Math.Round(i * step)]);
        }

        return new PortfolioBacktestResult
        {
            Strategy = strategy,
            Summary = summary,
            Universe = universe,
            StartDate = rawCurve[0].Date.ToString("yyyy-MM-dd"),
            EndDate = rawCurve[^1].Date.ToString("yyyy-MM-dd"),
            TradingDays = rawCurve.Count,
            InitialCapital = Math.Round(capital, 2),
            FinalEquity = Math.Round(finalEq, 2),
            TotalReturnPct = Math.Round(totRet, 2),
            CagrPct = Math.Round(cagr, 2),
            BenchmarkReturnPct = Math.Round(benchRet, 2),
            ExcessReturnPct = Math.Round(totRet - benchRet, 2),
            AnnualizedVolPct = Math.Round(annVol, 2),
            SharpeRatio = Math.Round(sharpe, 2),
            SortinoRatio = Math.Round(sortino, 2),
            CalmarRatio = Math.Round(calmar, 2),
            MaxDrawdownPct = Math.Round(maxDd, 2),
            AvgMonthlyTurnoverPct = turnovers.Count > 0 ? Math.Round(turnovers.Average(), 1) : 0,
            TotalCosts = Math.Round(totalCosts, 2),
            PairsHedgeRatio = hedgeRatio,
            PairsCurrentZScore = currentZ,
            RebalanceCount = events.Count,
            EquityCurve = sampled,
            LatestWeights = latestWeights,
            Events = events.TakeLast(40).ToList(),
        };
    }

    private static double TrailingVol(double[,] P, int t, int s, int win)
    {
        var rets = new List<double>(win);
        for (int i = Math.Max(1, t - win + 1); i <= t; i++)
            if (P[i - 1, s] > 0 && P[i, s] > 0) rets.Add((P[i, s] / P[i - 1, s]) - 1.0);
        return rets.Count > 2 ? rets.StandardDeviation() * Math.Sqrt(252.0) : 0.25;
    }
}
