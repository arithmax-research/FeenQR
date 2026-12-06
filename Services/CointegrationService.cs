using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MathNet.Numerics.Distributions;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.LinearAlgebra.Double;
using MathNet.Numerics.Statistics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services
{
    public class CointegrationService
    {
        private readonly ILogger<CointegrationService> _logger;
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly MarketDataService? _marketDataService;

        public CointegrationService(
            ILogger<CointegrationService> logger,
            HttpClient httpClient,
            IConfiguration configuration,
            MarketDataService? marketDataService = null)
        {
            _logger = logger;
            _httpClient = httpClient;
            _configuration = configuration;
            _marketDataService = marketDataService;
        }

        public async Task<EngleGrangerTestResult> EngleGrangerTestAsync(string symbol1, string symbol2, int lookbackDays = 252)
        {
            var s1 = symbol1.Trim().ToUpperInvariant();
            var s2 = symbol2.Trim().ToUpperInvariant();
            _logger.LogInformation("Performing live Engle-Granger cointegration test for {Symbol1} vs {Symbol2} ({Days}d)", s1, s2, lookbackDays);

            var (_, aligned) = await EconometricDataHelper.FetchAlignedClosesAsync(
                new[] { s1, s2 }, Math.Max(60, lookbackDays), _marketDataService, _httpClient);

            var y = aligned[s1].Select(v => Math.Log(v)).ToArray();
            var x = aligned[s2].Select(v => Math.Log(v)).ToArray();
            int n = y.Length;
            if (n < 30)
                throw new InvalidOperationException($"Insufficient overlapping history for {s1} and {s2} ({n} days).");

            // Step 1: OLS log-price regression: log(P1) = alpha + beta * log(P2) + e_t
            var (alpha, beta) = EconometricDataHelper.SimpleOls(x, y);
            var resid = new double[n];
            for (int i = 0; i < n; i++)
                resid[i] = y[i] - (alpha + beta * x[i]);

            // Step 2: Augmented Dickey-Fuller test on OLS residuals (lag p = 1)
            double adfStat = EconometricDataHelper.ComputeAdfTStat(resid, lags: 1);

            // MacKinnon (1991/2010) 2-variable Engle-Granger critical values (constant, no trend)
            const double cv5 = -3.34;
            const double cv1 = -3.90;
            double pVal = EconometricDataHelper.ApproximateEngleGrangerPValue(adfStat);
            bool isCoint = adfStat < cv5;

            var interpretation = isCoint
                ? $"{s1} and {s2} are cointegrated at the {(adfStat < cv1 ? "1%" : "5%")} level (ADF t = {adfStat:F2} < {cv5:F2}, p ≈ {pVal:F4}, hedge β = {beta:F3} over {n} aligned days)."
                : $"No statistically significant cointegration detected between {s1} and {s2} (ADF t = {adfStat:F2} vs 5% CV {cv5:F2}, p ≈ {pVal:F4}, n = {n} days).";

            var recommendation = isCoint
                ? $"Stationary equilibrium spread detected (1 unit {s1} vs {beta:F2} units {s2}). Monitor rolling Z-score ±2σ extremes for mean-reversion entries."
                : $"Spread does not reject a unit root at 5%. Avoid pure mean-reversion pairs trading on {s1}/{s2} over this lookback window.";

            return new EngleGrangerTestResult
            {
                Symbol1 = s1,
                Symbol2 = s2,
                TestDate = DateTime.UtcNow,
                PValue = (decimal)Math.Round(pVal, 4),
                IsCointegrated = isCoint,
                CriticalValue5Pct = (decimal)cv5,
                CriticalValue1Pct = (decimal)cv1,
                BetaCoefficient = (decimal)Math.Round(beta, 4),
                Interpretation = interpretation,
                Recommendation = recommendation,
            };
        }

        public async Task<JohansenTestResult> JohansenTestAsync(string[] symbols, int lookbackDays = 252)
        {
            var cleanSyms = (symbols ?? Array.Empty<string>())
                .Select(s => s.Trim().ToUpperInvariant())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToArray();

            if (cleanSyms.Length < 2)
                throw new ArgumentException("Johansen test requires at least 2 distinct symbols.");

            _logger.LogInformation("Performing live Johansen cointegration test for {Symbols}", string.Join(", ", cleanSyms));

            var (_, aligned) = await EconometricDataHelper.FetchAlignedClosesAsync(
                cleanSyms, Math.Max(80, lookbackDays), _marketDataService, _httpClient);

            int k = cleanSyms.Length;
            int T = aligned[cleanSyms[0]].Length;
            if (T < 35)
                throw new InvalidOperationException($"Insufficient overlapping trading days ({T}) for Johansen test.");

            // Build log-price matrix Y (T x k)
            var Y = DenseMatrix.Create(T, k, (t, j) => Math.Log(aligned[cleanSyms[j]][t]));
            int nObs = T - 1;
            var dY = DenseMatrix.Create(nObs, k, (t, j) => Y[t + 1, j] - Y[t, j]);
            var lagY = DenseMatrix.Create(nObs, k, (t, j) => Y[t, j]);

            // Demean residuals R0 (dY) and R1 (lagY)
            var R0 = EconometricDataHelper.DemeanColumns(dY);
            var R1 = EconometricDataHelper.DemeanColumns(lagY);

            double invN = 1.0 / nObs;
            var reg = DenseMatrix.CreateIdentity(k) * 1e-9;
            var S00 = (R0.TransposeThisAndMultiply(R0) * invN) + reg;
            var S11 = (R1.TransposeThisAndMultiply(R1) * invN) + reg;
            var S01 = R0.TransposeThisAndMultiply(R1) * invN;
            var S10 = S01.Transpose();

            // Canonical correlation eigenvalues of M = S11^-1 S10 S00^-1 S01
            var M = S11.Inverse() * S10 * S00.Inverse() * S01;
            var evd = M.Evd();
            var lambdas = evd.EigenValues
                .Select(c => Math.Clamp(c.Real, 0.0, 0.999999))
                .OrderByDescending(v => v)
                .Take(k)
                .ToArray();

            // Osterwald-Lenum (1992) 5% Trace critical values by remaining dimension m = k - r
            var traceCv5Lookup = new Dictionary<int, decimal>
            {
                [1] = 3.84m,
                [2] = 15.49m,
                [3] = 29.80m,
                [4] = 47.86m,
                [5] = 69.82m,
                [6] = 95.75m,
            };

            var ranks = new int[k];
            var traceStats = new decimal[k];
            var maxEigStats = new decimal[k];
            var critVals = new decimal[k];

            int cointRank = 0;
            bool stopped = false;
            for (int r = 0; r < k; r++)
            {
                ranks[r] = r;
                double trace = 0.0;
                for (int i = r; i < k; i++)
                    trace += -nObs * Math.Log(1.0 - lambdas[i]);
                double maxEig = -nObs * Math.Log(1.0 - lambdas[r]);

                traceStats[r] = (decimal)Math.Round(trace, 2);
                maxEigStats[r] = (decimal)Math.Round(maxEig, 2);
                int m = k - r;
                critVals[r] = traceCv5Lookup.TryGetValue(m, out var cv) ? cv : (decimal)Math.Round(15.49 * m, 2);

                if (!stopped && traceStats[r] > critVals[r])
                    cointRank++;
                else
                    stopped = true;
            }

            string interp = cointRank > 0
                ? $"Johansen trace test finds {cointRank} cointegrating relationship(s) at 5% among [{string.Join(", ", cleanSyms)}] over {T} aligned days (λ₁ = {lambdas[0]:F4})."
                : $"No statistically significant Johansen cointegrating vector at 5% among [{string.Join(", ", cleanSyms)}] over {T} days (Trace(0) = {traceStats[0]:F2} ≤ {critVals[0]:F2}).";

            return new JohansenTestResult
            {
                Symbols = cleanSyms,
                TestDate = DateTime.UtcNow,
                CointegratingRanks = ranks,
                TraceStatistics = traceStats,
                EigenvalueStatistics = maxEigStats,
                CriticalValues5Pct = critVals,
                NumberOfCointegrationRelations = cointRank,
                Interpretation = interp,
            };
        }

        public async Task<ComprehensiveCointegrationAnalysis> ComprehensiveCointegrationAnalysisAsync(string symbol1, string symbol2, int lookbackDays = 252)
        {
            var s1 = symbol1.Trim().ToUpperInvariant();
            var s2 = symbol2.Trim().ToUpperInvariant();
            _logger.LogInformation("Performing live comprehensive cointegration analysis for {Symbol1} vs {Symbol2}", s1, s2);

            var (_, aligned) = await EconometricDataHelper.FetchAlignedClosesAsync(
                new[] { s1, s2 }, Math.Max(90, lookbackDays), _marketDataService, _httpClient);

            var p1 = aligned[s1];
            var p2 = aligned[s2];
            int n = p1.Length;
            var y = p1.Select(v => Math.Log(v)).ToArray();
            var x = p2.Select(v => Math.Log(v)).ToArray();

            var (alpha, beta) = EconometricDataHelper.SimpleOls(x, y);
            var spread = new double[n];
            for (int i = 0; i < n; i++)
                spread[i] = y[i] - (alpha + beta * x[i]);

            double adfStat = EconometricDataHelper.ComputeAdfTStat(spread, lags: 1);
            const double cv5 = -3.34;
            const double cv1 = -3.90;
            double pVal = EconometricDataHelper.ApproximateEngleGrangerPValue(adfStat);
            bool isCoint = adfStat < cv5;

            var engleGranger = new EngleGrangerTestResult
            {
                Symbol1 = s1,
                Symbol2 = s2,
                TestDate = DateTime.UtcNow,
                PValue = (decimal)Math.Round(pVal, 4),
                IsCointegrated = isCoint,
                CriticalValue5Pct = (decimal)cv5,
                CriticalValue1Pct = (decimal)cv1,
                BetaCoefficient = (decimal)Math.Round(beta, 4),
                Interpretation = isCoint
                    ? $"{s1}/{s2} cointegrated (ADF t = {adfStat:F2}, p ≈ {pVal:F4}, β = {beta:F3})"
                    : $"{s1}/{s2} not cointegrated at 5% (ADF t = {adfStat:F2}, p ≈ {pVal:F4})",
                Recommendation = isCoint ? "Mean-reverting spread confirmed." : "Weak stationarity — trade with caution.",
            };

            // Daily return correlation
            var r1 = EconometricDataHelper.LogReturns(p1);
            var r2 = EconometricDataHelper.LogReturns(p2);
            double corr = Correlation.Pearson(r1, r2);
            if (double.IsNaN(corr)) corr = 0.0;

            // Ornstein-Uhlenbeck AR(1) half-life: dS_t = c + phi * S_{t-1}
            var sLag = new double[n - 1];
            var dS = new double[n - 1];
            for (int i = 1; i < n; i++)
            {
                sLag[i - 1] = spread[i - 1];
                dS[i - 1] = spread[i] - spread[i - 1];
            }
            var (_, phi) = EconometricDataHelper.SimpleOls(sLag, dS);
            double halfLife = phi < -1e-6 ? Math.Min(999.9, -Math.Log(2.0) / phi) : 999.9;

            double spreadMean = spread.Mean();
            double spreadStd = Math.Max(1e-9, spread.StandardDeviation());
            double currentSpread = spread[^1];
            double zScore = (currentSpread - spreadMean) / spreadStd;

            string signal = zScore <= -2.0
                ? $"LONG SPREAD (Long {s1} / Short {beta:F2}× {s2}) — Z = {zScore:+0.00;-0.00}σ"
                : zScore >= 2.0
                    ? $"SHORT SPREAD (Short {s1} / Long {beta:F2}× {s2}) — Z = {zScore:+0.00;-0.00}σ"
                    : Math.Abs(zScore) >= 1.5
                        ? $"WATCH — Spread approaching ±2σ band (Z = {zScore:+0.00;-0.00}σ)"
                        : $"NEUTRAL — Spread inside equilibrium band (Z = {zScore:+0.00;-0.00}σ)";

            // Walk-forward Z-score pairs simulation (zero lookahead: signal at t applied to t -> t+1)
            int win = Math.Min(60, Math.Max(20, n / 4));
            int pos = 0; // +1 long spread, -1 short spread, 0 flat
            double eq = 1.0, peak = 1.0, maxDd = 0.0;
            var stratRets = new List<double>();
            double grossDenom = 1.0 + Math.Abs(beta);

            for (int i = win; i < n - 1; i++)
            {
                double m = 0;
                for (int j = i - win; j < i; j++) m += spread[j];
                m /= win;
                double v = 0;
                for (int j = i - win; j < i; j++) v += Math.Pow(spread[j] - m, 2);
                double sd = Math.Sqrt(v / Math.Max(1, win - 1));
                double z = sd > 1e-9 ? (spread[i] - m) / sd : 0.0;

                if (pos == 0)
                {
                    if (z < -2.0) pos = 1;
                    else if (z > 2.0) pos = -1;
                }
                else if ((pos == 1 && z >= -0.25) || (pos == -1 && z <= 0.25))
                {
                    pos = 0;
                }

                double ret1 = (p1[i + 1] / p1[i]) - 1.0;
                double ret2 = (p2[i + 1] / p2[i]) - 1.0;
                double pairRet = pos * (ret1 - beta * ret2) / grossDenom;
                stratRets.Add(pairRet);
                eq *= (1.0 + pairRet);
                if (eq > peak) peak = eq;
                double dd = (peak - eq) / peak;
                if (dd > maxDd) maxDd = dd;
            }

            double annVol = stratRets.Count > 5 ? stratRets.StandardDeviation() * Math.Sqrt(252.0) : 0.0;
            double annRet = stratRets.Count > 5 ? stratRets.Mean() * 252.0 : 0.0;
            double sharpe = annVol > 1e-8 ? annRet / annVol : 0.0;

            return new ComprehensiveCointegrationAnalysis
            {
                Symbol1 = s1,
                Symbol2 = s2,
                AnalysisDate = DateTime.UtcNow,
                EngleGrangerResult = engleGranger,
                CorrelationCoefficient = (decimal)Math.Round(corr, 4),
                HalfLife = (decimal)Math.Round(halfLife, 1),
                SpreadMean = (decimal)Math.Round(spreadMean, 4),
                SpreadStdDev = (decimal)Math.Round(spreadStd, 4),
                CurrentSpread = (decimal)Math.Round(currentSpread, 4),
                SpreadZScore = (decimal)Math.Round(zScore, 2),
                IsStationarySpread = isCoint,
                TradingSignal = signal,
                RiskMetrics = new RiskMetricsForPair
                {
                    MaxDrawdown = (decimal)Math.Round(maxDd, 4),
                    Volatility = (decimal)Math.Round(annVol, 4),
                    SharpeRatio = (decimal)Math.Round(sharpe, 2),
                },
            };
        }
    }

    public class CausalityService
    {
        private readonly ILogger<CausalityService> _logger;
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly MarketDataService? _marketDataService;

        public CausalityService(
            ILogger<CausalityService> logger,
            HttpClient httpClient,
            IConfiguration configuration,
            MarketDataService? marketDataService = null)
        {
            _logger = logger;
            _httpClient = httpClient;
            _configuration = configuration;
            _marketDataService = marketDataService;
        }

        public async Task<GrangerCausalityTestResult> GrangerCausalityTestAsync(string symbol1, string symbol2, int lookbackDays = 252, int maxLags = 5)
        {
            var s1 = symbol1.Trim().ToUpperInvariant();
            var s2 = symbol2.Trim().ToUpperInvariant();
            int clampedMaxLag = Math.Clamp(maxLags <= 0 ? 5 : maxLags, 1, 10);
            _logger.LogInformation("Performing live Granger causality test for {Symbol1} -> {Symbol2} (maxLags={MaxLags})", s1, s2, clampedMaxLag);

            var (_, aligned) = await EconometricDataHelper.FetchAlignedClosesAsync(
                new[] { s1, s2 }, Math.Max(80, lookbackDays), _marketDataService, _httpClient);

            var x = EconometricDataHelper.LogReturns(aligned[s1]);
            var y = EconometricDataHelper.LogReturns(aligned[s2]);

            // Choose optimal lag by lowest BIC across 1..maxLags on unrestricted equation
            int bestLag = 1;
            double bestBic = double.PositiveInfinity;
            (double FStat, double PVal, double Cv5, double Cv1) bestFwd = (0, 1, 3.84, 6.63);

            for (int p = 1; p <= clampedMaxLag; p++)
            {
                if (x.Length <= 2 * p + 10) break;
                var (fStat, pVal, cv5, cv1, bic) = RunGrangerFTest(x, y, p);
                if (bic < bestBic)
                {
                    bestBic = bic;
                    bestLag = p;
                    bestFwd = (fStat, pVal, cv5, cv1);
                }
            }

            // Reverse causality: s2 -> s1 at the same optimal lag
            var rev = RunGrangerFTest(y, x, bestLag);

            bool causes = bestFwd.PVal < 0.05;
            bool revCauses = rev.PVal < 0.05;

            string interp = causes && revCauses
                ? $"Bidirectional Granger causality detected between {s1} and {s2} at lag {bestLag} (p = {bestFwd.PVal:F4} forward, p = {rev.PVal:F4} reverse)."
                : causes
                    ? $"{s1} Granger-causes {s2} at lag {bestLag} (F = {bestFwd.FStat:F2}, p = {bestFwd.PVal:F4} < 0.05)."
                    : revCauses
                        ? $"{s1} does NOT Granger-cause {s2} (p = {bestFwd.PVal:F4}), but {s2} Granger-causes {s1} (p = {rev.PVal:F4})."
                        : $"No statistically significant Granger causality between {s1} and {s2} at lag {bestLag} (F = {bestFwd.FStat:F2}, p = {bestFwd.PVal:F4}).";

            string rec = causes
                ? $"Lagged returns of {s1} (up to {bestLag}d) carry statistically significant incremental predictive information for {s2}."
                : $"Past returns of {s1} do not significantly improve forecasts of {s2} beyond {s2}'s own history.";

            return new GrangerCausalityTestResult
            {
                CauseSymbol = s1,
                EffectSymbol = s2,
                TestDate = DateTime.UtcNow,
                OptimalLags = bestLag,
                GrangerFStatistic = (decimal)Math.Round(bestFwd.FStat, 4),
                PValue = (decimal)Math.Round(bestFwd.PVal, 4),
                CriticalValue5Pct = (decimal)Math.Round(bestFwd.Cv5, 4),
                CriticalValue1Pct = (decimal)Math.Round(bestFwd.Cv1, 4),
                GrangerCauses = causes,
                ReverseGrangerPValue = (decimal)Math.Round(rev.PVal, 4),
                ReverseGrangerCauses = revCauses,
                Interpretation = interp,
                LeadTime = bestLag,
                Recommendation = rec,
            };
        }

        public async Task<LeadLagAnalysisResult> LeadLagAnalysisAsync(string symbol1, string symbol2, int lookbackDays = 252)
        {
            var s1 = symbol1.Trim().ToUpperInvariant();
            var s2 = symbol2.Trim().ToUpperInvariant();
            _logger.LogInformation("Performing live lead-lag cross-correlation analysis for {Symbol1} vs {Symbol2}", s1, s2);

            var (_, aligned) = await EconometricDataHelper.FetchAlignedClosesAsync(
                new[] { s1, s2 }, Math.Max(80, lookbackDays), _marketDataService, _httpClient);

            var r1 = EconometricDataHelper.LogReturns(aligned[s1]);
            var r2 = EconometricDataHelper.LogReturns(aligned[s2]);
            int n = Math.Min(r1.Length, r2.Length);
            if (n < 20)
                throw new InvalidOperationException($"Insufficient aligned return series ({n} observations) for lead-lag analysis.");

            var laggedCorrs = new Dictionary<int, decimal>();
            int bestLag = 0;
            double bestCorr = 0.0;
            double bestAbs = -1.0;

            // Convention: negative lag (-k) => r1[t-k] vs r2[t] (s1 leads s2 by k days)
            //             positive lag (+k) => r1[t] vs r2[t-k] (s2 leads s1 by k days)
            for (int lag = -5; lag <= 5; lag++)
            {
                var a = new List<double>(n);
                var b = new List<double>(n);
                for (int t = 0; t < n; t++)
                {
                    int idx1 = lag < 0 ? t + lag : t;
                    int idx2 = lag > 0 ? t - lag : t;
                    if (idx1 >= 0 && idx1 < n && idx2 >= 0 && idx2 < n)
                    {
                        a.Add(r1[idx1]);
                        b.Add(r2[idx2]);
                    }
                }
                double c = a.Count >= 10 ? Correlation.Pearson(a, b) : 0.0;
                if (double.IsNaN(c)) c = 0.0;
                laggedCorrs[lag] = (decimal)Math.Round(c, 4);

                if (Math.Abs(c) > bestAbs)
                {
                    bestAbs = Math.Abs(c);
                    bestLag = lag;
                    bestCorr = c;
                }
            }

            string leadingSym = bestLag < 0 ? s1 : bestLag > 0 ? s2 : "Simultaneous";
            int leadDays = Math.Abs(bestLag);
            string predictive = bestAbs >= 0.30 ? "Strong" : bestAbs >= 0.15 ? "Moderate" : "Weak / Noise";
            string interp = bestLag == 0
                ? $"{s1} and {s2} move contemporaneously (lag-0 correlation = {bestCorr:+0.000;-0.000} over {n} trading days)."
                : $"{leadingSym} leads {(leadingSym == s1 ? s2 : s1)} by {leadDays} trading day(s) with peak cross-correlation {bestCorr:+0.000;-0.000} (n = {n}).";
            string strategy = bestLag == 0 || bestAbs < 0.12
                ? "Peak correlation is contemporaneous or statistically weak; avoid standalone lagged lead-lag timing."
                : $"Test {leadDays}-day lagged {leadingSym} return signals as a feature filter for {(leadingSym == s1 ? s2 : s1)} out-of-sample.";

            return new LeadLagAnalysisResult
            {
                Symbol1 = s1,
                Symbol2 = s2,
                AnalysisDate = DateTime.UtcNow,
                MaxCorrelationLag = bestLag,
                MaxCorrelation = (decimal)Math.Round(bestCorr, 4),
                LaggedCorrelations = laggedCorrs,
                LeadingSymbol = leadingSym,
                LeadTimeInDays = leadDays,
                Interpretation = interp,
                PredictiveValue = predictive,
                RecommendedTradingStrategy = strategy,
            };
        }

        private static (double FStat, double PVal, double Cv5, double Cv1, double Bic) RunGrangerFTest(double[] cause, double[] effect, int p)
        {
            int n = Math.Min(cause.Length, effect.Length);
            int rows = n - p;
            int kR = 1 + p;
            int kU = 1 + 2 * p;
            int df2 = rows - kU;
            if (df2 <= 2) return (0, 1, 3.84, 6.63, double.PositiveInfinity);

            var y = DenseVector.Create(rows, i => effect[i + p]);
            var xR = DenseMatrix.Create(rows, kR, (i, j) => j == 0 ? 1.0 : effect[i + p - j]);
            var xU = DenseMatrix.Create(rows, kU, (i, j) =>
                j == 0 ? 1.0 : (j <= p ? effect[i + p - j] : cause[i + p - (j - p)]));

            double rssR = ComputeOlsRss(xR, y);
            double rssU = ComputeOlsRss(xU, y);
            if (rssU <= 1e-18) rssU = 1e-18;

            double fStat = Math.Max(0.0, ((rssR - rssU) / p) / (rssU / df2));
            var fDist = new FisherSnedecor(p, df2);
            double pVal = Math.Clamp(1.0 - fDist.CumulativeDistribution(fStat), 0.0, 1.0);
            double cv5 = fDist.InverseCumulativeDistribution(0.95);
            double cv1 = fDist.InverseCumulativeDistribution(0.99);
            double bic = rows * Math.Log(rssU / rows) + kU * Math.Log(rows);

            return (fStat, pVal, cv5, cv1, bic);
        }

        private static double ComputeOlsRss(Matrix<double> X, Vector<double> y)
        {
            var xtx = X.TransposeThisAndMultiply(X);
            for (int i = 0; i < xtx.RowCount; i++) xtx[i, i] += 1e-10;
            var beta = xtx.Solve(X.TransposeThisAndMultiply(y));
            var resid = y - (X * beta);
            return resid.DotProduct(resid);
        }
    }

    internal static class EconometricDataHelper
    {
        private static readonly HttpClient YahooFallbackClient = CreateYahooClient();

        private static HttpClient CreateYahooClient()
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
            return client;
        }

        public static async Task<(List<DateTime> Dates, Dictionary<string, double[]> Closes)> FetchAlignedClosesAsync(
            IEnumerable<string> symbols,
            int lookbackDays,
            MarketDataService? marketDataService,
            HttpClient? _)
        {
            var symList = symbols.Select(s => s.Trim().ToUpperInvariant()).Distinct().ToList();
            var maps = new Dictionary<string, Dictionary<DateTime, double>>(StringComparer.OrdinalIgnoreCase);

            var tasks = symList.Select(async sym =>
            {
                var series = await FetchDailyCloseMapAsync(sym, lookbackDays, marketDataService);
                return (sym, series);
            });

            foreach (var (sym, series) in await Task.WhenAll(tasks))
            {
                if (series.Count < 25)
                    throw new InvalidOperationException($"Insufficient live daily price history returned for {sym} ({series.Count} bars).");
                maps[sym] = series;
            }

            HashSet<DateTime>? common = null;
            foreach (var m in maps.Values)
            {
                if (common == null) common = new HashSet<DateTime>(m.Keys);
                else common.IntersectWith(m.Keys);
            }

            var dates = (common ?? new HashSet<DateTime>()).OrderBy(d => d).TakeLast(Math.Max(60, lookbackDays)).ToList();
            if (dates.Count < 25)
                throw new InvalidOperationException($"Only {dates.Count} overlapping trading dates found across [{string.Join(", ", symList)}].");

            var aligned = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var sym in symList)
            {
                aligned[sym] = dates.Select(d => maps[sym][d]).ToArray();
            }

            return (dates, aligned);
        }

        private static async Task<Dictionary<DateTime, double>> FetchDailyCloseMapAsync(string symbol, int lookbackDays, MarketDataService? marketDataService)
        {
            var map = new Dictionary<DateTime, double>();
            if (marketDataService != null)
            {
                try
                {
                    var bars = await marketDataService.GetHistoricalDataAsync(symbol, Math.Clamp(lookbackDays + 20, 120, 1260));
                    if (bars != null)
                    {
                        foreach (var b in bars)
                        {
                            double px = (double)(b.Close > 0 ? b.Close : b.Price);
                            if (px > 0) map[b.Timestamp.Date] = px;
                        }
                    }
                }
                catch { }
            }

            if (map.Count >= Math.Min(60, lookbackDays)) return map;

            // Direct Yahoo Finance v8 fallback
            var yahooSym = symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) && symbol.Length > 4
                ? $"{symbol[..^4]}-USD"
                : symbol.Replace('.', '-');
            var range = lookbackDays > 500 ? "5y" : lookbackDays > 220 ? "2y" : "1y";
            var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSym)}?range={range}&interval=1d";
            using var resp = await YahooFallbackClient.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return map;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];
            var timestamps = result.GetProperty("timestamp");
            var closes = result.GetProperty("indicators").GetProperty("quote")[0].GetProperty("close");
            int len = timestamps.GetArrayLength();
            for (int i = 0; i < len; i++)
            {
                if (closes[i].ValueKind != JsonValueKind.Number) continue;
                double c = closes[i].GetDouble();
                if (c <= 0) continue;
                var dt = DateTimeOffset.FromUnixTimeSeconds(timestamps[i].GetInt64()).UtcDateTime.Date;
                map[dt] = c;
            }
            return map;
        }

        public static double[] LogReturns(double[] prices)
        {
            var r = new double[Math.Max(0, prices.Length - 1)];
            for (int i = 1; i < prices.Length; i++)
                r[i - 1] = Math.Log(prices[i] / prices[i - 1]);
            return r;
        }

        public static (double Alpha, double Beta) SimpleOls(double[] x, double[] y)
        {
            double mx = x.Mean();
            double my = y.Mean();
            double cov = 0.0, varX = 0.0;
            for (int i = 0; i < x.Length; i++)
            {
                double dx = x[i] - mx;
                cov += dx * (y[i] - my);
                varX += dx * dx;
            }
            double beta = varX > 1e-14 ? cov / varX : 0.0;
            double alpha = my - beta * mx;
            return (alpha, beta);
        }

        public static double ComputeAdfTStat(double[] series, int lags = 1)
        {
            int n = series.Length;
            int start = Math.Max(1, lags + 1);
            int rows = n - start;
            int cols = 1 + lags; // e_{t-1} plus lagged dE terms (no drift needed on zero-mean OLS residuals)
            if (rows <= cols + 2) return 0.0;

            var y = DenseVector.Create(rows, i => series[start + i] - series[start + i - 1]);
            var X = DenseMatrix.Create(rows, cols, (i, j) =>
            {
                int t = start + i;
                if (j == 0) return series[t - 1];
                return series[t - j] - series[t - j - 1];
            });

            var xtx = X.TransposeThisAndMultiply(X);
            for (int i = 0; i < cols; i++) xtx[i, i] += 1e-12;
            var xtxInv = xtx.Inverse();
            var beta = xtxInv * X.TransposeThisAndMultiply(y);
            var u = y - (X * beta);
            double sigma2 = u.DotProduct(u) / Math.Max(1, rows - cols);
            double seGamma = Math.Sqrt(Math.Max(1e-18, sigma2 * xtxInv[0, 0]));
            return beta[0] / seGamma;
        }

        public static double ApproximateEngleGrangerPValue(double tStat)
        {
            // Piecewise-linear MacKinnon (2010) response-surface interpolation for N=2 cointegration residuals
            (double T, double P)[] table =
            {
                (-4.65, 0.001),
                (-3.90, 0.010),
                (-3.34, 0.050),
                (-3.04, 0.100),
                (-2.50, 0.250),
                (-1.95, 0.500),
                (-1.25, 0.750),
                (-0.40, 0.900),
                (0.50,  0.985),
            };
            if (tStat <= table[0].T) return table[0].P;
            if (tStat >= table[^1].T) return table[^1].P;
            for (int i = 0; i < table.Length - 1; i++)
            {
                if (tStat >= table[i].T && tStat <= table[i + 1].T)
                {
                    double frac = (tStat - table[i].T) / (table[i + 1].T - table[i].T);
                    return table[i].P + frac * (table[i + 1].P - table[i].P);
                }
            }
            return 0.50;
        }

        public static Matrix<double> DemeanColumns(Matrix<double> mat)
        {
            var res = mat.Clone();
            for (int j = 0; j < mat.ColumnCount; j++)
            {
                double mean = mat.Column(j).Mean();
                for (int i = 0; i < mat.RowCount; i++)
                    res[i, j] -= mean;
            }
            return res;
        }
    }

    // Model classes (unchanged API surface)
    public class EngleGrangerTestResult
    {
        public string Symbol1 { get; set; } = string.Empty;
        public string Symbol2 { get; set; } = string.Empty;
        public DateTime TestDate { get; set; }
        public decimal PValue { get; set; }
        public bool IsCointegrated { get; set; }
        public decimal CriticalValue5Pct { get; set; }
        public decimal CriticalValue1Pct { get; set; }
        public decimal BetaCoefficient { get; set; }
        public string Interpretation { get; set; } = string.Empty;
        public string Recommendation { get; set; } = string.Empty;
    }

    public class JohansenTestResult
    {
        public string[] Symbols { get; set; } = Array.Empty<string>();
        public DateTime TestDate { get; set; }
        public int[] CointegratingRanks { get; set; } = Array.Empty<int>();
        public decimal[] TraceStatistics { get; set; } = Array.Empty<decimal>();
        public decimal[] EigenvalueStatistics { get; set; } = Array.Empty<decimal>();
        public decimal[] CriticalValues5Pct { get; set; } = Array.Empty<decimal>();
        public int NumberOfCointegrationRelations { get; set; }
        public string Interpretation { get; set; } = string.Empty;
    }

    public class GrangerCausalityTestResult
    {
        public string CauseSymbol { get; set; } = string.Empty;
        public string EffectSymbol { get; set; } = string.Empty;
        public DateTime TestDate { get; set; }
        public int OptimalLags { get; set; }
        public decimal GrangerFStatistic { get; set; }
        public decimal PValue { get; set; }
        public decimal CriticalValue5Pct { get; set; }
        public decimal CriticalValue1Pct { get; set; }
        public bool GrangerCauses { get; set; }
        public decimal ReverseGrangerPValue { get; set; }
        public bool ReverseGrangerCauses { get; set; }
        public string Interpretation { get; set; } = string.Empty;
        public int LeadTime { get; set; }
        public string Recommendation { get; set; } = string.Empty;
    }

    public class LeadLagAnalysisResult
    {
        public string Symbol1 { get; set; } = string.Empty;
        public string Symbol2 { get; set; } = string.Empty;
        public DateTime AnalysisDate { get; set; }
        public int MaxCorrelationLag { get; set; }
        public decimal MaxCorrelation { get; set; }
        public Dictionary<int, decimal> LaggedCorrelations { get; set; } = new();
        public string LeadingSymbol { get; set; } = string.Empty;
        public int LeadTimeInDays { get; set; }
        public string Interpretation { get; set; } = string.Empty;
        public string PredictiveValue { get; set; } = string.Empty;
        public string RecommendedTradingStrategy { get; set; } = string.Empty;
    }

    public class ComprehensiveCointegrationAnalysis
    {
        public string Symbol1 { get; set; } = string.Empty;
        public string Symbol2 { get; set; } = string.Empty;
        public DateTime AnalysisDate { get; set; }
        public EngleGrangerTestResult EngleGrangerResult { get; set; } = new();
        public decimal CorrelationCoefficient { get; set; }
        public decimal HalfLife { get; set; }
        public decimal SpreadMean { get; set; }
        public decimal SpreadStdDev { get; set; }
        public decimal CurrentSpread { get; set; }
        public decimal SpreadZScore { get; set; }
        public bool IsStationarySpread { get; set; }
        public string TradingSignal { get; set; } = string.Empty;
        public RiskMetricsForPair RiskMetrics { get; set; } = new();
    }

    public class RiskMetricsForPair
    {
        public decimal MaxDrawdown { get; set; }
        public decimal Volatility { get; set; }
        public decimal SharpeRatio { get; set; }
    }
}
