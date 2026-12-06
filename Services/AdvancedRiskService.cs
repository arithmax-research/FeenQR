using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MathNet.Numerics.Distributions;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Statistics;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;
using CoreModels = QuantResearchAgent.Core;

namespace QuantResearchAgent.Services
{
    public class AdvancedRiskService
    {
        private readonly MarketDataService _marketDataService;
        private readonly StatisticalTestingService _statisticalService;

        public AdvancedRiskService(
            MarketDataService marketDataService,
            StatisticalTestingService statisticalService)
        {
            _marketDataService = marketDataService;
            _statisticalService = statisticalService;
        }

        // Value-at-Risk (VaR) Calculations
        public async Task<ValueAtRisk> CalculateVaRAsync(
            Dictionary<string, double> portfolioWeights,
            double confidenceLevel,
            string method,
            DateTime startDate,
            DateTime endDate,
            int? monteCarloSimulations = null)
        {
            var var = new ValueAtRisk
            {
                AnalysisDate = DateTime.Now,
                Method = method,
                ConfidenceLevel = confidenceLevel
            };

            // Get historical returns for all assets
            var assetReturns = new Dictionary<string, List<double>>();
            foreach (var asset in portfolioWeights.Keys)
            {
                var data = await _marketDataService.GetHistoricalDataAsync(asset, 1000);
                var filteredData = data?.Where(d => d.Timestamp >= startDate && d.Timestamp <= endDate)
                    .OrderBy(d => d.Timestamp).ToList() ?? new List<MarketData>();
                var prices = filteredData.Select(d => d.Price).ToList();
                assetReturns[asset] = CalculateReturns(prices);
            }

            // Calculate portfolio returns
            var portfolioReturns = CalculatePortfolioReturns(portfolioWeights, assetReturns);

            switch (method.ToLower())
            {
                case "historical":
                    var.VaR = CalculateHistoricalVaR(portfolioReturns, confidenceLevel);
                    break;
                case "parametric":
                    var.VaR = CalculateParametricVaR(portfolioReturns, confidenceLevel);
                    break;
                case "montecarlo":
                    var.VaR = await CalculateMonteCarloVaRAsync(portfolioWeights, assetReturns, confidenceLevel, monteCarloSimulations ?? 10000);
                    break;
                default:
                    throw new ArgumentException($"Unknown VaR method: {method}");
            }

            // Calculate Expected Shortfall (CVaR)
            var.ExpectedShortfall = CalculateExpectedShortfall(portfolioReturns, var.VaR);

            // Calculate Component VaR
            var.ComponentVaR = CalculateComponentVaR(portfolioWeights, assetReturns, confidenceLevel);

            // Calculate diversification ratio
            var.DiversificationRatio = CalculateDiversificationRatio(portfolioWeights, assetReturns);

            return var;
        }

        // Expected Shortfall (Conditional VaR)
        public double CalculateExpectedShortfall(List<double> returns, double var)
        {
            var losses = returns.Where(r => r <= -var).ToList();
            return losses.Any() ? -losses.Average() : 0;
        }

        // Stress Testing Framework
        public async Task<List<CoreModels.StressTestResult>> RunStressTestsAsync(
            Dictionary<string, double> portfolioWeights,
            List<Dictionary<string, double>> stressScenarios,
            List<string> scenarioNames,
            double threshold,
            DateTime startDate,
            DateTime endDate)
        {
            var results = new List<CoreModels.StressTestResult>();

            // Get current market data for baseline
            var assetReturns = new Dictionary<string, List<double>>();
            foreach (var asset in portfolioWeights.Keys)
            {
                var data = await _marketDataService.GetHistoricalDataAsync(asset, 1000);
                var filteredData = data?.Where(d => d.Timestamp >= startDate && d.Timestamp <= endDate)
                    .OrderBy(d => d.Timestamp).ToList() ?? new List<MarketData>();
                var prices = filteredData.Select(d => d.Price).ToList();
                assetReturns[asset] = CalculateReturns(prices);
            }

            for (int i = 0; i < stressScenarios.Count; i++)
            {
                var scenario = stressScenarios[i];
                var scenarioName = scenarioNames[i];

                var result = new CoreModels.StressTestResult
                {
                    AnalysisDate = DateTime.Now,
                    ScenarioName = scenarioName,
                    ShockReturns = scenario,
                    Threshold = threshold
                };

                // Calculate portfolio return under stress scenario
                var portfolioReturn = 0.0;
                var assetContributions = new Dictionary<string, double>();

                foreach (var asset in portfolioWeights.Keys)
                {
                    var shockReturn = scenario.GetValueOrDefault(asset, 0);
                    var contribution = portfolioWeights[asset] * shockReturn;
                    portfolioReturn += contribution;
                    assetContributions[asset] = contribution;
                }

                result.PortfolioReturn = portfolioReturn;
                result.PortfolioLoss = -portfolioReturn; // Loss is negative return
                result.AssetContributions = assetContributions;
                result.BreachThreshold = result.PortfolioLoss > threshold;

                results.Add(result);
            }

            return results;
        }

        // Risk Factor Attribution
        public async Task<RiskFactorAttribution> PerformRiskFactorAttributionAsync(
            Dictionary<string, double> portfolioWeights,
            List<string> factors,
            DateTime startDate,
            DateTime endDate)
        {
            var attribution = new RiskFactorAttribution { AnalysisDate = DateTime.UtcNow };
            var activeFactors = factors != null && factors.Count > 0
                ? factors
                : new List<string> { "Market", "Size", "Value", "Momentum" };

            // 1. Fetch date-keyed daily returns for all portfolio assets
            var assetDateReturns = new Dictionary<string, Dictionary<DateTime, double>>();
            foreach (var asset in portfolioWeights.Keys)
            {
                assetDateReturns[asset] = await FetchDateReturnsAsync(asset, startDate, endDate);
            }

            // Build date-aligned portfolio daily returns
            var commonDates = assetDateReturns.Values
                .Where(d => d.Count > 0)
                .Select(d => d.Keys.AsEnumerable())
                .DefaultIfEmpty(Enumerable.Empty<DateTime>())
                .Aggregate((a, b) => a.Intersect(b))
                .OrderBy(d => d)
                .ToList();

            if (commonDates.Count < activeFactors.Count + 5)
            {
                throw new InvalidOperationException($"Insufficient aligned trading history ({commonDates.Count} days) for risk factor attribution.");
            }

            var portByDate = new Dictionary<DateTime, double>(commonDates.Count);
            foreach (var dt in commonDates)
            {
                double r = 0;
                foreach (var (asset, w) in portfolioWeights)
                {
                    if (assetDateReturns.TryGetValue(asset, out var map) && map.TryGetValue(dt, out var ar))
                        r += w * ar;
                }
                portByDate[dt] = r;
            }

            // 2. Fetch real ETF factor-mimicking daily returns
            var factorByDate = await FetchRealFactorReturnsAsync(activeFactors, startDate, endDate);

            // Align portfolio dates with all factor dates
            var alignedDates = commonDates
                .Where(dt => activeFactors.All(f => factorByDate.TryGetValue(f, out var fm) && fm.ContainsKey(dt)))
                .ToList();

            if (alignedDates.Count <= activeFactors.Count + 2)
            {
                throw new InvalidOperationException($"Insufficient aligned factor dates ({alignedDates.Count}) for regression.");
            }

            int n = alignedDates.Count;
            int k = activeFactors.Count;
            var y = Vector<double>.Build.Dense(n);
            var X = Matrix<double>.Build.Dense(n, k + 1);

            for (int i = 0; i < n; i++)
            {
                var dt = alignedDates[i];
                y[i] = portByDate[dt];
                X[i, 0] = 1.0;
                for (int j = 0; j < k; j++)
                {
                    X[i, j + 1] = factorByDate[activeFactors[j]][dt];
                }
            }

            // 3. Real OLS regression: R_p = alpha + sum(beta_j * F_j) + eps
            var qr = X.QR();
            var beta = qr.R.Solve(qr.Q.Transpose() * y);
            var yPred = X * beta;
            var resid = y - yPred;
            double ssRes = resid.PointwisePower(2).Sum();
            double ssTot = (y - y.Average()).PointwisePower(2).Sum();
            double r2 = ssTot > 1e-12 ? Math.Clamp(1.0 - (ssRes / ssTot), 0.0, 1.0) : 0.0;

            var factorExposures = new Dictionary<string, double>();
            var factorContributions = new Dictionary<string, double>();
            double totalAttribution = 0.0;

            for (int j = 0; j < k; j++)
            {
                var name = activeFactors[j];
                double exposure = Math.Round(beta[j + 1], 4);
                double annFactorRet = alignedDates.Average(dt => factorByDate[name][dt]) * 252.0;
                double contrib = Math.Round(exposure * annFactorRet, 4);
                factorExposures[name] = exposure;
                factorContributions[name] = contrib;
                totalAttribution += contrib;
            }

            attribution.FactorExposures = factorExposures;
            attribution.FactorContributions = factorContributions;
            attribution.TotalAttribution = Math.Round(totalAttribution, 4);
            attribution.ResidualRisk = Math.Round(resid.StandardDeviation() * Math.Sqrt(252.0), 4);
            attribution.R2 = Math.Round(r2, 4);

            return attribution;
        }

        // Comprehensive Risk Report
        public async Task<RiskReport> GenerateRiskReportAsync(
            Dictionary<string, double> portfolioWeights,
            List<Dictionary<string, double>> stressScenarios,
            List<string> scenarioNames,
            List<string> factors,
            DateTime startDate,
            DateTime endDate)
        {
            var report = new RiskReport { ReportDate = DateTime.Now };

            // Calculate VaR (using historical method at 95% confidence)
            report.VaR = await CalculateVaRAsync(portfolioWeights, 0.95, "historical", startDate, endDate);

            // Run stress tests
            report.StressTests = await RunStressTestsAsync(portfolioWeights, stressScenarios, scenarioNames, 0.05, startDate, endDate);

            // Perform factor attribution
            report.FactorAttribution = await PerformRiskFactorAttributionAsync(portfolioWeights, factors, startDate, endDate);

            // Calculate additional risk metrics
            var assetReturns = new Dictionary<string, List<double>>();
            foreach (var asset in portfolioWeights.Keys)
            {
                var data = await _marketDataService.GetHistoricalDataAsync(asset, 1000);
                var filteredData = data?.Where(d => d.Timestamp >= startDate && d.Timestamp <= endDate)
                    .OrderBy(d => d.Timestamp).ToList() ?? new List<MarketData>();
                var prices = filteredData.Select(d => d.Price).ToList();
                assetReturns[asset] = CalculateReturns(prices);
            }

            var portfolioReturns = CalculatePortfolioReturns(portfolioWeights, assetReturns);

            var dailyStd = portfolioReturns.StandardDeviation();
            report.RiskMetrics["Volatility"] = dailyStd * Math.Sqrt(252.0);
            report.RiskMetrics["SharpeRatio"] = dailyStd > 1e-10 ? ((portfolioReturns.Average() - (0.0425 / 252.0)) / dailyStd) * Math.Sqrt(252.0) : 0;
            report.RiskMetrics["MaxDrawdown"] = CalculateMaxDrawdown(portfolioReturns);
            report.RiskMetrics["Skewness"] = portfolioReturns.Skewness();
            report.RiskMetrics["Kurtosis"] = portfolioReturns.Kurtosis();
            report.RiskMetrics["VaR_99"] = await CalculateVaRAsync(portfolioWeights, 0.99, "historical", startDate, endDate).ContinueWith(t => t.Result.VaR);

            // Determine risk rating
            var volatility = report.RiskMetrics["Volatility"];
            var var95 = report.VaR.VaR;
            var maxDrawdown = report.RiskMetrics["MaxDrawdown"];

            if (volatility < 0.15 && var95 < 0.03 && maxDrawdown < 0.10)
                report.RiskRating = "Low";
            else if (volatility < 0.25 && var95 < 0.05 && maxDrawdown < 0.20)
                report.RiskRating = "Medium";
            else if (volatility < 0.35 && var95 < 0.08 && maxDrawdown < 0.30)
                report.RiskRating = "High";
            else
                report.RiskRating = "Extreme";

            return report;
        }

        // Helper methods
        private List<double> CalculatePortfolioReturns(
            Dictionary<string, double> weights,
            Dictionary<string, List<double>> assetReturns)
        {
            var portfolioReturns = new List<double>();
            var minLength = assetReturns.Values.Min(r => r.Count);

            for (int i = 0; i < minLength; i++)
            {
                var portfolioReturn = 0.0;
                foreach (var asset in weights.Keys)
                {
                    portfolioReturn += weights[asset] * assetReturns[asset][i];
                }
                portfolioReturns.Add(portfolioReturn);
            }

            return portfolioReturns;
        }

        private double CalculateHistoricalVaR(List<double> returns, double confidenceLevel)
        {
            returns.Sort();
            var index = (int)Math.Ceiling((1 - confidenceLevel) * returns.Count);
            return -returns[index - 1]; // VaR is positive for loss
        }

        private double CalculateParametricVaR(List<double> returns, double confidenceLevel)
        {
            var mean = returns.Average();
            var std = returns.StandardDeviation();
            var zScore = Normal.InvCDF(0, 1, confidenceLevel);
            // Positive loss magnitude at left tail: -(mean - z * std)
            return Math.Max(0, (zScore * std) - mean);
        }

        private Task<double> CalculateMonteCarloVaRAsync(
            Dictionary<string, double> weights,
            Dictionary<string, List<double>> assetReturns,
            double confidenceLevel,
            int simulations)
        {
            var assets = weights.Keys.Where(a => assetReturns.ContainsKey(a) && assetReturns[a].Count >= 2).ToList();
            if (assets.Count == 0) return Task.FromResult(0.0);

            int m = assets.Count;
            int n = assets.Min(a => assetReturns[a].Count);
            if (n < 2) return Task.FromResult(0.0);

            // Compute historical mean vector and empirical covariance matrix (preserving true cross-asset correlations)
            var means = Vector<double>.Build.Dense(m);
            var centered = Matrix<double>.Build.Dense(n, m);
            for (int j = 0; j < m; j++)
            {
                var series = assetReturns[assets[j]].TakeLast(n).ToList();
                double mu = series.Average();
                means[j] = mu;
                for (int i = 0; i < n; i++) centered[i, j] = series[i] - mu;
            }

            var cov = (centered.TransposeThisAndMultiply(centered)) / Math.Max(1, n - 1);
            // Tiny ridge jitter ensures positive-definiteness for Cholesky factorization
            var covReg = cov + (Matrix<double>.Build.DenseIdentity(m) * 1e-10);
            var cholL = covReg.Cholesky().Factor;

            var wVec = Vector<double>.Build.Dense(m, j => weights[assets[j]]);
            var normal = new Normal(0.0, 1.0);
            var z = Vector<double>.Build.Dense(m);
            var simulatedReturns = new List<double>(simulations);

            for (int s = 0; s < simulations; s++)
            {
                for (int j = 0; j < m; j++) z[j] = normal.Sample();
                var corrRet = means + (cholL * z);
                simulatedReturns.Add(wVec.DotProduct(corrRet));
            }

            simulatedReturns.Sort();
            var index = Math.Clamp((int)Math.Ceiling((1.0 - confidenceLevel) * simulations) - 1, 0, simulatedReturns.Count - 1);
            return Task.FromResult(Math.Max(0, -simulatedReturns[index]));
        }

        private Dictionary<string, double> CalculateComponentVaR(
            Dictionary<string, double> weights,
            Dictionary<string, List<double>> assetReturns,
            double confidenceLevel)
        {
            var componentVaR = new Dictionary<string, double>();
            var portfolioReturns = CalculatePortfolioReturns(weights, assetReturns);
            var portfolioVaR = CalculateHistoricalVaR(portfolioReturns, confidenceLevel);

            foreach (var asset in weights.Keys)
            {
                // Simplified component VaR calculation
                var assetWeight = weights[asset];
                var assetVolatility = assetReturns[asset].StandardDeviation();
                var beta = CalculateBeta(assetReturns[asset], portfolioReturns);
                componentVaR[asset] = assetWeight * beta * portfolioVaR;
            }

            return componentVaR;
        }

        private double CalculateDiversificationRatio(
            Dictionary<string, double> weights,
            Dictionary<string, List<double>> assetReturns)
        {
            var portfolioVolatility = CalculatePortfolioReturns(weights, assetReturns).StandardDeviation();
            var weightedVolatilitySum = 0.0;

            foreach (var asset in weights.Keys)
            {
                weightedVolatilitySum += weights[asset] * assetReturns[asset].StandardDeviation();
            }

            return weightedVolatilitySum / portfolioVolatility;
        }

        private double CalculateBeta(List<double> assetReturns, List<double> marketReturns)
        {
            var covariance = assetReturns.Zip(marketReturns, (a, m) => (a - assetReturns.Average()) * (m - marketReturns.Average())).Average();
            var marketVariance = marketReturns.Variance();
            return covariance / marketVariance;
        }

        private double CalculateMaxDrawdown(List<double> returns)
        {
            double equity = 1.0;
            double peak = 1.0;
            double maxDrawdown = 0.0;

            foreach (var ret in returns)
            {
                equity *= (1.0 + ret);
                if (equity > peak) peak = equity;
                double dd = peak > 0 ? (peak - equity) / peak : 0.0;
                if (dd > maxDrawdown) maxDrawdown = dd;
            }

            return maxDrawdown;
        }

        private async Task<Dictionary<DateTime, double>> FetchDateReturnsAsync(string symbol, DateTime startDate, DateTime endDate)
        {
            var data = await _marketDataService.GetHistoricalDataAsync(symbol.Trim().ToUpperInvariant(), 1200);
            var result = new Dictionary<DateTime, double>();
            if (data == null || data.Count < 2) return result;

            var ordered = data
                .Where(d => d.Price > 0 && d.Timestamp.Date >= startDate.Date.AddDays(-7) && d.Timestamp.Date <= endDate.Date.AddDays(1))
                .GroupBy(d => d.Timestamp.Date)
                .Select(g => g.OrderBy(x => x.Timestamp).Last())
                .OrderBy(d => d.Timestamp)
                .ToList();

            for (int i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1].Price;
                var curr = ordered[i].Price;
                if (prev > 0 && curr > 0)
                {
                    var dt = ordered[i].Timestamp.Date;
                    if (dt >= startDate.Date && dt <= endDate.Date)
                        result[dt] = (curr - prev) / prev;
                }
            }
            return result;
        }

        private async Task<Dictionary<string, Dictionary<DateTime, double>>> FetchRealFactorReturnsAsync(
            List<string> factors,
            DateTime startDate,
            DateTime endDate)
        {
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SPY" };
            foreach (var raw in factors)
            {
                switch (raw.Trim().ToUpperInvariant())
                {
                    case "MARKET": case "MKT": needed.Add("SPY"); break;
                    case "SIZE": case "SMB": needed.Add("IWM"); break;
                    case "VALUE": case "HML": needed.Add("IWD"); needed.Add("IWF"); break;
                    case "MOMENTUM": case "MOM": needed.Add("MTUM"); break;
                    case "QUALITY": case "RMW": needed.Add("QUAL"); break;
                    case "VOLATILITY": case "LOWVOL": needed.Add("USMV"); break;
                    case "RATES": case "DURATION": needed.Add("TLT"); break;
                    case "GOLD": needed.Add("GLD"); break;
                    case "OIL": needed.Add("USO"); break;
                    case "USD": needed.Add("UUP"); break;
                    default: needed.Add(raw.Trim().ToUpperInvariant()); break;
                }
            }

            var tasks = needed.ToDictionary(s => s, s => FetchDateReturnsAsync(s, startDate, endDate));
            await Task.WhenAll(tasks.Values);
            var rawRets = tasks.ToDictionary(kv => kv.Key, kv => kv.Value.Result);
            var spy = rawRets["SPY"];

            var output = new Dictionary<string, Dictionary<DateTime, double>>();
            foreach (var f in factors)
            {
                var series = new Dictionary<DateTime, double>();
                var key = f.Trim().ToUpperInvariant();
                foreach (var (dt, rSpy) in spy)
                {
                    double? val = key switch
                    {
                        "MARKET" or "MKT" => rSpy,
                        "SIZE" or "SMB" => rawRets["IWM"].TryGetValue(dt, out var r) ? r - rSpy : null,
                        "VALUE" or "HML" => rawRets["IWD"].TryGetValue(dt, out var r1) && rawRets["IWF"].TryGetValue(dt, out var r2) ? r1 - r2 : null,
                        "MOMENTUM" or "MOM" => rawRets["MTUM"].TryGetValue(dt, out var r) ? r - rSpy : null,
                        "QUALITY" or "RMW" => rawRets["QUAL"].TryGetValue(dt, out var r) ? r - rSpy : null,
                        "VOLATILITY" or "LOWVOL" => rawRets["USMV"].TryGetValue(dt, out var r) ? r - rSpy : null,
                        "RATES" or "DURATION" => rawRets["TLT"].TryGetValue(dt, out var r) ? r : null,
                        "GOLD" => rawRets["GLD"].TryGetValue(dt, out var r) ? r : null,
                        "OIL" => rawRets["USO"].TryGetValue(dt, out var r) ? r : null,
                        "USD" => rawRets["UUP"].TryGetValue(dt, out var r) ? r : null,
                        _ => rawRets.TryGetValue(key, out var d) && d.TryGetValue(dt, out var r) ? r : null,
                    };
                    if (val.HasValue) series[dt] = val.Value;
                }
                output[f] = series;
            }
            return output;
        }

        private List<double> CalculateReturns(List<double> prices)
        {
            var returns = new List<double>();
            for (int i = 1; i < prices.Count; i++)
            {
                if (prices[i - 1] != 0)
                {
                    var ret = (prices[i] - prices[i - 1]) / prices[i - 1];
                    returns.Add(ret);
                }
            }
            return returns;
        }
    }
}