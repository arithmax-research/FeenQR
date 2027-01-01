using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;

namespace QuantResearchAgent.Services;

/// <summary>
/// Enhanced Fundamental Analysis service that combines data from multiple free sources
/// Provides comprehensive fundamental analysis with integrated data sources
/// Primary source: Arithmax Chest (achest). Fallback: FMP -> Alpha Vantage -> Yahoo Finance -> Alpaca
/// </summary>
public class EnhancedFundamentalAnalysisService
{
    private readonly AlphaVantageService _alphaVantageService;
    private readonly FinancialModelingPrepService _fmpService;
    private readonly FinnhubService _finnhubService;
    private readonly TiingoService _tiingoService;
    private readonly YFinanceApiService _yfinanceService;
    private readonly AlpacaService _alpacaService;
    private readonly AchestService _achestService;
    private readonly ILogger<EnhancedFundamentalAnalysisService> _logger;
    private readonly LLMRouterService _llmService;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime ExpiresAt, EnhancedCompanyOverview Data)> _overviewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime ExpiresAt, EnhancedValuationAnalysis Data)> _valuationCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan FundamentalCacheTtl = TimeSpan.FromMinutes(5);
    private const int MaxFundamentalCacheEntries = 500;

    private async Task<T?> TryFetchAsync<T>(Func<Task<T>> fetch, string providerName, string symbol)
    {
        try { return await fetch(); }
        catch (Exception ex)
        {
            _logger.LogDebug("Fundamental provider {Provider} skipped for {Symbol}: {Message}", providerName, symbol, ex.Message);
            return default;
        }
    }

    private static void TrimCache<T>(System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime ExpiresAt, T Data)> cache)
    {
        if (cache.Count <= MaxFundamentalCacheEntries) return;
        foreach (var k in cache.OrderBy(kv => kv.Value.ExpiresAt).Take(cache.Count - MaxFundamentalCacheEntries + 50).Select(kv => kv.Key).ToList())
            cache.TryRemove(k, out _);
    }

    public EnhancedFundamentalAnalysisService(
        AlphaVantageService alphaVantageService,
        FinancialModelingPrepService fmpService,
        FinnhubService finnhubService,
        TiingoService tiingoService,
        YFinanceApiService yfinanceService,
        AlpacaService alpacaService,
        ILogger<EnhancedFundamentalAnalysisService> logger,
        LLMRouterService llmService,
        AchestService achestService)
    {
        _alphaVantageService = alphaVantageService;
        _fmpService = fmpService;
        _finnhubService = finnhubService;
        _tiingoService = tiingoService;
        _yfinanceService = yfinanceService;
        _alpacaService = alpacaService;
        _logger = logger;
        _llmService = llmService;
        _achestService = achestService;
    }

    private decimal ParseDecimal(object value)
    {
        if (value is string s)
            return decimal.TryParse(s, out var result) ? result : 0m;
        if (value is decimal d)
            return d;
        return 0m;
    }

    /// <summary>
    /// Get comprehensive company overview combining multiple data sources
    /// Primary: Achest -> FMP -> Finnhub -> Tiingo -> Alpha Vantage -> Yahoo Finance -> Alpaca
    /// </summary>
    public async Task<EnhancedCompanyOverview> GetComprehensiveCompanyOverviewAsync(string symbol)
    {
        var normSymbol = symbol?.Trim().ToUpperInvariant() ?? string.Empty;
        if (_overviewCache.TryGetValue(normSymbol, out var cachedOverview) && cachedOverview.ExpiresAt > DateTime.UtcNow)
            return cachedOverview.Data;

        try
        {
            // Phase 1: Primary sources only (FMP/Achest) — avoid firing 10+ redundant provider calls when primary succeeds.
            var fmpProfileTask = TryFetchAsync(() => _fmpService.GetCompanyProfileAsync(normSymbol), "FMP.Profile", normSymbol);
            var fmpKeyMetricsTask = TryFetchAsync(() => _fmpService.GetKeyMetricsAsync(normSymbol, 1), "FMP.KeyMetrics", normSymbol);
            var fmpRatiosTask = TryFetchAsync(() => _fmpService.GetFinancialRatiosAsync(normSymbol, 1), "FMP.Ratios", normSymbol);
            var fmpQuoteTask = TryFetchAsync(() => _fmpService.GetQuoteAsync(normSymbol), "FMP.Quote", normSymbol);
            var betaTask = TryFetchAsync(() => _achestService.GetBetaAsync(normSymbol), "Achest.Beta", normSymbol);

            await Task.WhenAll(fmpProfileTask, fmpKeyMetricsTask, fmpRatiosTask, fmpQuoteTask, betaTask);

            var fmpProfile = await fmpProfileTask;
            var fmpKeyMetrics = await fmpKeyMetricsTask;
            var fmpRatios = await fmpRatiosTask;
            var fmpQuote = await fmpQuoteTask;
            var achestBeta = await betaTask;

            var keyMetrics = fmpKeyMetrics?.FirstOrDefault();
            var ratios = fmpRatios?.FirstOrDefault();

            // Phase 2: Query secondary fallback providers ONLY when primary data is incomplete.
            bool needsFallback = fmpProfile == null || keyMetrics == null || fmpQuote == null ||
                                 (keyMetrics.PeRatio ?? 0m) <= 0m || string.IsNullOrWhiteSpace(fmpProfile.CompanyName);
            FinnhubMetrics? finnhubMetrics = null;
            TiingoDailyData? tiingoMetadata = null;
            AlphaVantageCompanyOverview? alphaVantageOverview = null;
            YFinanceFundamentals? yfinance = null;

            if (needsFallback)
            {
                var finnhubMetricsTask = TryFetchAsync(() => _finnhubService.GetCompanyMetricsAsync(normSymbol), "Finnhub", normSymbol);
                var tiingoMetadataTask = TryFetchAsync(() => _tiingoService.GetDailyMetadataAsync(normSymbol), "Tiingo", normSymbol);
                var alphaVantageOverviewTask = TryFetchAsync(() => _alphaVantageService.GetCompanyOverviewAsync(normSymbol), "AlphaVantage", normSymbol);
                var yfinanceTask = TryFetchAsync(() => _yfinanceService.GetFundamentalsAsync(normSymbol), "YFinance", normSymbol);

                await Task.WhenAll(finnhubMetricsTask, tiingoMetadataTask, alphaVantageOverviewTask, yfinanceTask);
                finnhubMetrics = await finnhubMetricsTask;
                tiingoMetadata = await tiingoMetadataTask;
                alphaVantageOverview = await alphaVantageOverviewTask;
                yfinance = await yfinanceTask;
            }

            _logger.LogInformation($"Data sources for {symbol} - FMP: {fmpProfile != null}, Finnhub: {finnhubMetrics != null}, Tiingo: {tiingoMetadata != null}, AlphaVantage: {alphaVantageOverview != null}, YFinance: {yfinance != null}");

            // Combine data from all sources with cascading fallback logic: FMP -> Finnhub -> Tiingo -> Alpha Vantage -> YFinance -> Alpaca
            var overview = new EnhancedCompanyOverview
            {
                Symbol = symbol,
                CompanyName = fmpProfile?.CompanyName ?? alphaVantageOverview?.Name ?? tiingoMetadata?.Name,
                Description = fmpProfile?.Description ?? alphaVantageOverview?.Description ?? yfinance?.LongBusinessSummary ?? tiingoMetadata?.Description,
                Industry = fmpProfile?.Industry ?? tiingoMetadata?.Industry ?? alphaVantageOverview?.Industry ?? yfinance?.Industry,
                Sector = fmpProfile?.Sector ?? tiingoMetadata?.Sector ?? alphaVantageOverview?.Sector ?? yfinance?.Sector,
                Exchange = fmpQuote?.Exchange ?? tiingoMetadata?.ExchangeCode ?? alphaVantageOverview?.Exchange,
                Country = fmpProfile?.Country ?? alphaVantageOverview?.Country,
                Website = fmpProfile?.Website ?? tiingoMetadata?.Website ?? alphaVantageOverview?.Website,
                CEO = fmpProfile?.CEO,
                Employees = int.TryParse(fmpProfile?.FullTimeEmployees, out var emp) ? emp : 0,
                MarketCap = (keyMetrics?.MarketCap ?? 0L) > 0 ? keyMetrics.MarketCap.Value : (fmpQuote?.MarketCap > 0.0m ? (long)fmpQuote.MarketCap : ((tiingoMetadata?.MarketCap ?? 0m) > 0 ? (long)tiingoMetadata.MarketCap.Value : (long.TryParse(alphaVantageOverview?.MarketCapitalization, out var mc) ? mc : (yfinance?.MarketCap ?? 0L)))),
                
                // P/E Ratio - quad fallback: FMP -> Alpha Vantage -> YFinance -> Tiingo
                PERatio = (keyMetrics?.PeRatio ?? 0m) > 0 ? keyMetrics.PeRatio.Value : (ParseDecimal(alphaVantageOverview?.PERatio) > 0 ? ParseDecimal(alphaVantageOverview?.PERatio) : ((tiingoMetadata?.PERatio ?? 0m) > 0 ? tiingoMetadata.PERatio.Value : (yfinance?.TrailingPE ?? 0m))),
                
                // PEG Ratio - penta fallback: FMP -> Finnhub -> Tiingo -> Alpha Vantage -> YFinance
                PEGRatio = (ratios?.PriceEarningsToGrowthRatio ?? 0m) > 0 ? ratios.PriceEarningsToGrowthRatio : ((finnhubMetrics?.PEGRatio ?? 0m) > 0 ? finnhubMetrics.PEGRatio.Value : ((tiingoMetadata?.PEGRatio ?? 0m) > 0 ? tiingoMetadata.PEGRatio.Value : (ParseDecimal(alphaVantageOverview?.PEGRatio) > 0 ? ParseDecimal(alphaVantageOverview?.PEGRatio) : (yfinance?.PegRatio ?? 0m)))),
                
                BookValue = keyMetrics?.BookValuePerShare ?? (ParseDecimal(alphaVantageOverview?.BookValue) > 0 ? ParseDecimal(alphaVantageOverview?.BookValue) : 0m),
                DividendPerShare = (tiingoMetadata?.DividendPerShare ?? 0m) > 0 ? tiingoMetadata.DividendPerShare.Value : (ParseDecimal(alphaVantageOverview?.DividendPerShare) > 0 ? ParseDecimal(alphaVantageOverview?.DividendPerShare) : 0m),
                DividendYield = ratios?.DividendYield ?? ((finnhubMetrics?.DividendYield ?? 0m) > 0 ? finnhubMetrics.DividendYield.Value : ((tiingoMetadata?.DividendYield ?? 0m) > 0 ? tiingoMetadata.DividendYield.Value : (ParseDecimal(alphaVantageOverview?.DividendYield) > 0 ? ParseDecimal(alphaVantageOverview?.DividendYield) : (yfinance?.DividendYield ?? 0m)))),
                
                // EPS - triple fallback
                EPS = keyMetrics?.NetIncomePerShare ?? ((tiingoMetadata?.EPS ?? 0m) > 0 ? tiingoMetadata.EPS.Value : (ParseDecimal(alphaVantageOverview?.EPS) > 0 ? ParseDecimal(alphaVantageOverview?.EPS) : (yfinance?.TrailingPE > 0 && yfinance?.CurrentPrice > 0 ? (yfinance.CurrentPrice.Value / yfinance.TrailingPE.Value) : 0m))),
                
                RevenuePerShareTTM = keyMetrics?.RevenuePerShare ?? ((finnhubMetrics?.RevenuePerShare ?? 0m) > 0 ? finnhubMetrics.RevenuePerShare.Value : (ParseDecimal(alphaVantageOverview?.RevenuePerShareTTM) > 0 ? ParseDecimal(alphaVantageOverview?.RevenuePerShareTTM) : 0m)),
                
                // Profitability Metrics - triple fallback
                ProfitMargin = (ratios?.NetProfitMargin ?? 0m) > 0 ? ratios.NetProfitMargin : ((finnhubMetrics?.NetMargin ?? 0m) > 0 ? finnhubMetrics.NetMargin.Value : ((tiingoMetadata?.ProfitMargin ?? 0m) > 0 ? tiingoMetadata.ProfitMargin.Value : (ParseDecimal(alphaVantageOverview?.ProfitMargin) > 0 ? ParseDecimal(alphaVantageOverview?.ProfitMargin) : 0m))),
                OperatingMarginTTM = (ratios?.OperatingMargin ?? 0m) > 0 ? ratios.OperatingMargin : ((finnhubMetrics?.OperatingMargin ?? 0m) > 0 ? finnhubMetrics.OperatingMargin.Value : ((tiingoMetadata?.OperatingMargin ?? 0m) > 0 ? tiingoMetadata.OperatingMargin.Value : (ParseDecimal(alphaVantageOverview?.OperatingMarginTTM) > 0 ? ParseDecimal(alphaVantageOverview?.OperatingMarginTTM) : 0m))),
                ReturnOnAssetsTTM = (ratios?.ReturnOnAssets ?? 0m) > 0 ? ratios.ReturnOnAssets : ((finnhubMetrics?.ROA ?? 0m) > 0 ? finnhubMetrics.ROA.Value : ((tiingoMetadata?.ROA ?? 0m) > 0 ? tiingoMetadata.ROA.Value : (ParseDecimal(alphaVantageOverview?.ReturnOnAssetsTTM) > 0 ? ParseDecimal(alphaVantageOverview?.ReturnOnAssetsTTM) : 0m))),
                ReturnOnEquityTTM = (ratios?.ReturnOnEquity ?? 0m) > 0 ? ratios.ReturnOnEquity : ((finnhubMetrics?.ROE ?? 0m) > 0 ? finnhubMetrics.ROE.Value : ((tiingoMetadata?.ROE ?? 0m) > 0 ? tiingoMetadata.ROE.Value : (ParseDecimal(alphaVantageOverview?.ReturnOnEquityTTM) > 0 ? ParseDecimal(alphaVantageOverview?.ReturnOnEquityTTM) : (yfinance?.ReturnOnEquity ?? 0m)))),
                
                QuarterlyEarningsGrowthYOY = (ParseDecimal(alphaVantageOverview?.QuarterlyEarningsGrowthYOY) > 0 ? ParseDecimal(alphaVantageOverview?.QuarterlyEarningsGrowthYOY) : ((tiingoMetadata?.EPSGrowth ?? 0m) > 0 ? tiingoMetadata.EPSGrowth.Value : (yfinance?.EarningsGrowth ?? 0m))),
                QuarterlyRevenueGrowthYOY = (ParseDecimal(alphaVantageOverview?.QuarterlyRevenueGrowthYOY) > 0 ? ParseDecimal(alphaVantageOverview?.QuarterlyRevenueGrowthYOY) : (yfinance?.RevenueGrowth ?? 0m)),
                AnalystTargetPrice = ParseDecimal(alphaVantageOverview?.AnalystTargetPrice),
                TrailingPE = (keyMetrics?.PeRatio ?? 0m) > 0 ? keyMetrics.PeRatio.Value : (ParseDecimal(alphaVantageOverview?.PERatio) > 0 ? ParseDecimal(alphaVantageOverview?.PERatio) : ((tiingoMetadata?.PERatio ?? 0m) > 0 ? tiingoMetadata.PERatio.Value : (yfinance?.TrailingPE ?? 0m))),
                // Forward P/E - Finnhub -> Alpha Vantage -> YFinance (never map ForwardDividendYield to ForwardPE)
                ForwardPE = ((finnhubMetrics?.ForwardPE ?? 0m) > 0 ? finnhubMetrics.ForwardPE.Value : (ParseDecimal(alphaVantageOverview?.ForwardPE) > 0 ? ParseDecimal(alphaVantageOverview?.ForwardPE) : (yfinance?.ForwardPE ?? 0m))),
                PriceToSalesRatioTTM = keyMetrics?.PriceToSalesRatio ?? ((finnhubMetrics?.PriceToSales ?? 0m) > 0 ? finnhubMetrics.PriceToSales.Value : ((tiingoMetadata?.PriceToSales ?? 0m) > 0 ? tiingoMetadata.PriceToSales.Value : (ParseDecimal(alphaVantageOverview?.PriceToSalesRatioTTM) > 0 ? ParseDecimal(alphaVantageOverview?.PriceToSalesRatioTTM) : (yfinance?.PriceToSalesTrailing12Months ?? 0m)))),
                PriceToBookRatio = keyMetrics?.PbRatio ?? ((finnhubMetrics?.PriceToBook ?? 0m) > 0 ? finnhubMetrics.PriceToBook.Value : ((tiingoMetadata?.PriceToBook ?? 0m) > 0 ? tiingoMetadata.PriceToBook.Value : (ParseDecimal(alphaVantageOverview?.PriceToBookRatio) > 0 ? ParseDecimal(alphaVantageOverview?.PriceToBookRatio) : (yfinance?.PriceToBook ?? 0m)))),
                EVToRevenue = (keyMetrics?.EvToSales ?? 0m) > 0 ? keyMetrics.EvToSales.Value : ((finnhubMetrics?.EVToRevenue ?? 0m) > 0 ? finnhubMetrics.EVToRevenue.Value : ((tiingoMetadata?.EVToRevenue ?? 0m) > 0 ? tiingoMetadata.EVToRevenue.Value : (ParseDecimal(alphaVantageOverview?.EVToRevenue) > 0 ? ParseDecimal(alphaVantageOverview?.EVToRevenue) : 0m))),
                // EV/EBITDA - penta fallback: FMP -> Finnhub -> Tiingo -> Alpha Vantage -> 0 (if all fail)
                EVToEBITDA = (keyMetrics?.EnterpriseValueOverEBITDA ?? 0m) > 0 ? keyMetrics.EnterpriseValueOverEBITDA.Value : ((finnhubMetrics?.EVToEBITDA ?? 0m) > 0 ? finnhubMetrics.EVToEBITDA.Value : ((tiingoMetadata?.EVToEBITDA ?? 0m) > 0 ? tiingoMetadata.EVToEBITDA.Value : (ParseDecimal(alphaVantageOverview?.EVToEBITDA) > 0 ? ParseDecimal(alphaVantageOverview?.EVToEBITDA) : 0m))),
                Beta = (decimal?)achestBeta ?? ((finnhubMetrics?.Beta ?? 0m) > 0 ? finnhubMetrics.Beta.Value : ((tiingoMetadata?.Beta ?? 0m) > 0 ? tiingoMetadata.Beta.Value : (ParseDecimal(alphaVantageOverview?.Beta) > 0 ? ParseDecimal(alphaVantageOverview?.Beta) : (yfinance?.Beta ?? 0m)))),
                FiftyTwoWeekHigh = fmpQuote?.YearHigh ?? ((tiingoMetadata?.FiftyTwoWeekHigh ?? 0m) > 0 ? tiingoMetadata.FiftyTwoWeekHigh.Value : (ParseDecimal(alphaVantageOverview?.FiftyTwoWeekHigh) > 0 ? ParseDecimal(alphaVantageOverview?.FiftyTwoWeekHigh) : (yfinance?.FiftyTwoWeekHigh ?? 0m))),
                FiftyTwoWeekLow = fmpQuote?.YearLow ?? ((tiingoMetadata?.FiftyTwoWeekLow ?? 0m) > 0 ? tiingoMetadata.FiftyTwoWeekLow.Value : (ParseDecimal(alphaVantageOverview?.FiftyTwoWeekLow) > 0 ? ParseDecimal(alphaVantageOverview?.FiftyTwoWeekLow) : (yfinance?.FiftyTwoWeekLow ?? 0m))),
                FiftyDayMovingAverage = fmpQuote?.PriceAvg50 ?? (ParseDecimal(alphaVantageOverview?.FiftyDayMovingAverage) > 0 ? ParseDecimal(alphaVantageOverview?.FiftyDayMovingAverage) : 0m),
                TwoHundredDayMovingAverage = fmpQuote?.PriceAvg200 ?? (ParseDecimal(alphaVantageOverview?.TwoHundredDayMovingAverage) > 0 ? ParseDecimal(alphaVantageOverview?.TwoHundredDayMovingAverage) : 0m),
                SharesOutstanding = fmpQuote?.SharesOutstanding > 0 ? fmpQuote.SharesOutstanding : ((tiingoMetadata?.SharesOutstanding ?? 0L) > 0 ? tiingoMetadata.SharesOutstanding.Value : (long.TryParse(alphaVantageOverview?.SharesOutstanding, out var so) ? so : (yfinance?.SharesOutstanding ?? 0L))),
                DividendDate = alphaVantageOverview?.DividendDate,
                ExDividendDate = alphaVantageOverview?.ExDividendDate,
                LastSplitFactor = alphaVantageOverview?.LastSplitFactor,
                LastSplitDate = alphaVantageOverview?.LastSplitDate,
                IpoDate = fmpProfile?.IpoDate,
                IsActivelyTrading = fmpProfile?.IsActivelyTrading ?? false
            };

            _overviewCache[normSymbol] = (DateTime.UtcNow.Add(FundamentalCacheTtl), overview);
            TrimCache(_overviewCache);
            return overview;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting comprehensive overview for {symbol}");
            return null;
        }
    }

    /// <summary>
    /// Get comprehensive financial statements analysis
    /// </summary>
    public async Task<EnhancedFinancialStatements> GetComprehensiveFinancialStatementsAsync(string symbol)
    {
        try
        {
            // Get data from FMP
            var fmpIncomeTask = _fmpService.GetIncomeStatementAsync(symbol, 4);
            var fmpBalanceTask = _fmpService.GetBalanceSheetAsync(symbol, 4);
            var fmpCashFlowTask = _fmpService.GetCashFlowAsync(symbol, 4);

            await Task.WhenAll(fmpIncomeTask, fmpBalanceTask, fmpCashFlowTask);

            var fmpIncome = await fmpIncomeTask;
            var fmpBalance = await fmpBalanceTask;
            var fmpCashFlow = await fmpCashFlowTask;

            // Convert FMP data to Enhanced types
            var statements = new EnhancedFinancialStatements
            {
                Symbol = symbol,
                IncomeStatements = fmpIncome?.Select(f => new EnhancedIncomeStatement
                {
                    Date = f.Date,
                    Period = f.Period,
                    Revenue = f.Revenue ?? 0L,
                    CostOfRevenue = f.CostOfRevenue ?? 0L,
                    GrossProfit = f.GrossProfit ?? 0L,
                    OperatingExpenses = f.OperatingExpenses ?? 0L,
                    OperatingIncome = f.OperatingIncome ?? 0L,
                    NetIncome = f.NetIncome ?? 0L,
                    EPS = (decimal)(f.Eps ?? 0m),
                    EPSDiluted = (decimal)(f.Epsdiluted ?? 0m)
                }).ToList() ?? new List<EnhancedIncomeStatement>(),
                BalanceSheets = fmpBalance?.Select(f => new EnhancedBalanceSheet
                {
                    Date = f.Date,
                    Period = f.Period,
                    TotalAssets = f.TotalAssets ?? 0L,
                    TotalLiabilities = f.TotalLiabilities ?? 0L,
                    TotalEquity = f.TotalEquity ?? 0L,
                    CashAndEquivalents = f.CashAndCashEquivalents ?? 0L,
                    TotalCurrentAssets = f.TotalCurrentAssets ?? 0L,
                    TotalCurrentLiabilities = f.TotalCurrentLiabilities ?? 0L,
                    TotalDebt = (f.ShortTermDebt ?? 0L) + (f.LongTermDebt ?? 0L),
                    LongTermDebt = f.LongTermDebt ?? 0L
                }).ToList() ?? new List<EnhancedBalanceSheet>(),
                CashFlowStatements = fmpCashFlow?.Select(f => new EnhancedCashFlow
                {
                    Date = f.Date,
                    Period = f.Period,
                    OperatingCashFlow = f.OperatingCashFlow ?? 0L,
                    InvestingCashFlow = f.NetCashProvidedByInvestingActivities ?? 0L,
                    FinancingCashFlow = f.NetCashProvidedByFinancingActivities ?? 0L,
                    FreeCashFlow = f.FreeCashFlow ?? 0L,
                    CapitalExpenditure = f.CapitalExpenditure ?? 0L,
                    NetChangeInCash = f.NetChangeInCash ?? 0L
                }).ToList() ?? new List<EnhancedCashFlow>(),
                LastUpdated = DateTime.UtcNow
            };

            return statements;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting comprehensive financial statements for {symbol}");
            return null;
        }
    }

    /// <summary>
    /// Get comprehensive valuation analysis with multi-source fallback (FMP -> Alpha Vantage -> Yahoo Finance)
    /// </summary>
    public async Task<EnhancedValuationAnalysis> GetComprehensiveValuationAnalysisAsync(string symbol)
    {
        var normSymbol = symbol?.Trim().ToUpperInvariant() ?? string.Empty;
        if (_valuationCache.TryGetValue(normSymbol, out var cachedVal) && cachedVal.ExpiresAt > DateTime.UtcNow)
            return cachedVal.Data;

        try
        {
            // Phase 1: Primary sources only (FMP/Achest; removed unused fmpProfileTask)
            var fmpQuoteTask = TryFetchAsync(() => _fmpService.GetQuoteAsync(normSymbol), "FMP.Quote", normSymbol);
            var fmpMetricsTask = TryFetchAsync(() => _fmpService.GetKeyMetricsAsync(normSymbol, 1), "FMP.Metrics", normSymbol);
            var fmpRatiosTask = TryFetchAsync(() => _fmpService.GetFinancialRatiosAsync(normSymbol, 1), "FMP.Ratios", normSymbol);
            var fairValueTask = TryFetchAsync(() => _achestService.GetFairValueAsync(normSymbol), "Achest.FairValue", normSymbol);
            var priceTargetTask = TryFetchAsync(() => _achestService.GetPriceTargetAsync(normSymbol), "Achest.PriceTarget", normSymbol);

            await Task.WhenAll(fmpQuoteTask, fmpMetricsTask, fmpRatiosTask, fairValueTask, priceTargetTask);

            var analystFairValue = await fairValueTask;
            var analystTarget = await priceTargetTask;
            var quote = await fmpQuoteTask;
            var metrics = (await fmpMetricsTask)?.FirstOrDefault();
            var ratios = (await fmpRatiosTask)?.FirstOrDefault();

            AlphaVantageCompanyOverview? alphaVantageOverview = null;
            YFinanceFundamentals? yfinance = null;
            if (quote == null || metrics == null || ratios == null || (quote.Price <= 0))
            {
                var alphaVantageTask = TryFetchAsync(() => _alphaVantageService.GetCompanyOverviewAsync(normSymbol), "AlphaVantage", normSymbol);
                var yfinanceTask = TryFetchAsync(() => _yfinanceService.GetFundamentalsAsync(normSymbol), "YFinance", normSymbol);
                await Task.WhenAll(alphaVantageTask, yfinanceTask);
                alphaVantageOverview = await alphaVantageTask;
                yfinance = await yfinanceTask;
            }

            _logger.LogInformation($"Valuation data sources for {symbol} - FMP Quote: {quote != null}, FMP Metrics: {metrics != null}, FMP Ratios: {ratios != null}, AlphaVantage: {alphaVantageOverview != null}, YFinance: {yfinance != null}");


            // Calculate valuation metrics using FMP -> Alpha Vantage -> Yahoo Finance fallback
            var analysis = new EnhancedValuationAnalysis
            {
                Symbol = symbol,
                CurrentPrice = quote?.Price ?? (yfinance?.CurrentPrice ?? 0m),
                MarketCap = quote?.MarketCap ?? 0m,
                SharesOutstanding = quote?.SharesOutstanding ?? 0L,

                // Price multiples with fallbacks
                PERatio = (ratios?.PriceEarningsRatio ?? 0m) > 0 ? ratios.PriceEarningsRatio : (ParseDecimal(alphaVantageOverview?.PERatio) > 0 ? ParseDecimal(alphaVantageOverview?.PERatio) : (yfinance?.TrailingPE ?? 0m)),
                PriceToBook = (ratios?.PriceToBookRatio ?? 0m) > 0 ? ratios.PriceToBookRatio : (ParseDecimal(alphaVantageOverview?.PriceToBookRatio) > 0 ? ParseDecimal(alphaVantageOverview?.PriceToBookRatio) : (yfinance?.PriceToBook ?? 0m)),
                PriceToSales = (ratios?.PriceToSalesRatio ?? 0m) > 0 ? ratios.PriceToSalesRatio : (ParseDecimal(alphaVantageOverview?.PriceToSalesRatioTTM) > 0 ? ParseDecimal(alphaVantageOverview?.PriceToSalesRatioTTM) : (yfinance?.PriceToSalesTrailing12Months ?? 0m)),
                EVToEBITDA = (metrics?.EnterpriseValueOverEBITDA ?? 0m) > 0 ? metrics.EnterpriseValueOverEBITDA.Value : (ParseDecimal(alphaVantageOverview?.EVToEBITDA) > 0 ? ParseDecimal(alphaVantageOverview?.EVToEBITDA) : 0m),
                EVToRevenue = (metrics?.EvToSales ?? 0m) > 0 ? metrics.EvToSales.Value : (ParseDecimal(alphaVantageOverview?.EVToRevenue) > 0 ? ParseDecimal(alphaVantageOverview?.EVToRevenue) : 0m),

                // Growth metrics
                EPS = quote?.Eps ?? (ParseDecimal(alphaVantageOverview?.EPS) > 0 ? ParseDecimal(alphaVantageOverview?.EPS) : 0m),
                EPSGrowth = ParseDecimal(alphaVantageOverview?.QuarterlyEarningsGrowthYOY) > 0 ? ParseDecimal(alphaVantageOverview?.QuarterlyEarningsGrowthYOY) : (yfinance?.EarningsGrowth ?? 0m),
                RevenueGrowth = ParseDecimal(alphaVantageOverview?.QuarterlyRevenueGrowthYOY) > 0 ? ParseDecimal(alphaVantageOverview?.QuarterlyRevenueGrowthYOY) : (yfinance?.RevenueGrowth ?? 0m),

                // Profitability with fallbacks
                ROE = (ratios?.ReturnOnEquity ?? 0m) > 0 ? ratios.ReturnOnEquity : (ParseDecimal(alphaVantageOverview?.ReturnOnEquityTTM) > 0 ? ParseDecimal(alphaVantageOverview?.ReturnOnEquityTTM) : (yfinance?.ReturnOnEquity ?? 0m)),
                ROA = (ratios?.ReturnOnAssets ?? 0m) > 0 ? ratios.ReturnOnAssets : (ParseDecimal(alphaVantageOverview?.ReturnOnAssetsTTM) > 0 ? ParseDecimal(alphaVantageOverview?.ReturnOnAssetsTTM) : 0m),
                ProfitMargin = (ratios?.NetProfitMargin ?? 0m) > 0 ? ratios.NetProfitMargin : (ParseDecimal(alphaVantageOverview?.ProfitMargin) > 0 ? ParseDecimal(alphaVantageOverview?.ProfitMargin) : 0m),
                OperatingMargin = (ratios?.OperatingMargin ?? 0m) > 0 ? ratios.OperatingMargin : (ParseDecimal(alphaVantageOverview?.OperatingMarginTTM) > 0 ? ParseDecimal(alphaVantageOverview?.OperatingMarginTTM) : 0m),

                // Financial health with fallbacks
                DebtToEquity = (metrics?.DebtToEquity ?? 0m) > 0 ? metrics.DebtToEquity.Value : (ratios?.DebtEquityRatio ?? 0m),
                CurrentRatio = (metrics?.CurrentRatio ?? 0m) > 0 ? metrics.CurrentRatio.Value : (ratios?.CurrentRatio ?? 0m),
                InterestCoverage = (metrics?.InterestCoverage ?? 0m) > 0 ? metrics.InterestCoverage.Value : (ratios?.InterestCoverage ?? 0m),

                // Market data with fallbacks
                FiftyTwoWeekHigh = quote?.YearHigh ?? (ParseDecimal(alphaVantageOverview?.FiftyTwoWeekHigh) > 0 ? ParseDecimal(alphaVantageOverview?.FiftyTwoWeekHigh) : (yfinance?.FiftyTwoWeekHigh ?? 0m)),
                FiftyTwoWeekLow = quote?.YearLow ?? (ParseDecimal(alphaVantageOverview?.FiftyTwoWeekLow) > 0 ? ParseDecimal(alphaVantageOverview?.FiftyTwoWeekLow) : (yfinance?.FiftyTwoWeekLow ?? 0m)),
                Beta = (ParseDecimal(alphaVantageOverview?.Beta) > 0 ? ParseDecimal(alphaVantageOverview?.Beta) : (yfinance?.Beta ?? 0m)),

                // Analyst estimates (real consensus target from achest; synthetics removed)
                AnalystTargetPrice = (decimal)(analystTarget?.TargetMean ?? analystTarget?.TargetMedian ?? 0),
                DividendYield = metrics?.DividendYield ?? ratios?.DividendYield ?? 0m,

                AnalysisDate = DateTime.UtcNow
            };

            // Calculate additional metrics (guard against CurrentPrice == 0 DivideByZero)
            analysis.UpsidePotential = analysis.AnalystTargetPrice > 0 && analysis.CurrentPrice > 0 ?
                ((analysis.AnalystTargetPrice - analysis.CurrentPrice) / analysis.CurrentPrice) * 100 : 0;

            analysis.DistanceFrom52WeekHigh = analysis.FiftyTwoWeekHigh > 0 ?
                ((analysis.CurrentPrice - analysis.FiftyTwoWeekHigh) / analysis.FiftyTwoWeekHigh) * 100 : 0;

            // Calculate intrinsic value and fair value
            analysis.IntrinsicValue = metrics?.GrahamNumber ?? 0.0m; // Graham Number as intrinsic value

            // Calculate fair value using multiple methods
            decimal fairValue = 0.0m;
            var currentPrice = analysis.CurrentPrice;

            // Method 0 (preferred): analyst-computed fair value from achest (Eulerpool model).
            if (analystFairValue?.FairValue is double analystFv && analystFv > 0)
            {
                fairValue = (decimal)analystFv;
                analysis.IntrinsicValue = fairValue;
                _logger.LogInformation($"Using achest analyst fair value for {symbol}: ${fairValue:F2} (upside {analystFairValue.Upside}%)");
            }
            // Method 1: Use Graham Number only if it's reasonable (within 3x of current price)
            else if (metrics?.GrahamNumber.HasValue == true && 
                metrics.GrahamNumber.Value > 0 &&
                metrics.GrahamNumber.Value > currentPrice * 0.3m &&
                metrics.GrahamNumber.Value < currentPrice * 3.0m)
            {
                fairValue = metrics.GrahamNumber.Value;
                _logger.LogInformation($"Using Graham Number as fair value for {symbol}: ${fairValue:F2}");
            }
            // Method 2: Growth-adjusted valuation for high-growth stocks
            else if (analysis.RevenueGrowth > 0.15m && analysis.PriceToSales > 0 && quote?.Eps != null)
            {
                // For growth stocks, use revenue multiple approach
                var targetPS = 8m + (analysis.RevenueGrowth * 30m); // Growth-adjusted P/S
                var revenuePerShare = currentPrice / analysis.PriceToSales;
                fairValue = revenuePerShare * targetPS;
                _logger.LogInformation($"Calculated fair value for growth stock {symbol} using P/S method: ${fairValue:F2}");
            }
            // Method 3: Calculate using industry average P/E ratios if we have EPS
            else if (analysis.PERatio > 0 && quote?.Eps > 0)
            {
                // Use a conservative industry average P/E ratio (around 15-20 for tech)
                var industryAvgPE = symbol.Contains("AAPL") || symbol.Contains("MSFT") || symbol.Contains("NVDA") ? 25.0m : 15.0m;
                fairValue = industryAvgPE * quote.Eps;
                _logger.LogInformation($"Calculated fair value for {symbol} using industry average P/E ({industryAvgPE}): ${fairValue:F2}");
            }
            // Method 3: Use current P/E ratio if available
            else if (ratios?.PriceEarningsRatio > 0 && quote?.Eps > 0)
            {
                fairValue = ratios.PriceEarningsRatio * quote.Eps;
                _logger.LogInformation($"Calculated fair value for {symbol} using current P/E ratio: ${fairValue:F2}");
            }

            analysis.FairValue = fairValue;

            // Generate recommendation based on current price vs fair value
            if (analysis.FairValue > 0)
            {
                var premium = (analysis.CurrentPrice - analysis.FairValue) / analysis.FairValue;
                if (premium < -0.2m) // More than 20% undervalued
                {
                    analysis.Recommendation = "STRONG BUY";
                    analysis.Reasoning = $"Stock is {Math.Abs(premium):P1} undervalued based on fair value of ${analysis.FairValue:F2}";
                }
                else if (premium < -0.1m) // 10-20% undervalued
                {
                    analysis.Recommendation = "BUY";
                    analysis.Reasoning = $"Stock is {Math.Abs(premium):P1} undervalued based on fair value of ${analysis.FairValue:F2}";
                }
                else if (premium < 0.1m) // Within 10% of fair value
                {
                    analysis.Recommendation = "HOLD";
                    analysis.Reasoning = $"Stock is fairly valued at ${analysis.FairValue:F2}";
                }
                else if (premium < 0.2m) // 10-20% overvalued
                {
                    analysis.Recommendation = "SELL";
                    analysis.Reasoning = $"Stock is {premium:P1} overvalued based on fair value of ${analysis.FairValue:F2}";
                }
                else // More than 20% overvalued
                {
                    analysis.Recommendation = "STRONG SELL";
                    analysis.Reasoning = $"Stock is {premium:P1} overvalued based on fair value of ${analysis.FairValue:F2}";
                }
            }
            else
            {
                analysis.Recommendation = "HOLD";
                analysis.Reasoning = "Unable to determine fair value for recommendation";
            }

            // Generate AI analysis
            analysis.AIAnalysis = await GenerateValuationAIAnalysisAsync(analysis);

            // Set metric objects for API response
            analysis.ValuationMetrics = new
            {
                peRatio = Math.Round(analysis.PERatio, 2),
                priceToBook = Math.Round(analysis.PriceToBook, 2),
                priceToSales = Math.Round(analysis.PriceToSales, 2),
                evToEbitda = Math.Round(analysis.EVToEBITDA, 2),
                evToRevenue = Math.Round(analysis.EVToRevenue, 2)
            };

            analysis.GrowthMetrics = new
            {
                epsGrowth = Math.Round(analysis.EPSGrowth, 2),
                revenueGrowth = Math.Round(analysis.RevenueGrowth, 2)
            };

            analysis.ProfitabilityMetrics = new
            {
                roe = Math.Round(analysis.ROE, 2),
                roa = Math.Round(analysis.ROA, 2),
                profitMargin = Math.Round(analysis.ProfitMargin, 2),
                operatingMargin = Math.Round(analysis.OperatingMargin, 2)
            };

            analysis.FinancialHealthMetrics = new
            {
                debtToEquity = Math.Round(analysis.DebtToEquity, 2),
                currentRatio = Math.Round(analysis.CurrentRatio, 2),
                interestCoverage = Math.Round(analysis.InterestCoverage, 2)
            };

            _valuationCache[normSymbol] = (DateTime.UtcNow.Add(FundamentalCacheTtl), analysis);
            TrimCache(_valuationCache);
            return analysis;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting comprehensive valuation analysis for {symbol}");
            return null;
        }
    }

    /// <summary>
    /// Get comprehensive technical analysis indicators
    /// </summary>
    public async Task<EnhancedTechnicalAnalysis> GetComprehensiveTechnicalAnalysisAsync(string symbol)
    {
        try
        {
            // Get technical indicators from Alpha Vantage
            var smaTask = _alphaVantageService.GetSMAAsync(symbol, 20);
            var emaTask = _alphaVantageService.GetEMAAsync(symbol, 20);
            var rsiTask = _alphaVantageService.GetRSIAsync(symbol, 14);
            var macdTask = _alphaVantageService.GetMACDAsync(symbol);
            var bbandsTask = _alphaVantageService.GetBollingerBandsAsync(symbol);
            var stochTask = _alphaVantageService.GetStochasticAsync(symbol);

            // Get current quote for price data
            var quoteTask = _fmpService.GetQuoteAsync(symbol);

            await Task.WhenAll(smaTask, emaTask, rsiTask, macdTask, bbandsTask, stochTask, quoteTask);

            var sma = await smaTask;
            var ema = await emaTask;
            var rsi = await rsiTask;
            var macd = await macdTask;
            var bbands = await bbandsTask;
            var stoch = await stochTask;
            var quote = await quoteTask;

            if (quote == null)
            {
                return null;
            }

            var analysis = new EnhancedTechnicalAnalysis
            {
                Symbol = symbol,
                CurrentPrice = quote.Price,
                PreviousClose = quote.PreviousClose,
                DayChange = quote.Change,
                DayChangePercent = quote.ChangesPercentage,

                // Moving averages
                SMA20 = (decimal)(sma == null || !sma.Any() ? 0 : GetLatestValue(sma, "SMA")),
                EMA20 = (decimal)(ema == null || !ema.Any() ? 0 : GetLatestValue(ema, "EMA")),

                // Momentum indicators
                RSI14 = (decimal)(rsi == null || !rsi.Any() ? 0 : GetLatestValue(rsi, "RSI")),

                // MACD
                MACD = (decimal)(macd == null || !macd.Any() ? 0 : GetLatestValue(macd, "MACD")),
                MACDSignalValue = (decimal)(macd == null || !macd.Any() ? 0 : GetLatestValue(macd, "MACD_Signal")),
                MACDHist = (decimal)(macd == null || !macd.Any() ? 0 : GetLatestValue(macd, "MACD_Hist")),

                // Bollinger Bands
                BBUpper = (decimal)(bbands == null || !bbands.Any() ? 0 : GetLatestValue(bbands, "Real Upper Band")),
                BBLower = (decimal)(bbands == null || !bbands.Any() ? 0 : GetLatestValue(bbands, "Real Lower Band")),
                BBMiddle = (decimal)(bbands == null || !bbands.Any() ? 0 : GetLatestValue(bbands, "Real Middle Band")),

                // Stochastic
                StochK = (decimal)(stoch == null || !stoch.Any() ? 0 : GetLatestValue(stoch, "SlowK")),
                StochD = (decimal)(stoch == null || !stoch.Any() ? 0 : GetLatestValue(stoch, "SlowD")),

                // Volume and volatility
                Volume = quote.Volume,
                AverageVolume = quote.AvgVolume,
                FiftyTwoWeekHigh = quote.YearHigh,
                FiftyTwoWeekLow = quote.YearLow,

                // Required signal properties (will be populated by CalculateTechnicalSignals)
                RSISignal = string.Empty,
                MACDSignal = string.Empty,
                BollingerSignal = string.Empty,
                StochasticSignal = string.Empty,
                MovingAverageSignal = string.Empty,

                AnalysisDate = DateTime.UtcNow
            };

            // Calculate technical signals
            analysis = CalculateTechnicalSignals(analysis);

            return analysis;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting comprehensive technical analysis for {symbol}");
            return null;
        }
    }

    /// <summary>
    /// Get analyst recommendations and estimates
    /// </summary>
    public async Task<EnhancedAnalystAnalysis> GetComprehensiveAnalystAnalysisAsync(string symbol)
    {
        try
        {
            _logger.LogInformation($"Generating comprehensive quantitative analyst analysis for {symbol}");

            // Get comprehensive data from multiple sources to create our own "analyst" score
            var overviewTask = GetComprehensiveCompanyOverviewAsync(symbol);
            var valuationTask = GetComprehensiveValuationAnalysisAsync(symbol);
            var financialsTask = GetComprehensiveFinancialStatementsAsync(symbol);
            var estimatesTask = _fmpService.GetAnalystEstimatesAsync(symbol, 4);
            // Real analyst consensus / price targets / grades from achest.
            var consensusTask = _achestService.GetAnalystConsensusAsync(symbol);
            var targetTask = _achestService.GetPriceTargetAsync(symbol);
            var gradesTask = _achestService.GetAnalystGradesAsync(symbol, 25);

            await Task.WhenAll(overviewTask, valuationTask, financialsTask, estimatesTask, consensusTask, targetTask, gradesTask);

            var overview = await overviewTask;
            var valuation = await valuationTask;
            var financials = await financialsTask;
            var estimates = await estimatesTask;
            var consensus = await consensusTask;
            var priceTarget = await targetTask;
            var grades = await gradesTask;

            if (overview == null || valuation == null)
            {
                _logger.LogWarning($"Insufficient data for analyst analysis of {symbol}. Generating fallback analysis.");
                
                // Return basic analysis with limited data
                return new EnhancedAnalystAnalysis
                {
                    Symbol = symbol,
                    ConsensusRating = "Hold - Insufficient Data",
                    AverageTargetPrice = 0,
                    HighTargetPrice = 0,
                    LowTargetPrice = 0,
                    NumberOfAnalysts = 0,
                    BuyRatings = 0,
                    HoldRatings = 1,
                    SellRatings = 0,
                    AnalystTargetPrice = 0,
                    AnalystRatingStrongBuy = 0,
                    AnalystRatingBuy = 0,
                    AnalystRatingHold = 1,
                    AnalystRatingSell = 0,
                    AnalystRatingStrongSell = 0,
                    NumberOfAnalystOpinions = 1,
                    Estimates = new
                    {
                        error = "Insufficient data available. FMP API may have reached rate limit.",
                        suggestion = "Try again later or check your API keys.",
                        dataAvailable = new { overview = overview != null, valuation = valuation != null }
                    },
                    Upgrades = 0,
                    Downgrades = 0,
                    LatestEstimates = null,
                    AllEstimates = null,
                    AnalysisDate = DateTime.UtcNow
                };
            }

            // Calculate quantitative score (0-100) based on multiple factors
            var scores = CalculateQuantitativeScores(overview, valuation, financials);

            // Calculate target price using multiple valuation methods (fallback)
            var targetPrices = CalculateTargetPrices(overview, valuation, financials, estimates);

            int totalScore = scores.TotalScore;

            // ── Prefer REAL analyst data from achest when available ────────
            bool hasRealAnalysts = consensus != null && consensus.TotalAnalysts > 0;
            string consensusRating;
            decimal averageTarget, highTarget, lowTarget;
            int numberAnalysts;
            int buyRatings, holdRatings, sellRatings;
            int sb, b, h, s, ss;
            int upgrades, downgrades;

            if (hasRealAnalysts)
            {
                sb = consensus!.StrongBuy;
                b = consensus.Buy;
                h = consensus.Hold;
                s = consensus.Sell;
                ss = consensus.StrongSell;
                numberAnalysts = consensus.TotalAnalysts;

                // Weighted consensus score: strongBuy=5 … strongSell=1, normalised to 0-100.
                var weighted = (sb * 5.0 + b * 4.0 + h * 3.0 + s * 2.0 + ss * 1.0) / numberAnalysts;
                totalScore = (int)Math.Round((weighted - 1.0) / 4.0 * 100.0);

                var mean = consensus.TargetMean ?? priceTarget?.TargetMean;
                averageTarget = (decimal)(mean ?? 0);
                highTarget = (decimal)(consensus.TargetHigh ?? priceTarget?.TargetHigh ?? 0);
                lowTarget = (decimal)(consensus.TargetLow ?? priceTarget?.TargetLow ?? 0);
                buyRatings = sb + b;
                holdRatings = h;
                sellRatings = s + ss;

                consensusRating = weighted >= 4.5 ? "Strong Buy"
                    : weighted >= 3.5 ? "Buy"
                    : weighted >= 2.5 ? "Hold"
                    : weighted >= 1.5 ? "Sell"
                    : "Strong Sell";

                upgrades = grades.Count(g => string.Equals(g.Action, "upgrade", StringComparison.OrdinalIgnoreCase) || string.Equals(g.Action, "up", StringComparison.OrdinalIgnoreCase));
                downgrades = grades.Count(g => string.Equals(g.Action, "downgrade", StringComparison.OrdinalIgnoreCase) || string.Equals(g.Action, "down", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                // Fallback: derive from the quantitative model.
                consensusRating = totalScore >= 80 ? "Strong Buy"
                    : totalScore >= 65 ? "Buy"
                    : totalScore >= 45 ? "Hold"
                    : totalScore >= 30 ? "Sell"
                    : "Strong Sell";

                var ratings = ConvertScoreToRatings(totalScore);
                sb = ratings.StrongBuy; b = ratings.Buy; h = ratings.Hold; s = ratings.Sell; ss = ratings.StrongSell;
                averageTarget = targetPrices.Average;
                highTarget = targetPrices.High;
                lowTarget = targetPrices.Low;
                numberAnalysts = 10;
                buyRatings = ratings.Buy;
                holdRatings = ratings.Hold;
                sellRatings = ratings.Sell;
                upgrades = totalScore > 60 ? 1 : 0;
                downgrades = totalScore < 40 ? 1 : 0;
            }

            // Generate AI-powered detailed analysis
            var aiAnalysis = await GenerateQuantitativeAnalystReportAsync(symbol, overview, valuation, financials, scores, targetPrices);

            var analysis = new EnhancedAnalystAnalysis
            {
                Symbol = symbol,
                ConsensusRating = consensusRating,
                AverageTargetPrice = averageTarget,
                HighTargetPrice = highTarget,
                LowTargetPrice = lowTarget,
                NumberOfAnalysts = numberAnalysts,
                BuyRatings = buyRatings,
                HoldRatings = holdRatings,
                SellRatings = sellRatings,
                AnalystTargetPrice = averageTarget,
                AnalystRatingStrongBuy = sb,
                AnalystRatingBuy = b,
                AnalystRatingHold = h,
                AnalystRatingSell = s,
                AnalystRatingStrongSell = ss,
                NumberOfAnalystOpinions = numberAnalysts,
                Estimates = new
                {
                    source = hasRealAnalysts ? "achest:eulerpool-analysts" : "quantitative-model",
                    consensusPeriod = consensus?.Period,
                    priceTarget = priceTarget,
                    quantitativeScore = totalScore,
                    valuationScore = scores.ValuationScore,
                    profitabilityScore = scores.ProfitabilityScore,
                    growthScore = scores.GrowthScore,
                    financialHealthScore = scores.FinancialHealthScore,
                    momentumScore = scores.MomentumScore,
                    aiAnalysis = aiAnalysis,
                    methodology = hasRealAnalysts
                        ? "Real analyst consensus (buy/hold/sell) + price targets from achest (Eulerpool)"
                        : "Multi-factor quantitative model combining valuation, profitability, growth, financial health, and momentum indicators"
                },
                Upgrades = upgrades,
                Downgrades = downgrades,
                LatestEstimates = estimates?.FirstOrDefault(),
                AllEstimates = estimates,
                AnalysisDate = DateTime.UtcNow
            };

            _logger.LogInformation($"Generated analyst analysis for {symbol}: {consensusRating} (Score: {totalScore}/100, analysts: {numberAnalysts}, source: {(hasRealAnalysts ? "achest-real" : "quant-model")})");
            return analysis;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error generating analyst analysis for {symbol}");
            return null;
        }
    }

    private (int TotalScore, int ValuationScore, int ProfitabilityScore, int GrowthScore, int FinancialHealthScore, int MomentumScore) 
        CalculateQuantitativeScores(EnhancedCompanyOverview overview, EnhancedValuationAnalysis valuation, EnhancedFinancialStatements financials)
    {
        int valuationScore = 0;
        int profitabilityScore = 0;
        int growthScore = 0;
        int financialHealthScore = 0;
        int momentumScore = 0;

        // 1. Valuation Score (0-20 points) - Growth-adjusted
        bool isGrowthStock = valuation.RevenueGrowth > 0.15m || valuation.EPSGrowth > 0.15m;
        
        if (isGrowthStock)
        {
            // Growth stock valuation (more lenient on multiples)
            if (valuation.PERatio > 0 && valuation.PERatio < 40) valuationScore += 5;
            else if (valuation.PERatio >= 40 && valuation.PERatio < 60) valuationScore += 3;
            else if (valuation.PERatio >= 60 && valuation.PERatio < 80) valuationScore += 1;
            
            // P/S more important for growth stocks
            if (valuation.PriceToSales > 0 && valuation.PriceToSales < 10) valuationScore += 6;
            else if (valuation.PriceToSales >= 10 && valuation.PriceToSales < 15) valuationScore += 4;
            else if (valuation.PriceToSales >= 15 && valuation.PriceToSales < 20) valuationScore += 2;
            
            // PEG ratio is key for growth
            decimal peg = valuation.PERatio > 0 && valuation.EPSGrowth > 0 ? valuation.PERatio / (valuation.EPSGrowth * 100) : 0;
            if (peg > 0 && peg < 1.0m) valuationScore += 6;
            else if (peg >= 1.0m && peg < 2.0m) valuationScore += 4;
            else if (peg >= 2.0m && peg < 3.0m) valuationScore += 2;
            
            // Fair value check (more lenient for growth)
            if (valuation.CurrentPrice > 0 && valuation.FairValue > 0)
            {
                decimal priceToFairValue = valuation.CurrentPrice / valuation.FairValue;
                if (priceToFairValue < 1.3m) valuationScore += 3;
                else if (priceToFairValue < 1.5m) valuationScore += 1;
            }
        }
        else
        {
            // Value stock valuation (stricter on multiples)
            if (valuation.PERatio > 0 && valuation.PERatio < 15) valuationScore += 7;
            else if (valuation.PERatio >= 15 && valuation.PERatio < 25) valuationScore += 4;
            else if (valuation.PERatio >= 25 && valuation.PERatio < 35) valuationScore += 2;
            
            if (valuation.PriceToBook > 0 && valuation.PriceToBook < 3) valuationScore += 4;
            else if (valuation.PriceToBook >= 3 && valuation.PriceToBook < 5) valuationScore += 2;
            
            if (valuation.PriceToSales > 0 && valuation.PriceToSales < 2) valuationScore += 4;
            else if (valuation.PriceToSales >= 2 && valuation.PriceToSales < 4) valuationScore += 2;
            
            if (valuation.CurrentPrice > 0 && valuation.FairValue > 0 && valuation.CurrentPrice < valuation.FairValue) valuationScore += 5;
        }

        // 2. Profitability Score (0-20 points)
        if (valuation.ProfitMargin > 0.20m) profitabilityScore += 7;
        else if (valuation.ProfitMargin > 0.10m) profitabilityScore += 4;
        else if (valuation.ProfitMargin > 0.05m) profitabilityScore += 2;
        
        if (valuation.ROE > 0.20m) profitabilityScore += 7;
        else if (valuation.ROE > 0.15m) profitabilityScore += 4;
        else if (valuation.ROE > 0.10m) profitabilityScore += 2;
        
        if (valuation.OperatingMargin > 0.15m) profitabilityScore += 6;
        else if (valuation.OperatingMargin > 0.10m) profitabilityScore += 3;

        // 3. Growth Score (0-20 points)
        if (valuation.RevenueGrowth > 0.20m) growthScore += 10;
        else if (valuation.RevenueGrowth > 0.10m) growthScore += 6;
        else if (valuation.RevenueGrowth > 0.05m) growthScore += 3;
        
        if (valuation.EPSGrowth > 0.15m) growthScore += 10;
        else if (valuation.EPSGrowth > 0.10m) growthScore += 6;
        else if (valuation.EPSGrowth > 0.05m) growthScore += 3;

        // 4. Financial Health Score (0-20 points)
        if (valuation.DebtToEquity >= 0 && valuation.DebtToEquity < 0.5m) financialHealthScore += 7;
        else if (valuation.DebtToEquity < 1.0m) financialHealthScore += 4;
        else if (valuation.DebtToEquity < 2.0m) financialHealthScore += 2;
        
        if (valuation.CurrentRatio > 2.0m) financialHealthScore += 7;
        else if (valuation.CurrentRatio > 1.5m) financialHealthScore += 4;
        else if (valuation.CurrentRatio > 1.0m) financialHealthScore += 2;
        
        if (valuation.InterestCoverage > 5.0m) financialHealthScore += 6;
        else if (valuation.InterestCoverage > 3.0m) financialHealthScore += 3;

        // 5. Momentum Score (0-20 points)
        if (valuation.CurrentPrice > 0 && valuation.FiftyTwoWeekLow > 0)
        {
            var pricePosition = (valuation.CurrentPrice - valuation.FiftyTwoWeekLow) / (valuation.FiftyTwoWeekHigh - valuation.FiftyTwoWeekLow);
            if (pricePosition > 0.7m && pricePosition < 0.85m) momentumScore += 10; // Sweet spot
            else if (pricePosition > 0.5m && pricePosition < 0.7m) momentumScore += 7;
            else if (pricePosition > 0.3m && pricePosition < 0.5m) momentumScore += 5;
            else if (pricePosition < 0.3m) momentumScore += 8; // Near lows, potential bounce
        }
        
        if (overview.QuarterlyRevenueGrowthYOY > 0) momentumScore += 5;
        if (overview.QuarterlyEarningsGrowthYOY > 0) momentumScore += 5;

        int totalScore = valuationScore + profitabilityScore + growthScore + financialHealthScore + momentumScore;
        
        return (totalScore, valuationScore, profitabilityScore, growthScore, financialHealthScore, momentumScore);
    }

    private (decimal Low, decimal Average, decimal High) CalculateTargetPrices(
        EnhancedCompanyOverview overview, EnhancedValuationAnalysis valuation, 
        EnhancedFinancialStatements financials, List<FMPAnalystEstimates> estimates)
    {
        var targetPrices = new List<decimal>();
        decimal currentPrice = valuation.CurrentPrice;
        
        // Method 1: PE-based target (using sector-appropriate PE)
        if (valuation.EPS > 0)
        {
            // Use higher PE multiples for growth stocks
            var avgPE = valuation.RevenueGrowth > 0.20m ? 30m : 
                       valuation.RevenueGrowth > 0.15m ? 25m : 20m;
            var peTarget = avgPE * valuation.EPS;
            if (peTarget > currentPrice * 0.5m && peTarget < currentPrice * 2.0m) // Sanity check
                targetPrices.Add(peTarget);
        }
        
        // Method 2: PEG-based target (for growth stocks)
        if (valuation.EPS > 0 && valuation.EPSGrowth > 0.05m)
        {
            var fairPEG = 1.5m; // More realistic for growth stocks
            var targetPE = Math.Min(50m, fairPEG * (valuation.EPSGrowth * 100)); // Cap at 50 PE
            var pegTarget = targetPE * valuation.EPS;
            if (pegTarget > currentPrice * 0.5m && pegTarget < currentPrice * 2.5m)
                targetPrices.Add(pegTarget);
        }
        
        // Method 3: Revenue multiple (for high-growth stocks)
        if (valuation.RevenueGrowth > 0.15m && valuation.PriceToSales > 0)
        {
            // Growth-adjusted P/S multiple
            var targetPS = Math.Min(20m, 5m + (valuation.RevenueGrowth * 50m));
            var revenuePerShare = currentPrice / valuation.PriceToSales;
            var revenueTarget = revenuePerShare * targetPS;
            if (revenueTarget > currentPrice * 0.5m && revenueTarget < currentPrice * 2.0m)
                targetPrices.Add(revenueTarget);
        }
        
        // Method 4: DCF-based (simplified)
        if (financials?.CashFlowStatements?.Any() == true)
        {
            var latestFCF = financials.CashFlowStatements.OrderByDescending(c => c.Date).FirstOrDefault()?.FreeCashFlow ?? 0;
            if (latestFCF > 0 && valuation.SharesOutstanding > 0)
            {
                var fcfPerShare = latestFCF / (decimal)valuation.SharesOutstanding;
                var growthRate = Math.Max(0.05m, Math.Min(0.30m, valuation.RevenueGrowth)); // Cap between 5-30%
                var targetMultiple = 20m + (growthRate * 80m); // Growth-adjusted multiple
                var dcfTarget = fcfPerShare * targetMultiple;
                if (dcfTarget > currentPrice * 0.5m && dcfTarget < currentPrice * 2.5m)
                    targetPrices.Add(dcfTarget);
            }
        }
        
        // Method 5: Fair value from valuation analysis (only if reasonable)
        if (valuation.FairValue > 0 && 
            valuation.FairValue > currentPrice * 0.3m && 
            valuation.FairValue < currentPrice * 3.0m)
        {
            targetPrices.Add(valuation.FairValue);
        }

        // If we have valid prices, calculate statistics
        if (targetPrices.Any())
        {
            var sortedPrices = targetPrices.OrderBy(p => p).ToList();
            var avg = targetPrices.Average();
            
            // Ensure low < average < high
            var low = sortedPrices.First();
            var high = sortedPrices.Last();
            
            // Apply reasonable bounds
            low = Math.Max(low, currentPrice * 0.70m);
            high = Math.Min(high, currentPrice * 1.80m);
            avg = (low + high) / 2; // Recalculate average to be between low and high
            
            // Final sanity check
            if (low > high)
            {
                var temp = low;
                low = high;
                high = temp;
            }
            
            return (low, avg, high);
        }
        
        // Fallback: Use current price with conservative range
        return (
            currentPrice * 0.90m, 
            currentPrice * 1.05m, 
            currentPrice * 1.25m
        );
    }

    private (int StrongBuy, int Buy, int Hold, int Sell, int StrongSell) ConvertScoreToRatings(int totalScore)
    {
        // Convert 0-100 score to rating distribution
        if (totalScore >= 80)
            return (7, 2, 1, 0, 0);
        else if (totalScore >= 65)
            return (2, 6, 2, 0, 0);
        else if (totalScore >= 55)
            return (1, 4, 4, 1, 0);
        else if (totalScore >= 45)
            return (0, 2, 6, 2, 0);
        else if (totalScore >= 35)
            return (0, 1, 3, 5, 1);
        else if (totalScore >= 25)
            return (0, 0, 2, 5, 3);
        else
            return (0, 0, 1, 3, 6);
    }

    private async Task<string> GenerateQuantitativeAnalystReportAsync(
        string symbol, EnhancedCompanyOverview overview, EnhancedValuationAnalysis valuation, 
        EnhancedFinancialStatements financials, 
        (int TotalScore, int ValuationScore, int ProfitabilityScore, int GrowthScore, int FinancialHealthScore, int MomentumScore) scores,
        (decimal Low, decimal Average, decimal High) targetPrices)
    {
        try
        {
            var prompt = $@"Generate a professional quantitative analyst report for {symbol} ({overview.CompanyName}).

QUANTITATIVE SCORES (0-100 Scale):
- Overall Score: {scores.TotalScore}/100
- Valuation: {scores.ValuationScore}/20
- Profitability: {scores.ProfitabilityScore}/20
- Growth: {scores.GrowthScore}/20
- Financial Health: {scores.FinancialHealthScore}/20
- Momentum: {scores.MomentumScore}/20

KEY METRICS:
- Current Price: ${valuation.CurrentPrice:F2}
- Target Price Range: ${targetPrices.Low:F2} - ${targetPrices.High:F2}
- PE Ratio: {valuation.PERatio:F2}
- Profit Margin: {valuation.ProfitMargin:P2}
- ROE: {valuation.ROE:P2}
- Revenue Growth: {valuation.RevenueGrowth:P2}
- Debt/Equity: {valuation.DebtToEquity:F2}

Provide a 3-paragraph analysis:
1. Overall investment thesis based on the quantitative scores
2. Key strengths and weaknesses
3. Risk factors and catalysts to watch

Be concise, data-driven, and actionable.";

            var response = await GetLlmWithTimeoutAsync(prompt, provider: null, TimeSpan.FromSeconds(30));
            return string.IsNullOrWhiteSpace(response)
                ? "Quantitative analysis complete. Refer to scores above."
                : response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error generating AI analyst report for {symbol}");
            return $"Quantitative Score: {scores.TotalScore}/100. Analysis based on multi-factor scoring model.";
        }
    }

    /// <summary>
    /// Generate comprehensive fundamental analysis report
    /// </summary>
    public async Task<EnhancedFundamentalReport> GenerateComprehensiveReportAsync(string symbol)
    {
        try
        {
            // Get all analysis components in parallel
            var overviewTask = GetComprehensiveCompanyOverviewAsync(symbol);
            var statementsTask = GetComprehensiveFinancialStatementsAsync(symbol);
            var valuationTask = GetComprehensiveValuationAnalysisAsync(symbol);
            var technicalTask = GetComprehensiveTechnicalAnalysisAsync(symbol);
            var analystTask = GetComprehensiveAnalystAnalysisAsync(symbol);

            await Task.WhenAll(overviewTask, statementsTask, valuationTask, technicalTask, analystTask);

            var overview = await overviewTask;
            var statements = await statementsTask;
            var valuation = await valuationTask;
            var technical = await technicalTask;
            var analyst = await analystTask;

            var report = new EnhancedFundamentalReport
            {
                Symbol = symbol,
                CompanyOverview = overview,
                FinancialStatements = statements,
                ValuationAnalysis = valuation,
                TechnicalAnalysis = technical,
                AnalystAnalysis = analyst,
                ReportGenerated = DateTime.UtcNow,

                // Generate summary recommendations
                InvestmentRecommendation = GenerateInvestmentRecommendation(valuation, technical, analyst),
                RiskAssessment = GenerateRiskAssessment(valuation, technical),
                KeyStrengths = GenerateKeyStrengths(overview, valuation),
                KeyConcerns = GenerateKeyConcerns(valuation, technical)
            };

            return report;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error generating comprehensive report for {symbol}");
            return null;
        }
    }

    private List<EnhancedIncomeStatement> CombineIncomeStatements(
        AlphaVantageIncomeStatement alpha, List<FMPIncomeStatement> fmp)
    {
        // Implementation would combine and validate data from both sources
        // For now, return FMP data as it's more comprehensive
        return fmp?.Select(f => new EnhancedIncomeStatement
        {
            Date = f.Date,
            Period = f.Period,
            Revenue = f.Revenue ?? 0L,
            CostOfRevenue = f.CostOfRevenue ?? 0L,
            GrossProfit = f.GrossProfit ?? 0L,
            OperatingExpenses = f.OperatingExpenses ?? 0L,
            OperatingIncome = f.OperatingIncome ?? 0L,
            NetIncome = f.NetIncome ?? 0L,
            EPS = f.Eps ?? 0m,
            EPSDiluted = f.Epsdiluted ?? 0m
        }).ToList() ?? new List<EnhancedIncomeStatement>();
    }

    private List<EnhancedBalanceSheet> CombineBalanceSheets(
        AlphaVantageBalanceSheet alpha, List<FMPBalanceSheet> fmp)
    {
        // Implementation would combine and validate data from both sources
        return fmp?.Select(f => new EnhancedBalanceSheet
        {
            Date = f.Date,
            Period = f.Period,
            TotalAssets = f.TotalAssets ?? 0L,
            TotalLiabilities = f.TotalLiabilities ?? 0L,
            TotalEquity = f.TotalEquity ?? 0L,
            CashAndEquivalents = f.CashAndCashEquivalents ?? 0L,
            TotalCurrentAssets = f.TotalCurrentAssets ?? 0L,
            TotalCurrentLiabilities = f.TotalCurrentLiabilities ?? 0L,
            LongTermDebt = f.LongTermDebt ?? 0L,
            TotalDebt = f.TotalDebt ?? 0L
        }).ToList() ?? new List<EnhancedBalanceSheet>();
    }

    private List<EnhancedCashFlow> CombineCashFlowStatements(
        AlphaVantageCashFlow alpha, List<FMPCashFlow> fmp)
    {
        // Implementation would combine and validate data from both sources
        return fmp?.Select(f => new EnhancedCashFlow
        {
            Date = f.Date,
            Period = f.Period,
            OperatingCashFlow = f.NetCashProvidedByOperatingActivities ?? 0L,
            InvestingCashFlow = f.NetCashProvidedByInvestingActivities ?? 0L,
            FinancingCashFlow = f.NetCashProvidedByFinancingActivities ?? 0L,
            FreeCashFlow = f.FreeCashFlow ?? 0L,
            CapitalExpenditure = f.CapitalExpenditure ?? 0L,
            NetChangeInCash = f.NetChangeInCash ?? 0L
        }).ToList() ?? new List<EnhancedCashFlow>();
    }

    private decimal GetLatestValue(Dictionary<string, Dictionary<string, string>> data, string key = null)
    {
        if (data == null || data.Count == 0)
            return 0;

        var latestEntry = data.First();
        var indicatorKey = key ?? latestEntry.Value.Keys.First();

        if (latestEntry.Value.TryGetValue(indicatorKey, out var valueStr) &&
            decimal.TryParse(valueStr, out var value))
        {
            return value;
        }

        return 0;
    }

    private double GetLatestValue(List<AlphaVantageTechnicalData> data, string key)
    {
        if (data == null || !data.Any()) return 0;

        var latest = data.First();
        if (latest.Indicators.TryGetValue(key, out var value))
        {
            return (double)(decimal)value;
        }
        return 0;
    }

    private EnhancedTechnicalAnalysis CalculateTechnicalSignals(EnhancedTechnicalAnalysis analysis)
    {
        // RSI signals
        if (analysis.RSI14 > 70)
            analysis.RSISignal = "Overbought";
        else if (analysis.RSI14 < 30)
            analysis.RSISignal = "Oversold";
        else
            analysis.RSISignal = "Neutral";

        // MACD signals
        if (analysis.MACD > analysis.MACDSignalValue && analysis.MACDHist > 0)
            analysis.MACDSignal = "Bullish";
        else if (analysis.MACD < analysis.MACDSignalValue && analysis.MACDHist < 0)
            analysis.MACDSignal = "Bearish";
        else
            analysis.MACDSignal = "Neutral";

        // Bollinger Band signals
        if (analysis.CurrentPrice > analysis.BBUpper)
            analysis.BollingerSignal = "Above Upper Band";
        else if (analysis.CurrentPrice < analysis.BBLower)
            analysis.BollingerSignal = "Below Lower Band";
        else
            analysis.BollingerSignal = "Within Bands";

        // Stochastic signals
        if (analysis.StochK > 80 && analysis.StochD > 80)
            analysis.StochasticSignal = "Overbought";
        else if (analysis.StochK < 20 && analysis.StochD < 20)
            analysis.StochasticSignal = "Oversold";
        else
            analysis.StochasticSignal = "Neutral";

        // Moving average signals
        if (analysis.CurrentPrice > analysis.SMA20 && analysis.CurrentPrice > analysis.EMA20)
            analysis.MovingAverageSignal = "Above MAs";
        else if (analysis.CurrentPrice < analysis.SMA20 && analysis.CurrentPrice < analysis.EMA20)
            analysis.MovingAverageSignal = "Below MAs";
        else
            analysis.MovingAverageSignal = "Mixed";

        return analysis;
    }

    private string GenerateInvestmentRecommendation(
        EnhancedValuationAnalysis valuation,
        EnhancedTechnicalAnalysis technical,
        EnhancedAnalystAnalysis analyst)
    {
        var score = 0;

        // Valuation scoring
        if (valuation?.PERatio > 0 && valuation.PERatio < 20) score += 2;
        if (valuation?.PriceToBook > 0 && valuation.PriceToBook < 3) score += 1;
        if (valuation?.ROE > 0.15m) score += 2;
        if (valuation?.DebtToEquity < 1) score += 1;
        if (valuation?.UpsidePotential > 20) score += 1;

        // Technical scoring
        if (technical?.RSISignal == "Oversold") score += 1;
        if (technical?.MACDSignal == "Bullish") score += 1;
        if (technical?.MovingAverageSignal == "Above MAs") score += 1;

        // Analyst scoring
        if (analyst?.AnalystTargetPrice > 0 &&
            analyst.AnalystTargetPrice > (valuation?.CurrentPrice ?? 0) * 1.1m) score += 1;

        if (score >= 6) return "Strong Buy";
        if (score >= 4) return "Buy";
        if (score >= 2) return "Hold";
        return "Sell";
    }

    private string GenerateRiskAssessment(
        EnhancedValuationAnalysis valuation,
        EnhancedTechnicalAnalysis technical)
    {
        var risks = new List<string>();

        if (valuation?.DebtToEquity > 2) risks.Add("High leverage");
        if (valuation?.Beta > 1.5m) risks.Add("High volatility");
        if (valuation?.CurrentRatio < 1) risks.Add("Liquidity concerns");
        if (technical?.DistanceFrom52WeekHigh < -20) risks.Add("Near 52-week low");

        return risks.Count > 0 ? string.Join(", ", risks) : "Moderate risk";
    }

    private List<string> GenerateKeyStrengths(
        EnhancedCompanyOverview overview,
        EnhancedValuationAnalysis valuation)
    {
        var strengths = new List<string>();

        if (valuation?.ROE > 0.15m) strengths.Add("Strong profitability");
        if (valuation?.ProfitMargin > 0.1m) strengths.Add("Healthy margins");
        if (overview?.MarketCap > 10000000000) strengths.Add("Large market cap");
        if (valuation?.DividendYield > 0.02m) strengths.Add("Dividend payer");

        return strengths;
    }

    private List<string> GenerateKeyConcerns(
        EnhancedValuationAnalysis valuation,
        EnhancedTechnicalAnalysis technical)
    {
        var concerns = new List<string>();

        if (valuation?.PERatio > 30) concerns.Add("High valuation");
        if (valuation?.DebtToEquity > 2) concerns.Add("High debt levels");
        if (technical?.RSISignal == "Overbought") concerns.Add("Overbought technically");

        return concerns;
    }


    private async Task<string> GenerateValuationAIAnalysisAsync(EnhancedValuationAnalysis analysis)
    {
        var prompt = $@"You are a professional financial analyst specializing in equity valuation. Provide a comprehensive valuation analysis for {analysis.Symbol} in 4-5 well-structured paragraphs.

STOCK: {analysis.Symbol}
CURRENT PRICE: ${analysis.CurrentPrice:F2}
FAIR VALUE: ${analysis.FairValue:F2}
INTRINSIC VALUE: ${analysis.IntrinsicValue:F2}
RECOMMENDATION: {analysis.Recommendation}

VALUATION MULTIPLES:
P/E: {analysis.PERatio:F2}, Forward P/E: {analysis.ForwardPE:F2}, PEG: {analysis.PEGRatio:F2}
P/B: {analysis.PriceToBook:F2}, P/TangibleBook: {analysis.PriceToTangibleBook:F2}
P/S: {analysis.PriceToSales:F2}, P/FCF: {analysis.PriceToFreeCashFlow:F2}
EV/EBITDA: {analysis.EVToEBITDA:F2}, EV/Revenue: {analysis.EVToRevenue:F2}, EV/FCF: {analysis.EVToFCF:F2}

GROWTH: EPS Growth {analysis.EPSGrowth:P2}, Revenue Growth {analysis.RevenueGrowth:P2}
PROFITABILITY: ROE {analysis.ROE:P2}, ROA {analysis.ROA:P2}, Net Margin {analysis.ProfitMargin:P2}, Operating Margin {analysis.OperatingMargin:P2}, Gross Margin {analysis.GrossProfitMargin:P2}
FINANCIAL HEALTH: D/E {analysis.DebtToEquity:F2}, Current Ratio {analysis.CurrentRatio:F2}, Quick Ratio {analysis.QuickRatio:F2}, Interest Coverage {analysis.InterestCoverage:F2}

Format response in clean markdown with:
**1. VALUATION ASSESSMENT** - Analyze multiples, determine if over/under/fairly valued
**2. GROWTH AND EARNINGS QUALITY** - Evaluate growth sustainability and FCF generation
**3. PROFITABILITY AND EFFICIENCY** - Assess margins and operational efficiency
**4. FINANCIAL HEALTH AND RISK** - Analyze balance sheet strength and identify red flags
**5. INVESTMENT RECOMMENDATION** - Provide clear recommendation with entry price, targets, and risks

Use **bold** for headers, bullet points for lists, justify the {analysis.Recommendation} recommendation.";

        try
        {
            _logger.LogInformation("Generating valuation AI analysis for {Symbol}", analysis.Symbol);
            var aiAnalysis = await GetLlmWithTimeoutAsync(prompt, "openai", TimeSpan.FromSeconds(30));

            if (string.IsNullOrWhiteSpace(aiAnalysis))
            {
                _logger.LogWarning("LLM returned empty valuation analysis for {Symbol}", analysis.Symbol);
            }

            return aiAnalysis?.Trim() ?? $"Unable to generate detailed valuation analysis for {analysis.Symbol}. {analysis.Reasoning}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating valuation AI analysis for {Symbol}", analysis.Symbol);
            return $"Valuation analysis temporarily unavailable. {analysis.Reasoning}";
        }
    }

    /// <summary>
    /// Runs an LLM completion with a hard timeout so a slow/unreachable model
    /// (e.g. OpenAI blocked by region → hanging request) never blocks the whole
    /// request. Returns an empty string on timeout/failure.
    /// </summary>
    private async Task<string> GetLlmWithTimeoutAsync(string prompt, string provider, TimeSpan timeout)
    {
        try
        {
            var llmTask = provider == null
                ? _llmService.GetChatCompletionAsync(prompt)
                : _llmService.GetChatCompletionAsync(prompt, provider);

            var completed = await Task.WhenAny(llmTask, Task.Delay(timeout));
            if (completed != llmTask)
            {
                _logger.LogWarning("LLM ({Provider}) call timed out after {Seconds}s; skipping AI enrichment", provider ?? "default", timeout.TotalSeconds);
                return string.Empty;
            }

            return await llmTask;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LLM ({Provider}) call failed; skipping AI enrichment", provider ?? "default");
            return string.Empty;
        }
    }

    public async Task<string> CompareCompaniesFundamentalAsync(string[] symbols)
    {
        try
        {
            var comparisons = new List<object>();
            var detailedData = new List<(string symbol, EnhancedCompanyOverview overview, EnhancedValuationAnalysis valuation)>();

            foreach (var symbol in symbols)
            {
                var overview = await GetComprehensiveCompanyOverviewAsync(symbol);
                var valuation = await GetComprehensiveValuationAnalysisAsync(symbol);

                if (overview != null && valuation != null)
                {
                    detailedData.Add((symbol, overview, valuation));
                    
                    comparisons.Add(new
                    {
                        symbol = symbol,
                        companyName = overview.CompanyName,
                        sector = overview.Sector,
                        industry = overview.Industry,
                        marketCap = overview.MarketCap,
                        peRatio = overview.PERatio,
                        pegRatio = overview.PEGRatio,
                        currentPrice = valuation.CurrentPrice,
                        intrinsicValue = valuation.IntrinsicValue,
                        fairValue = valuation.FairValue,
                        recommendation = valuation.Recommendation,
                        revenueGrowth = valuation.RevenueGrowth,
                        epsGrowth = valuation.EPSGrowth,
                        profitMargin = valuation.ProfitMargin,
                        roe = valuation.ROE,
                        debtToEquity = valuation.DebtToEquity
                    });
                }
            }

            // Generate comprehensive AI analysis comparing the companies
            var aiAnalysis = await GenerateComparativeAnalysisAsync(detailedData);

            var result = new
            {
                comparisons = comparisons,
                analysis = aiAnalysis,
                comparisonDate = DateTime.UtcNow
            };

            return System.Text.Json.JsonSerializer.Serialize(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error comparing companies fundamental analysis");
            return "Error comparing companies";
        }
    }

    private async Task<string> GenerateComparativeAnalysisAsync(List<(string symbol, EnhancedCompanyOverview overview, EnhancedValuationAnalysis valuation)> companies)
    {
        try
        {
            if (companies.Count < 2) return "Insufficient data for comparison";

            var comparisonData = string.Join("\n\n", companies.Select(c => $@"
{c.symbol} ({c.overview.CompanyName}):
- Sector: {c.overview.Sector} | Industry: {c.overview.Industry}
- Market Cap: ${c.overview.MarketCap:N0}
- Current Price: ${c.valuation.CurrentPrice:F2}
- P/E Ratio: {c.overview.PERatio:F2} | PEG: {c.overview.PEGRatio:F2}
- Fair Value: ${c.valuation.FairValue:F2} | Intrinsic Value: ${c.valuation.IntrinsicValue:F2}
- Revenue Growth: {c.valuation.RevenueGrowth:P2} | EPS Growth: {c.valuation.EPSGrowth:P2}
- Profit Margin: {c.valuation.ProfitMargin:P2} | ROE: {c.valuation.ROE:P2}
- Debt/Equity: {c.valuation.DebtToEquity:F2}
- Recommendation: {c.valuation.Recommendation}
"));

            var prompt = $@"As a professional equity analyst, provide a detailed comparative investment analysis for these companies:

{comparisonData}

Provide a comprehensive analysis covering:

1. RELATIVE VALUATION ASSESSMENT
   - Compare P/E, PEG ratios and fair value multiples
   - Which company offers better value at current prices?
   - Explain valuation gaps and what drives them

2. GROWTH & PROFITABILITY COMPARISON
   - Revenue and earnings growth trajectories
   - Profit margins and return on equity
   - Which company has stronger business economics?

3. FINANCIAL HEALTH & RISK
   - Balance sheet strength (debt levels)
   - Business model risks and competitive moats
   - Sector/industry headwinds or tailwinds

4. INVESTMENT RECOMMENDATION
   - Rank companies from most attractive to least attractive
   - Explain which is better for: value investors, growth investors, income investors
   - Key catalysts or concerns for each
   - Clear buy/hold/sell recommendation for each with rationale

5. PORTFOLIO CONSTRUCTION INSIGHT
   - Can these be complementary holdings?
   - Diversification benefits or concentration risks
   - Suggested allocation if buying both

Keep analysis actionable, quantitative where possible, and focused on investment decision-making.";

            var analysisResponse = await _llmService.GetChatCompletionAsync(prompt);
            return analysisResponse ?? "Unable to generate comparative analysis";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating comparative analysis");
            return "Error generating analysis";
        }
    }
}

// Data models for enhanced analysis
public class EnhancedCompanyOverview
{
    public required string Symbol { get; set; }
    public required string CompanyName { get; set; }
    public required string Description { get; set; }
    public required string Industry { get; set; }
    public required string Sector { get; set; }
    public required string Exchange { get; set; }
    public required string Country { get; set; }
    public required string Website { get; set; }
    public required string CEO { get; set; }
    public long Employees { get; set; }
    public long MarketCap { get; set; }
    public decimal PERatio { get; set; }
    public decimal PEGRatio { get; set; }
    public decimal BookValue { get; set; }
    public decimal DividendPerShare { get; set; }
    public decimal DividendYield { get; set; }
    public decimal EPS { get; set; }
    public decimal RevenuePerShareTTM { get; set; }
    public decimal ProfitMargin { get; set; }
    public decimal OperatingMarginTTM { get; set; }
    public decimal ReturnOnAssetsTTM { get; set; }
    public decimal ReturnOnEquityTTM { get; set; }
    public decimal QuarterlyEarningsGrowthYOY { get; set; }
    public decimal QuarterlyRevenueGrowthYOY { get; set; }
    public decimal AnalystTargetPrice { get; set; }
    public decimal TrailingPE { get; set; }
    public decimal ForwardPE { get; set; }
    public decimal PriceToSalesRatioTTM { get; set; }
    public decimal PriceToBookRatio { get; set; }
    public decimal EVToRevenue { get; set; }
    public decimal EVToEBITDA { get; set; }
    public decimal Beta { get; set; }
    public decimal FiftyTwoWeekHigh { get; set; }
    public decimal FiftyTwoWeekLow { get; set; }
    public decimal FiftyDayMovingAverage { get; set; }
    public decimal TwoHundredDayMovingAverage { get; set; }
    public long SharesOutstanding { get; set; }
    public required string DividendDate { get; set; }
    public required string ExDividendDate { get; set; }
    public required string LastSplitFactor { get; set; }
    public required string LastSplitDate { get; set; }
    public required string IpoDate { get; set; }
    public bool IsActivelyTrading { get; set; }
}

public class EnhancedFinancialStatements
{
    public required string Symbol { get; set; }
    public required List<EnhancedIncomeStatement> IncomeStatements { get; set; }
    public required List<EnhancedBalanceSheet> BalanceSheets { get; set; }
    public required List<EnhancedCashFlow> CashFlowStatements { get; set; }
    public DateTime LastUpdated { get; set; }
}

public class EnhancedIncomeStatement
{
    public required string Date { get; set; }
    public required string Period { get; set; }
    public long Revenue { get; set; }
    public long CostOfRevenue { get; set; }
    public long GrossProfit { get; set; }
    public long OperatingExpenses { get; set; }
    public long OperatingIncome { get; set; }
    public long NetIncome { get; set; }
    public decimal EPS { get; set; }
    public decimal EPSDiluted { get; set; }
}

public class EnhancedBalanceSheet
{
    public required string Date { get; set; }
    public required string Period { get; set; }
    public long TotalAssets { get; set; }
    public long TotalLiabilities { get; set; }
    public long TotalEquity { get; set; }
    public long CashAndEquivalents { get; set; }
    public long TotalCurrentAssets { get; set; }
    public long TotalCurrentLiabilities { get; set; }
    public long LongTermDebt { get; set; }
    public long TotalDebt { get; set; }
}

public class EnhancedCashFlow
{
    public required string Date { get; set; }
    public required string Period { get; set; }
    public long OperatingCashFlow { get; set; }
    public long InvestingCashFlow { get; set; }
    public long FinancingCashFlow { get; set; }
    public long FreeCashFlow { get; set; }
    public long CapitalExpenditure { get; set; }
    public long NetChangeInCash { get; set; }
}

public class EnhancedValuationAnalysis
{
    public required string Symbol { get; set; }
    public decimal CurrentPrice { get; set; }
    public decimal MarketCap { get; set; }
    public long SharesOutstanding { get; set; }
    public decimal PERatio { get; set; }
    public decimal PriceToBook { get; set; }
    public decimal PriceToSales { get; set; }
    public decimal EVToEBITDA { get; set; }
    public decimal EVToRevenue { get; set; }
    public decimal EPS { get; set; }
    public decimal EPSGrowth { get; set; }
    public decimal RevenueGrowth { get; set; }
    public decimal ROE { get; set; }
    public decimal ROA { get; set; }
    public decimal ProfitMargin { get; set; }
    public decimal OperatingMargin { get; set; }
    public decimal DebtToEquity { get; set; }
    public decimal CurrentRatio { get; set; }
    public decimal InterestCoverage { get; set; }
    public decimal FiftyTwoWeekHigh { get; set; }
    public decimal FiftyTwoWeekLow { get; set; }
    public decimal Beta { get; set; }
    public decimal AnalystTargetPrice { get; set; }
    public decimal DividendYield { get; set; }
    public decimal UpsidePotential { get; set; }
    public decimal DistanceFrom52WeekHigh { get; set; }
    public DateTime AnalysisDate { get; set; }
    public decimal IntrinsicValue { get; set; }
    public decimal FairValue { get; set; }
    public object ValuationMetrics { get; set; }
    public object GrowthMetrics { get; set; }
    public object ProfitabilityMetrics { get; set; }
    public object FinancialHealthMetrics { get; set; }
    public string Recommendation { get; set; }
    public string Reasoning { get; set; }
    public string AIAnalysis { get; set; }
    
    // Additional valuation metrics
    public decimal PEGRatio { get; set; }
    public decimal ForwardPE { get; set; }
    public decimal PriceToFreeCashFlow { get; set; }
    public decimal EnterpriseValue { get; set; }
    public decimal EVToFCF { get; set; }
    public decimal PriceToTangibleBook { get; set; }
    public decimal DividendPayoutRatio { get; set; }
    public decimal FreeCashFlowPerShare { get; set; }
    public decimal BookValuePerShare { get; set; }
    public decimal TangibleBookValuePerShare { get; set; }
    public decimal QuickRatio { get; set; }
    public decimal GrossProfitMargin { get; set; }
    public decimal EBITDA { get; set; }
    public decimal EBITDAMargin { get; set; }
    public decimal AssetTurnover { get; set; }
    public decimal InventoryTurnover { get; set; }
    public decimal WorkingCapital { get; set; }
}

public class EnhancedTechnicalAnalysis
{
    public required string Symbol { get; set; }
    public decimal CurrentPrice { get; set; }
    public decimal PreviousClose { get; set; }
    public decimal DayChange { get; set; }
    public decimal DayChangePercent { get; set; }
    public decimal SMA20 { get; set; }
    public decimal EMA20 { get; set; }
    public decimal RSI14 { get; set; }
    public required string RSISignal { get; set; }
    public decimal MACD { get; set; }
    public decimal MACDSignalValue { get; set; }
    public decimal MACDHist { get; set; }
    public required string MACDSignal { get; set; }
    public decimal BBUpper { get; set; }
    public decimal BBLower { get; set; }
    public decimal BBMiddle { get; set; }
    public required string BollingerSignal { get; set; }
    public decimal StochK { get; set; }
    public decimal StochD { get; set; }
    public required string StochasticSignal { get; set; }
    public required string MovingAverageSignal { get; set; }
    public long Volume { get; set; }
    public long AverageVolume { get; set; }
    public decimal FiftyTwoWeekHigh { get; set; }
    public decimal FiftyTwoWeekLow { get; set; }
    public decimal DistanceFrom52WeekHigh => FiftyTwoWeekHigh > 0 ? ((CurrentPrice - FiftyTwoWeekHigh) / FiftyTwoWeekHigh * 100) : 0;
    public DateTime AnalysisDate { get; set; }
}

public class EnhancedAnalystAnalysis
{
    public required string Symbol { get; set; }
    public decimal AnalystTargetPrice { get; set; }
    public int AnalystRatingStrongBuy { get; set; }
    public int AnalystRatingBuy { get; set; }
    public int AnalystRatingHold { get; set; }
    public int AnalystRatingSell { get; set; }
    public int AnalystRatingStrongSell { get; set; }
    public int NumberOfAnalystOpinions { get; set; }
    public FMPAnalystEstimates? LatestEstimates { get; set; }
    public List<FMPAnalystEstimates>? AllEstimates { get; set; }
    public DateTime AnalysisDate { get; set; }
    public string ConsensusRating { get; set; }
    public decimal AverageTargetPrice { get; set; }
    public decimal HighTargetPrice { get; set; }
    public decimal LowTargetPrice { get; set; }
    public int NumberOfAnalysts { get; set; }
    public int BuyRatings { get; set; }
    public int HoldRatings { get; set; }
    public int SellRatings { get; set; }
    public object Estimates { get; set; }
    public int Upgrades { get; set; }
    public int Downgrades { get; set; }
}

public class EnhancedFundamentalReport
{
    public required string Symbol { get; set; }
    public required EnhancedCompanyOverview CompanyOverview { get; set; }
    public required EnhancedFinancialStatements FinancialStatements { get; set; }
    public required EnhancedValuationAnalysis ValuationAnalysis { get; set; }
    public required EnhancedTechnicalAnalysis TechnicalAnalysis { get; set; }
    public required EnhancedAnalystAnalysis AnalystAnalysis { get; set; }
    public required string InvestmentRecommendation { get; set; }
    public required string RiskAssessment { get; set; }
    public required List<string> KeyStrengths { get; set; }
    public required List<string> KeyConcerns { get; set; }
    public DateTime ReportGenerated { get; set; }
}
