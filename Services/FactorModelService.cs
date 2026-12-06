using Microsoft.Extensions.Logging;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;
using MathNet.Numerics.Distributions;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Statistics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace QuantResearchAgent.Services;

/// <summary>
/// Service for implementing multi-factor risk models
/// </summary>
public class FactorModelService
{
    private readonly ILogger<FactorModelService> _logger;
    private readonly MarketDataService _marketDataService;
    private readonly YahooFinanceService _yahooFinanceService;

    public FactorModelService(
        ILogger<FactorModelService> logger,
        MarketDataService marketDataService,
        YahooFinanceService yahooFinanceService)
    {
        _logger = logger;
        _marketDataService = marketDataService;
        _yahooFinanceService = yahooFinanceService;
    }

    /// <summary>
    /// Run Fama-French 3-Factor model analysis
    /// </summary>
    public async Task<FamaFrench3FactorModel> AnalyzeFamaFrench3FactorAsync(
        string assetSymbol,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            _logger.LogInformation("Running Fama-French 3-Factor analysis for {Asset}", assetSymbol);

            // Get asset returns
            var assetReturns = await GetAssetReturnsAsync(assetSymbol, startDate, endDate);
            if (!assetReturns.Any())
            {
                throw new InvalidOperationException($"No return data available for {assetSymbol}");
            }

            // Get Fama-French factors (simplified - in practice would load from data provider)
            var factors = await GetFamaFrenchFactorsAsync(startDate, endDate);
            if (!factors.Any())
            {
                throw new InvalidOperationException("No Fama-French factor data available");
            }

            // Align data by dates
            var alignedData = AlignFactorData(assetReturns, factors);
            if (!alignedData.Any())
            {
                throw new InvalidOperationException("No aligned data for regression");
            }

            // Run regression
            var regressionResult = RunFactorRegression(alignedData, new[] { "Market", "SMB", "HML" });

            var model = new FamaFrench3FactorModel
            {
                MarketBeta = regressionResult.Coefficients.GetValueOrDefault("Market", 0),
                SizeBeta = regressionResult.Coefficients.GetValueOrDefault("SMB", 0),
                ValueBeta = regressionResult.Coefficients.GetValueOrDefault("HML", 0),
                Alpha = regressionResult.Intercept * 252.0,
                R2 = regressionResult.RSquared,
                AnalysisDate = DateTime.UtcNow
            };
            model.FactorExposures = new Dictionary<string, double>(regressionResult.Coefficients);

            // Calculate factor returns
            model.FactorReturns = CalculateFactorReturns(alignedData, new[] { "Market", "SMB", "HML" });

            _logger.LogInformation("Fama-French 3-Factor analysis completed for {Asset}", assetSymbol);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze Fama-French 3-Factor for {Asset}", assetSymbol);
            throw;
        }
    }

    /// <summary>
    /// Run Carhart 4-Factor model analysis
    /// </summary>
    public async Task<Carhart4FactorModel> AnalyzeCarhart4FactorAsync(
        string assetSymbol,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            _logger.LogInformation("Running Carhart 4-Factor analysis for {Asset}", assetSymbol);

            // Get asset returns
            var assetReturns = await GetAssetReturnsAsync(assetSymbol, startDate, endDate);
            if (!assetReturns.Any())
            {
                throw new InvalidOperationException($"No return data available for {assetSymbol}");
            }

            // Get Carhart factors
            var factors = await GetCarhartFactorsAsync(startDate, endDate);
            if (!factors.Any())
            {
                throw new InvalidOperationException("No Carhart factor data available");
            }

            // Align data
            var alignedData = AlignFactorData(assetReturns, factors);
            if (!alignedData.Any())
            {
                throw new InvalidOperationException("No aligned data for regression");
            }

            // Run regression
            var regressionResult = RunFactorRegression(alignedData, new[] { "Market", "SMB", "HML", "MOM" });

            var model = new Carhart4FactorModel
            {
                MarketBeta = regressionResult.Coefficients.GetValueOrDefault("Market", 0),
                SizeBeta = regressionResult.Coefficients.GetValueOrDefault("SMB", 0),
                ValueBeta = regressionResult.Coefficients.GetValueOrDefault("HML", 0),
                MomentumBeta = regressionResult.Coefficients.GetValueOrDefault("MOM", 0),
                Alpha = regressionResult.Intercept * 252.0,
                R2 = regressionResult.RSquared,
                AnalysisDate = DateTime.UtcNow
            };
            model.FactorExposures = new Dictionary<string, double>(regressionResult.Coefficients);

            // Calculate factor returns
            model.FactorReturns = CalculateFactorReturns(alignedData, new[] { "Market", "SMB", "HML", "MOM" });

            _logger.LogInformation("Carhart 4-Factor analysis completed for {Asset}", assetSymbol);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze Carhart 4-Factor for {Asset}", assetSymbol);
            throw;
        }
    }

    /// <summary>
    /// Run Fama-French 5-Factor model analysis
    /// </summary>
    public async Task<FamaFrench5FactorModel> AnalyzeFamaFrench5FactorAsync(
        string assetSymbol,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            _logger.LogInformation("Running Fama-French 5-Factor analysis for {Asset}", assetSymbol);

            // Get asset returns
            var assetReturns = await GetAssetReturnsAsync(assetSymbol, startDate, endDate);
            if (!assetReturns.Any())
            {
                throw new InvalidOperationException($"No return data available for {assetSymbol}");
            }

            // Get Fama-French 5 factors
            var factors = await GetFamaFrench5FactorsAsync(startDate, endDate);
            if (!factors.Any())
            {
                throw new InvalidOperationException("No Fama-French 5-factor data available");
            }

            // Align data
            var alignedData = AlignFactorData(assetReturns, factors);
            if (!alignedData.Any())
            {
                throw new InvalidOperationException("No aligned data for regression");
            }

            // Run regression
            var regressionResult = RunFactorRegression(alignedData, new[] { "Market", "SMB", "HML", "RMW", "CMA" });

            var model = new FamaFrench5FactorModel
            {
                MarketBeta = regressionResult.Coefficients.GetValueOrDefault("Market", 0),
                SizeBeta = regressionResult.Coefficients.GetValueOrDefault("SMB", 0),
                ValueBeta = regressionResult.Coefficients.GetValueOrDefault("HML", 0),
                MomentumBeta = regressionResult.Coefficients.GetValueOrDefault("MOM", 0), // Note: MOM is not in 5-factor but keeping for inheritance
                ProfitabilityBeta = regressionResult.Coefficients.GetValueOrDefault("RMW", 0),
                InvestmentBeta = regressionResult.Coefficients.GetValueOrDefault("CMA", 0),
                Alpha = regressionResult.Intercept * 252.0,
                R2 = regressionResult.RSquared,
                AnalysisDate = DateTime.UtcNow
            };
            model.FactorExposures = new Dictionary<string, double>(regressionResult.Coefficients);

            // Calculate factor returns
            model.FactorReturns = CalculateFactorReturns(alignedData, new[] { "Market", "SMB", "HML", "RMW", "CMA" });

            _logger.LogInformation("Fama-French 5-Factor analysis completed for {Asset}", assetSymbol);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze Fama-French 5-Factor for {Asset}", assetSymbol);
            throw;
        }
    }

    /// <summary>
    /// Create custom factor model
    /// </summary>
    public async Task<CustomFactorModel> CreateCustomFactorModelAsync(
        string name,
        string description,
        List<string> factorNames,
        string assetSymbol,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            _logger.LogInformation("Creating custom factor model {Name} for {Asset}", name, assetSymbol);

            // Get asset returns
            var assetReturns = await GetAssetReturnsAsync(assetSymbol, startDate, endDate);
            if (!assetReturns.Any())
            {
                throw new InvalidOperationException($"No return data available for {assetSymbol}");
            }

            // Get custom factors (simplified - would need factor data source)
            var factors = await GetCustomFactorsAsync(factorNames, startDate, endDate);
            if (!factors.Any())
            {
                throw new InvalidOperationException("No custom factor data available");
            }

            // Align data
            var alignedData = AlignFactorData(assetReturns, factors);
            if (!alignedData.Any())
            {
                throw new InvalidOperationException("No aligned data for regression");
            }

            // Run regression
            var regressionResult = RunFactorRegression(alignedData, factorNames.ToArray());

            var model = new CustomFactorModel(name, description, factorNames)
            {
                Alpha = regressionResult.Intercept,
                R2 = regressionResult.RSquared,
                AnalysisDate = DateTime.UtcNow
            };

            // Set factor exposures
            foreach (var factor in factorNames)
            {
                model.FactorExposures[factor] = regressionResult.Coefficients.GetValueOrDefault(factor, 0);
            }

            // Calculate factor returns
            model.FactorReturns = CalculateFactorReturns(alignedData, factorNames.ToArray());

            _logger.LogInformation("Custom factor model {Name} created for {Asset}", name, assetSymbol);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create custom factor model {Name} for {Asset}", name, assetSymbol);
            throw;
        }
    }

    /// <summary>
    /// Perform factor attribution analysis
    /// </summary>
    public async Task<List<FactorAttribution>> PerformFactorAttributionAsync(
        List<string> assets,
        List<string> factors,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            _logger.LogInformation("Performing factor attribution analysis for {Count} assets", assets.Count);

            var attributions = new List<FactorAttribution>();

            foreach (var asset in assets)
            {
                var attribution = await PerformSingleAssetAttributionAsync(asset, factors, startDate, endDate);
                if (attribution != null)
                {
                    attributions.Add(attribution);
                }
            }

            _logger.LogInformation("Factor attribution analysis completed for {Count} assets", attributions.Count);
            return attributions;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to perform factor attribution analysis");
            throw;
        }
    }

    private async Task<FactorAttribution?> PerformSingleAssetAttributionAsync(
        string asset,
        List<string> factors,
        DateTime startDate,
        DateTime endDate)
    {
        try
        {
            // Get asset returns
            var assetReturns = await GetAssetReturnsAsync(asset, startDate, endDate);
            if (!assetReturns.Any()) return null;

            // Get factor data
            var factorData = await GetCustomFactorsAsync(factors, startDate, endDate);
            if (!factorData.Any()) return null;

            // Align data
            var alignedData = AlignFactorData(assetReturns, factorData);
            if (!alignedData.Any()) return null;

            // Run regression
            var regressionResult = RunFactorRegression(alignedData, factors.ToArray());

            var attribution = new FactorAttribution
            {
                Asset = asset,
                PeriodStart = startDate,
                PeriodEnd = endDate,
                ResidualReturn = regressionResult.Intercept
            };

            // Calculate factor contributions
            foreach (var factor in factors)
            {
                var exposure = regressionResult.Coefficients.GetValueOrDefault(factor, 0);
                var factorReturn = alignedData.Average(d => d.FactorValues.GetValueOrDefault(factor, 0));
                attribution.FactorContributions[factor] = exposure * factorReturn;
            }

            attribution.TotalAttribution = attribution.FactorContributions.Values.Sum() + attribution.ResidualReturn;

            return attribution;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to perform attribution for asset {Asset}", asset);
            return null;
        }
    }

    private const double DailyRiskFreeRate = 0.0425 / 252.0;

    private async Task<Dictionary<DateTime, double>> GetAssetReturnsAsync(string symbol, DateTime startDate, DateTime endDate)
    {
        var daysSpan = Math.Max(60, (int)(endDate - startDate).TotalDays);
        var limit = Math.Clamp((int)(daysSpan * 0.85) + 60, 260, 2600);
        var bars = await _marketDataService.GetHistoricalDataAsync(symbol.Trim().ToUpperInvariant(), limit);
        var returns = new Dictionary<DateTime, double>();
        if (bars == null || bars.Count < 2)
        {
            return returns;
        }

        var ordered = bars
            .Where(b => b.Price > 0 && b.Timestamp.Date >= startDate.Date.AddDays(-7) && b.Timestamp.Date <= endDate.Date.AddDays(1))
            .GroupBy(b => b.Timestamp.Date)
            .Select(g => g.OrderBy(x => x.Timestamp).Last())
            .OrderBy(b => b.Timestamp)
            .ToList();

        for (int i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1].Price;
            var curr = ordered[i].Price;
            if (prev > 0 && curr > 0)
            {
                var dt = ordered[i].Timestamp.Date;
                if (dt >= startDate.Date && dt <= endDate.Date)
                {
                    returns[dt] = (curr - prev) / prev;
                }
            }
        }

        return returns;
    }

    private async Task<Dictionary<string, Dictionary<DateTime, double>>> FetchMultipleReturnsAsync(
        IEnumerable<string> symbols,
        DateTime startDate,
        DateTime endDate)
    {
        var distinct = symbols.Select(s => s.Trim().ToUpperInvariant()).Distinct().ToList();
        var tasks = distinct.ToDictionary(s => s, s => GetAssetReturnsAsync(s, startDate, endDate));
        await Task.WhenAll(tasks.Values);
        return tasks.ToDictionary(kv => kv.Key, kv => kv.Value.Result);
    }

    /// <summary>
    /// Real ETF factor-mimicking portfolios:
    /// Market = SPY - Rf, SMB = IWM - SPY, HML = IWD - IWF.
    /// </summary>
    private async Task<List<FactorData>> GetFamaFrenchFactorsAsync(DateTime startDate, DateTime endDate)
    {
        var rets = await FetchMultipleReturnsAsync(new[] { "SPY", "IWM", "IWD", "IWF" }, startDate, endDate);
        var spy = rets["SPY"];
        var iwm = rets["IWM"];
        var iwd = rets["IWD"];
        var iwf = rets["IWF"];

        var dates = spy.Keys.OrderBy(d => d).ToList();
        var factors = new List<FactorData>(dates.Count);
        foreach (var dt in dates)
        {
            if (!iwm.TryGetValue(dt, out var rIwm) || !iwd.TryGetValue(dt, out var rIwd) || !iwf.TryGetValue(dt, out var rIwf))
                continue;
            var rSpy = spy[dt];
            factors.Add(new FactorData
            {
                Date = dt,
                FactorValues = new Dictionary<string, double>
                {
                    ["Market"] = rSpy - DailyRiskFreeRate,
                    ["SMB"] = rIwm - rSpy,
                    ["HML"] = rIwd - rIwf,
                }
            });
        }

        return factors;
    }

    /// <summary>
    /// Real Carhart 4-Factor series (FF3 + MOM = MTUM - SPY).
    /// </summary>
    private async Task<List<FactorData>> GetCarhartFactorsAsync(DateTime startDate, DateTime endDate)
    {
        var rets = await FetchMultipleReturnsAsync(new[] { "SPY", "IWM", "IWD", "IWF", "MTUM" }, startDate, endDate);
        var spy = rets["SPY"];
        var iwm = rets["IWM"];
        var iwd = rets["IWD"];
        var iwf = rets["IWF"];
        var mtum = rets["MTUM"];

        var dates = spy.Keys.OrderBy(d => d).ToList();
        var factors = new List<FactorData>(dates.Count);
        foreach (var dt in dates)
        {
            if (!iwm.TryGetValue(dt, out var rIwm) || !iwd.TryGetValue(dt, out var rIwd) || !iwf.TryGetValue(dt, out var rIwf) || !mtum.TryGetValue(dt, out var rMtum))
                continue;
            var rSpy = spy[dt];
            factors.Add(new FactorData
            {
                Date = dt,
                FactorValues = new Dictionary<string, double>
                {
                    ["Market"] = rSpy - DailyRiskFreeRate,
                    ["SMB"] = rIwm - rSpy,
                    ["HML"] = rIwd - rIwf,
                    ["MOM"] = rMtum - rSpy,
                }
            });
        }

        return factors;
    }

    /// <summary>
    /// Real Fama-French 5-Factor series (Market, SMB, HML, RMW = QUAL - SPY, CMA = USMV - QQQ, plus MOM).
    /// </summary>
    private async Task<List<FactorData>> GetFamaFrench5FactorsAsync(DateTime startDate, DateTime endDate)
    {
        var rets = await FetchMultipleReturnsAsync(new[] { "SPY", "IWM", "IWD", "IWF", "MTUM", "QUAL", "USMV", "QQQ" }, startDate, endDate);
        var spy = rets["SPY"];
        var iwm = rets["IWM"];
        var iwd = rets["IWD"];
        var iwf = rets["IWF"];
        var mtum = rets["MTUM"];
        var qual = rets["QUAL"];
        var usmv = rets["USMV"];
        var qqq = rets["QQQ"];

        var dates = spy.Keys.OrderBy(d => d).ToList();
        var factors = new List<FactorData>(dates.Count);
        foreach (var dt in dates)
        {
            if (!iwm.TryGetValue(dt, out var rIwm) || !iwd.TryGetValue(dt, out var rIwd) || !iwf.TryGetValue(dt, out var rIwf) ||
                !qual.TryGetValue(dt, out var rQual) || !usmv.TryGetValue(dt, out var rUsmv) || !qqq.TryGetValue(dt, out var rQqq))
                continue;
            var rSpy = spy[dt];
            var rMtum = mtum.TryGetValue(dt, out var m) ? m : rSpy;
            factors.Add(new FactorData
            {
                Date = dt,
                FactorValues = new Dictionary<string, double>
                {
                    ["Market"] = rSpy - DailyRiskFreeRate,
                    ["SMB"] = rIwm - rSpy,
                    ["HML"] = rIwd - rIwf,
                    ["MOM"] = rMtum - rSpy,
                    ["RMW"] = rQual - rSpy,
                    ["CMA"] = rUsmv - rQqq,
                }
            });
        }

        return factors;
    }

    /// <summary>
    /// Real custom factor series supporting canonical factor names or arbitrary ETF/ticker proxies.
    /// </summary>
    private async Task<List<FactorData>> GetCustomFactorsAsync(List<string> factorNames, DateTime startDate, DateTime endDate)
    {
        var neededTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SPY" };
        foreach (var raw in factorNames)
        {
            var f = raw.Trim();
            switch (f.ToUpperInvariant())
            {
                case "MARKET": case "MKT": neededTickers.Add("SPY"); break;
                case "SMB": case "SIZE": neededTickers.Add("IWM"); break;
                case "HML": case "VALUE": neededTickers.Add("IWD"); neededTickers.Add("IWF"); break;
                case "MOM": case "MOMENTUM": neededTickers.Add("MTUM"); break;
                case "RMW": case "QUALITY": case "PROFITABILITY": neededTickers.Add("QUAL"); break;
                case "CMA": case "INVESTMENT": case "LOWVOL": neededTickers.Add("USMV"); neededTickers.Add("QQQ"); break;
                case "RATES": case "DURATION": neededTickers.Add("TLT"); break;
                case "GOLD": neededTickers.Add("GLD"); break;
                case "OIL": neededTickers.Add("USO"); break;
                case "USD": neededTickers.Add("UUP"); break;
                default: neededTickers.Add(f.ToUpperInvariant()); break;
            }
        }

        var rets = await FetchMultipleReturnsAsync(neededTickers, startDate, endDate);
        var baseDates = rets["SPY"].Keys.OrderBy(d => d).ToList();
        var factors = new List<FactorData>(baseDates.Count);

        foreach (var dt in baseDates)
        {
            var values = new Dictionary<string, double>();
            bool allPresent = true;
            var rSpy = rets["SPY"][dt];
            foreach (var raw in factorNames)
            {
                var f = raw.Trim();
                double? val = f.ToUpperInvariant() switch
                {
                    "MARKET" or "MKT" => rSpy - DailyRiskFreeRate,
                    "SMB" or "SIZE" => rets["IWM"].TryGetValue(dt, out var r) ? r - rSpy : null,
                    "HML" or "VALUE" => rets["IWD"].TryGetValue(dt, out var r1) && rets["IWF"].TryGetValue(dt, out var r2) ? r1 - r2 : null,
                    "MOM" or "MOMENTUM" => rets["MTUM"].TryGetValue(dt, out var r) ? r - rSpy : null,
                    "RMW" or "QUALITY" or "PROFITABILITY" => rets["QUAL"].TryGetValue(dt, out var r) ? r - rSpy : null,
                    "CMA" or "INVESTMENT" or "LOWVOL" => rets["USMV"].TryGetValue(dt, out var r1) && rets["QQQ"].TryGetValue(dt, out var r2) ? r1 - r2 : null,
                    "RATES" or "DURATION" => rets["TLT"].TryGetValue(dt, out var r) ? r : null,
                    "GOLD" => rets["GLD"].TryGetValue(dt, out var r) ? r : null,
                    "OIL" => rets["USO"].TryGetValue(dt, out var r) ? r : null,
                    "USD" => rets["UUP"].TryGetValue(dt, out var r) ? r : null,
                    _ => rets.TryGetValue(f.ToUpperInvariant(), out var d) && d.TryGetValue(dt, out var r) ? r : null,
                };
                if (!val.HasValue) { allPresent = false; break; }
                values[raw] = val.Value;
            }
            if (allPresent) factors.Add(new FactorData { Date = dt, FactorValues = values });
        }

        return factors;
    }

    private List<FactorData> AlignFactorData(
        Dictionary<DateTime, double> assetReturns,
        List<FactorData> factors)
    {
        var aligned = new List<FactorData>();

        foreach (var factorData in factors)
        {
            if (assetReturns.TryGetValue(factorData.Date, out var assetRet))
            {
                var alignedFactor = new FactorData
                {
                    Date = factorData.Date,
                    FactorValues = new Dictionary<string, double>(factorData.FactorValues)
                };
                // Excess return over daily risk-free rate for institutional factor regression
                alignedFactor.FactorValues["AssetReturn"] = assetRet - DailyRiskFreeRate;
                aligned.Add(alignedFactor);
            }
        }

        return aligned;
    }

    private FactorRegressionResult RunFactorRegression(List<FactorData> data, string[] factorNames)
    {
        if (data.Count <= factorNames.Length + 2 || factorNames.Length == 0)
        {
            throw new InvalidOperationException($"Insufficient aligned trading days ({data.Count}) for {factorNames.Length}-factor OLS regression.");
        }

        var n = data.Count;
        var k = factorNames.Length;

        var y = Vector<double>.Build.Dense(n);
        var X = Matrix<double>.Build.Dense(n, k + 1);

        for (int i = 0; i < n; i++)
        {
            y[i] = data[i].FactorValues.GetValueOrDefault("AssetReturn", 0);
            X[i, 0] = 1.0;
            for (int j = 0; j < k; j++)
            {
                X[i, j + 1] = data[i].FactorValues.GetValueOrDefault(factorNames[j], 0);
            }
        }

        var qr = X.QR();
        var beta = qr.R.Solve(qr.Q.Transpose() * y);

        var yPredicted = X * beta;
        var residVec = y - yPredicted;
        var ssRes = residVec.PointwisePower(2).Sum();
        var ssTot = (y - y.Average()).PointwisePower(2).Sum();
        var rSquared = ssTot > 1e-12 ? Math.Clamp(1.0 - (ssRes / ssTot), 0.0, 1.0) : 0.0;
        var df = Math.Max(1, n - k - 1);
        var sigma2 = ssRes / df;

        // Exact OLS standard errors: sqrt(diag(sigma^2 * (X'X)^-1))
        var xtx = X.TransposeThisAndMultiply(X);
        var xtxInv = (xtx + Matrix<double>.Build.DenseIdentity(k + 1) * 1e-12).Inverse();

        var coefficients = new Dictionary<string, double>();
        var tStats = new Dictionary<string, double>();
        var pValues = new Dictionary<string, double>();

        for (int j = 0; j < k; j++)
        {
            var coef = beta[j + 1];
            var se = Math.Sqrt(Math.Max(1e-18, sigma2 * xtxInv[j + 1, j + 1]));
            var tStat = coef / se;
            var pVal = 2.0 * (1.0 - StudentT.CDF(0.0, 1.0, df, Math.Abs(tStat)));
            coefficients[factorNames[j]] = Math.Round(coef, 4);
            tStats[factorNames[j]] = Math.Round(tStat, 3);
            pValues[factorNames[j]] = Math.Round(Math.Clamp(pVal, 0.0, 1.0), 4);
        }

        return new FactorRegressionResult
        {
            Coefficients = coefficients,
            Intercept = beta[0],
            RSquared = Math.Round(rSquared, 4),
            AdjustedRSquared = Math.Round(1.0 - ((1.0 - rSquared) * (n - 1) / df), 4),
            TStatistics = tStats,
            PValues = pValues,
            Residuals = residVec.ToList(),
            AnalysisDate = DateTime.UtcNow
        };
    }

    private Dictionary<string, double> CalculateFactorReturns(List<FactorData> data, string[] factorNames)
    {
        var factorReturns = new Dictionary<string, double>();

        foreach (var factor in factorNames)
        {
            var returns = data.Select(d => d.FactorValues.GetValueOrDefault(factor, 0)).ToList();
            // Annualized factor return
            factorReturns[factor] = returns.Any() ? Math.Round(returns.Average() * 252.0, 4) : 0;
        }

        return factorReturns;
    }
}
