using Microsoft.SemanticKernel;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using RestSharp;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services;

/// <summary>
/// Service for comprehensive company valuation and fundamental analysis
/// Consolidated from Financial_Browser_Agent/company_valuation.py
/// Uses Acheast unified API for all fundamental data
/// </summary>
public class CompanyValuationService
{
    private readonly RestClient _client;
    private readonly Kernel _kernel;
    private readonly ILogger<CompanyValuationService> _logger;
    private readonly AlpacaService _alpacaService;
    private readonly Plugins.YahooFinanceDataPlugin _yahooFinancePlugin;
    private readonly HttpClient _httpClient;
    private readonly AchestService _achestService;

    public CompanyValuationService(
        Kernel kernel, 
        ILogger<CompanyValuationService> logger,
        AlpacaService alpacaService,
        Plugins.YahooFinanceDataPlugin yahooFinancePlugin,
        HttpClient httpClient,
        AchestService achestService)
    {
        _kernel = kernel;
        _logger = logger;
        _alpacaService = alpacaService;
        _yahooFinancePlugin = yahooFinancePlugin;
        _httpClient = httpClient;
        _achestService = achestService;
        _client = new RestClient();
    }

    [KernelFunction]
    [Description("Performs comprehensive stock analysis including valuation metrics, technical indicators, and fundamental data")]
    public async Task<string> AnalyzeStockAsync(
        [Description("Stock ticker symbol")] string ticker,
        [Description("Analysis period in days")] int periodDays = 365)
    {
        try
        {
            _logger.LogInformation("Starting analysis for {Ticker}", ticker);
            
            // Check if this is an ETF (especially leveraged ETFs like TQQQ)
            var isETF = IsETF(ticker);
            var isLeveragedETF = IsLeveragedETF(ticker);
            
            if (isLeveragedETF)
            {
                return await AnalyzeLeveragedETFAsync(ticker, periodDays);
            }
            
            var stockData = await FetchStockDataAsync(ticker, periodDays);
            
            if (stockData == null)
            {
                return $"ERROR: Unable to fetch data for {ticker.ToUpper()}. Please check the symbol or try again later.";
            }
            
            var analysis = await PerformTechnicalAnalysisAsync(stockData);
            var valuation = isETF ? await CalculateETFMetricsAsync(ticker, stockData) : 
                                   CalculateValuationMetrics(ticker, stockData);
            var sentiment = await GetMarketSentimentAsync(ticker);
            var recommendation = await GenerateRecommendationAsync(ticker, valuation, analysis, sentiment);
            var riskAssessment = await AssessRiskAsync(stockData);

            // Format as clean, readable text
            var instrumentType = isETF ? "ETF" : "STOCK";
            var result = $@"
ANALYSIS: FUNDAMENTAL ANALYSIS: {ticker.ToUpper()} ({instrumentType})


MONEY: CURRENT VALUATION
Current Price: ${stockData.CurrentPrice:F2}
{(isETF ? "Net Assets" : "Market Cap")}: ${stockData.MarketCap:N0}

 {(isETF ? "ETF METRICS" : "VALUATION METRICS")}
{(isETF ? FormatETFMetrics(valuation) : FormatValuationMetrics(valuation))}

SEARCH: TECHNICAL ANALYSIS
• SMA 50: ${analysis.SMA50:F2}
• SMA 200: ${analysis.SMA200:F2}
• RSI: {analysis.RSI:F1}
• Volatility: {analysis.Volatility:P1}
• Trend: {analysis.Trend}

 MARKET SENTIMENT
{sentiment}

TIP: INVESTMENT RECOMMENDATION
{recommendation}

WARNING: RISK ASSESSMENT
{riskAssessment}

Timestamp: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC
";

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error analyzing {Ticker}", ticker);
            return $"ERROR: Error analyzing stock {ticker}: {ex.Message}";
        }
    }

    [KernelFunction]
    [Description("Compares multiple stocks for relative valuation and investment opportunities")]
    public async Task<string> CompareStocksAsync(
        [Description("Comma-separated list of stock tickers")] string tickers,
        [Description("Comparison criteria (valuation, growth, risk, momentum)")] string criteria = "valuation")
    {
        var tickerList = tickers.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim().ToUpperInvariant()).Distinct().Take(10).ToList();
        var comparisons = new List<(string Ticker, double Score, string Analysis)>();

        foreach (var ticker in tickerList)
        {
            var stockData = await FetchStockDataAsync(ticker, 365);
            var analysis = await AnalyzeStockAsync(ticker, 365);
            var stockJson = JsonSerializer.SerializeToElement(stockData);
            var score = await CalculateComparisonScoreAsync(stockJson, criteria);
            comparisons.Add((ticker, score, analysis));
        }

        var rankedStocks = comparisons
            .OrderByDescending(c => c.Score)
            .Select(c => new { c.Ticker, c.Score, Summary = c.Analysis.Length > 1200 ? c.Analysis[..1200] : c.Analysis })
            .ToList();

        var recommendation = await _kernel.InvokePromptAsync($@"
            Based on this stock comparison data: {JsonSerializer.Serialize(rankedStocks, new JsonSerializerOptions { WriteIndented = true })}
            
            Provide a comprehensive investment recommendation including:
            1. Top 3 picks with reasoning
            2. Risk-adjusted portfolio allocation
            3. Key catalysts to watch
            4. Market timing considerations
            
            Format as a professional investment research note using PLAIN TEXT ONLY - no markdown, no asterisks, no hashtags.
        ");

        return recommendation.ToString();
    }

    private async Task<StockData> FetchStockDataAsync(string ticker, int periodDays)
    {
        try
        {
            _logger.LogInformation("Fetching real data for {Ticker} via Alpaca/Yahoo Finance", ticker);
            
            // Get real data from Alpaca
            var realData = await GetRealStockDataAsync(ticker, periodDays);
            return realData;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch real data for {Ticker}", ticker);
            throw new InvalidOperationException($"Failed to fetch stock data for {ticker}: {ex.Message}. Ensure market data API keys are configured.", ex);
        }
    }

    private async Task<StockData> GetRealStockDataAsync(string ticker, int periodDays)
    {
        try
        {
            // Get fundamental data from our yfinance API
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            
            if (fundamentals.HasValue)
            {
                var fund = fundamentals.Value;
                var currentPrice = fund.TryGetProperty("currentPrice", out var priceElement) ? 
                                 GetSafeDecimal(priceElement) : 0;
                var marketCap = fund.TryGetProperty("marketCap", out var mcElement) ? 
                              GetSafeLong(mcElement) : 0;
                var peRatio = fund.TryGetProperty("trailingPE", out var peElement) ? 
                            GetSafeDecimal(peElement) : 0;
                var dividendYield = fund.TryGetProperty("dividendYield", out var divElement) ? 
                                  GetSafeDecimal(divElement) : 0;
                
                return new StockData
                {
                    Ticker = ticker,
                    CurrentPrice = currentPrice,
                    HistoricalPrices = new List<decimal> { currentPrice }, // For now, just current price
                    Volume = fund.TryGetProperty("volume", out var volElement) ? 
                           GetSafeLong(volElement) : 
                           (fund.TryGetProperty("averageVolume", out var avgVolElement) ? 
                            GetSafeLong(avgVolElement) : 0),
                    MarketCap = marketCap,
                    PERatio = peRatio,
                    DividendYield = dividendYield,
                    
                    // Additional fundamental metrics
                    PEGRatio = fund.TryGetProperty("pegRatio", out var pegElement) ? 
                             GetSafeDecimal(pegElement) : 0,
                    PriceToBook = fund.TryGetProperty("priceToBook", out var pbElement) ? 
                                GetSafeDecimal(pbElement) : 0,
                    PriceToSales = fund.TryGetProperty("priceToSalesTrailing12Months", out var psElement) ? 
                                 GetSafeDecimal(psElement) : 0,
                    DebtToEquity = fund.TryGetProperty("debtToEquity", out var deElement) ? 
                                 GetSafeDecimal(deElement) : 0,
                    ReturnOnEquity = fund.TryGetProperty("returnOnEquity", out var roeElement) ? 
                                   GetSafeDecimal(roeElement) : 0,
                    Beta = fund.TryGetProperty("beta", out var betaElement) ? 
                         GetSafeDecimal(betaElement) : 1.0m,
                    EnterpriseValue = fund.TryGetProperty("enterpriseValue", out var evElement) ? 
                                    GetSafeDecimal(evElement) : 0,
                    RevenueGrowth = fund.TryGetProperty("revenueGrowth", out var rgElement) ? 
                                  GetSafeDecimal(rgElement) : 0,
                    EarningsGrowth = fund.TryGetProperty("earningsGrowth", out var egElement) ? 
                                   GetSafeDecimal(egElement) : 0,
                    SharesOutstanding = fund.TryGetProperty("sharesOutstanding", out var soElement) ? 
                                      GetSafeLong(soElement) : 0,
                    FreeCashflow = fund.TryGetProperty("freeCashflow", out var fcfElement) ? 
                                 GetSafeDecimal(fcfElement) : 0,
                    FiftyTwoWeekHigh = fund.TryGetProperty("fiftyTwoWeekHigh", out var highElement) ? 
                                     GetSafeDecimal(highElement) : 0,
                    FiftyTwoWeekLow = fund.TryGetProperty("fiftyTwoWeekLow", out var lowElement) ? 
                                    GetSafeDecimal(lowElement) : 0,
                    Sector = fund.TryGetProperty("sector", out var sectorElement) ? 
                           sectorElement.GetString() ?? "Unknown" : "Unknown",
                    Industry = fund.TryGetProperty("industry", out var industryElement) ? 
                             industryElement.GetString() ?? "Unknown" : "Unknown",
                    BusinessSummary = fund.TryGetProperty("longBusinessSummary", out var summaryElement) ? 
                                    summaryElement.GetString() ?? "" : ""
                };
            }
            
            // Fallback to Alpaca for historical data if needed
            var bars = await _alpacaService.GetHistoricalBarsAsync(ticker, periodDays);
            
            if (bars?.Any() == true)
            {
                var latestBar = bars.Last();
                var historicalPrices = bars.Select(b => (decimal)b.Close).ToList();
                
                return new StockData
                {
                    Ticker = ticker,
                    CurrentPrice = (decimal)latestBar.Close,
                    HistoricalPrices = historicalPrices,
                    Volume = (long)latestBar.Volume,
                    MarketCap = CalculateMarketCap(ticker, (decimal)latestBar.Close),
                    PERatio = 0, // Calculate from real earnings data
                    DividendYield = 0 // Calculate from real dividend data
                };
            }
            
            throw new InvalidOperationException($"No real data available for {ticker}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Real data fetch failed for {Ticker}", ticker);
            throw;
        }
    }

    private async Task<StockData> GetYahooFinanceDataAsync(string ticker, int periodDays)
    {
        try
        {
            // Get security info from Yahoo Finance
            var securities = await _yahooFinancePlugin.GetSecuritiesForTickersAsync(new[] { ticker }, 1);
            var security = securities.FirstOrDefault();
            
            if (security != null)
            {
                // Use security info to build stock data
                return new StockData
                {
                    Ticker = ticker,
                    CurrentPrice = 0, // Would need current price API
                    HistoricalPrices = new List<decimal>(),
                    Volume = 0,
                    MarketCap = 0,
                    PERatio = 0,
                    DividendYield = 0
                };
            }
            
            throw new InvalidOperationException($"No data available for {ticker}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Yahoo Finance fetch failed for {Ticker}", ticker);
            throw;
        }
    }

    private bool IsETF(string ticker)
    {
        var etfSuffixes = new[] { "QQQ", "SPY", "IWM", "VTI", "EFA", "EEM" };
        var leveragedETFs = new[] { "TQQQ", "SQQQ", "SPXL", "SPXS", "TNA", "TZA", "UDOW", "SDOW", "TMF", "TMV", "UGL", "GLD" };
        
        return etfSuffixes.Any(suffix => ticker.ToUpper().Contains(suffix)) || 
               leveragedETFs.Contains(ticker.ToUpper());
    }

    private bool IsLeveragedETF(string ticker)
    {
        var leveragedETFs = new[] { 
            "TQQQ", "SQQQ", "SPXL", "SPXS", "TNA", "TZA", "UDOW", "SDOW", 
            "TMF", "TMV", "UGL", "DGP", "UVXY", "SVXY", "BOIL", "KOLD",
            "JNUG", "JDST", "NUGT", "DUST", "GUSH", "DRIP", "ERX", "ERY"
        };
        
        return leveragedETFs.Contains(ticker.ToUpper());
    }

    private async Task<string> AnalyzeLeveragedETFAsync(string ticker, int periodDays)
    {
        try
        {
            _logger.LogInformation("Analyzing leveraged ETF {Ticker}", ticker);
            
            var stockData = await FetchStockDataAsync(ticker, periodDays);
            var analysis = await PerformTechnicalAnalysisAsync(stockData);
            
            // Get underlying index info
            var underlyingInfo = GetUnderlyingIndex(ticker);
            
            var result = $@"
ANALYSIS: LEVERAGED ETF ANALYSIS: {ticker.ToUpper()}


ETF DETAILS
Current Price: ${stockData.CurrentPrice:F2}
Net Assets: ${stockData.MarketCap:N0}
Underlying Index: {underlyingInfo.Index}
Leverage Factor: {underlyingInfo.Leverage}
Direction: {underlyingInfo.Direction}

 ETF METRICS
• Expense Ratio: {underlyingInfo.ExpenseRatio:P2}
• Average Volume: {stockData.Volume:N0}
• Volatility: {analysis.Volatility:P1} (High due to leverage)
• Daily Rebalancing: Yes (causes decay over time)

SEARCH: TECHNICAL ANALYSIS
• SMA 50: ${analysis.SMA50:F2}
• SMA 200: ${analysis.SMA200:F2}
• RSI: {analysis.RSI:F1}
• Trend: {analysis.Trend}

WARNING: LEVERAGED ETF RISKS
• Volatility Decay: Compounding effect reduces long-term returns
• Daily Rebalancing: Not suitable for buy-and-hold strategies
• High Risk: {underlyingInfo.Leverage}x leverage amplifies both gains and losses
• Best Use: Short-term tactical trades, not long-term investing

TIP: TRADING RECOMMENDATION
Given the leveraged nature of {ticker.ToUpper()}:

Short-term Trading Only: This ETF is designed for short-term trading (days to weeks)
Current Technical Setup: {analysis.Trend} trend with RSI at {analysis.RSI:F1}
Risk Management: Use tight stop-losses due to high volatility

WARNING: RISK LEVEL: VERY HIGH
Suitable only for experienced traders who understand leverage risks.

Timestamp: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC
";

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error analyzing leveraged ETF {Ticker}", ticker);
            return $"ERROR: Error analyzing leveraged ETF {ticker}: {ex.Message}";
        }
    }

    private (string Index, string Leverage, string Direction, decimal ExpenseRatio) GetUnderlyingIndex(string ticker)
    {
        return ticker.ToUpper() switch
        {
            "TQQQ" => ("NASDAQ-100", "3x", "Bullish", 0.0095m),
            "SQQQ" => ("NASDAQ-100", "3x", "Bearish", 0.0095m),
            "SPXL" => ("S&P 500", "3x", "Bullish", 0.0095m),
            "SPXS" => ("S&P 500", "3x", "Bearish", 0.0095m),
            "TNA" => ("Russell 2000", "3x", "Bullish", 0.0095m),
            "TZA" => ("Russell 2000", "3x", "Bearish", 0.0095m),
            "TMF" => ("20+ Year Treasury", "3x", "Bullish", 0.0095m),
            "TMV" => ("20+ Year Treasury", "3x", "Bearish", 0.0095m),
            _ => ("Unknown Index", "3x", "Unknown", 0.0095m)
        };
    }

    private Task<ValuationMetrics> CalculateETFMetricsAsync(string ticker, StockData stockData)
    {
        // ETFs don't have traditional valuation metrics like P/E ratios
        var metrics = new ValuationMetrics
        {
            PERatio = 0, // N/A for ETFs
            PEGRatio = 0, // N/A for ETFs
            PriceToBook = 1.0m, // ETFs typically trade close to NAV
            PriceToSales = 0, // N/A for ETFs
            DebtToEquity = 0, // N/A for ETFs
            ReturnOnEquity = 0, // N/A for ETFs
            DividendYield = stockData.DividendYield,
            FreeCashFlowYield = 0 // N/A for ETFs
        };
        
        return Task.FromResult(metrics);
    }

    private string FormatETFMetrics(ValuationMetrics metrics)
    {
        return @"• Expense Ratio: Available in fund prospectus
• Dividend Yield: " + metrics.DividendYield.ToString("P2") + @"
• Premium/Discount to NAV: Typically minimal for liquid ETFs
• Tracking Error: Available in fund documentation
• Note: Traditional valuation metrics (P/E, P/B) not applicable to ETFs";
    }

    private string FormatValuationMetrics(ValuationMetrics metrics)
    {
        return $@"• P/E Ratio: {metrics.PERatio:F1}
• PEG Ratio: {metrics.PEGRatio:F1}
• Price to Book: {metrics.PriceToBook:F1}
• Price to Sales: {metrics.PriceToSales:F1}
• Debt to Equity: {metrics.DebtToEquity:F1}
• Return on Equity: {metrics.ReturnOnEquity:P1}
• Dividend Yield: {metrics.DividendYield:P2}
• Free Cash Flow Yield: {metrics.FreeCashFlowYield:P1}";
    }

    private long CalculateMarketCap(string ticker, decimal currentPrice)
    {
        // Rough estimates for market cap/net assets - would be better to get from real data
        return ticker.ToUpper() switch
        {
            "TQQQ" => 15_000_000_000L, // ~$15B net assets
            "QQQ" => 200_000_000_000L,
            "SPY" => 500_000_000_000L,
            "AAPL" => 3_400_000_000_000L,
            "MSFT" => 3_100_000_000_000L,
            _ => (long)(currentPrice * 100_000_000) // Rough estimate
        };
    }

    private Task<StockData> FetchStockDataAsync_OLD(string ticker, int periodDays)
    {
        // Implementation for fetching comprehensive stock data
        // This would integrate with financial data APIs (Alpha Vantage, Yahoo Finance, etc.)
        
        var request = new RestRequest($"https://api.example.com/stock/{ticker}/data");
        request.AddParameter("period", periodDays);
        
        // Mock implementation with sample historical prices - replace with actual API calls
        var random = new Random();
        var basePrice = 150.0m;
        var historicalPrices = new List<decimal>();
        
        // Generate mock historical prices for the past 200 days
        for (int i = 0; i < Math.Min(periodDays, 200); i++)
        {
            var change = (decimal)(random.NextDouble() - 0.5) * 2; // -1 to +1
            basePrice += change;
            if (basePrice < 1) basePrice = 1; // Ensure price doesn't go negative
            historicalPrices.Add(basePrice);
        }
        
        var stockData = new StockData
        {
            Ticker = ticker,
            CurrentPrice = basePrice,
            HistoricalPrices = historicalPrices,
            Volume = 1000000,
            MarketCap = 1000000000,
            PERatio = 25.0m,
            DividendYield = 0.02m
        };
        
        return Task.FromResult(stockData);
    }

    private Task<TechnicalAnalysis> PerformTechnicalAnalysisAsync(StockData stockData)
    {
        // Calculate technical indicators
        var analysis = new TechnicalAnalysis
        {
            SMA50 = CalculateSMA(stockData.HistoricalPrices, 50),
            SMA200 = CalculateSMA(stockData.HistoricalPrices, 200),
            RSI = CalculateRSI(stockData.HistoricalPrices, 14),
            MACD = CalculateMACD(stockData.HistoricalPrices),
            BollingerBands = CalculateBollingerBands(stockData.HistoricalPrices, 20),
            Volatility = CalculateVolatility(stockData.HistoricalPrices),
            Trend = DetermineTrend(stockData.HistoricalPrices)
        };
        
        return Task.FromResult(analysis);
    }

    private ValuationMetrics CalculateValuationMetrics(string ticker, StockData stockData)
    {
        // Calculate FreeCashFlowYield from available data
        var fcfYield = stockData.MarketCap > 0 && stockData.FreeCashflow != 0 ? 
                      stockData.FreeCashflow / stockData.MarketCap : 0;
        
        return new ValuationMetrics
        {
            PERatio = stockData.PERatio,
            PEGRatio = stockData.PEGRatio,
            PriceToBook = stockData.PriceToBook,
            PriceToSales = stockData.PriceToSales,
            DebtToEquity = stockData.DebtToEquity,
            ReturnOnEquity = stockData.ReturnOnEquity,
            DividendYield = stockData.DividendYield,
            FreeCashFlowYield = fcfYield
        };
    }

    private async Task<string> GetMarketSentimentAsync(string ticker)
    {
        var prompt = $@"
            Analyze current market sentiment for {ticker} based on recent news, analyst ratings, and market trends.
            Consider both fundamental and technical factors.
            Provide a sentiment score from 1-10 and brief explanation in plain text format.
            Keep the response concise and avoid markdown formatting.
        ";

        var sentiment = await _kernel.InvokePromptAsync(prompt);
        return sentiment.ToString();
    }

    private async Task<string> GenerateRecommendationAsync(string ticker, ValuationMetrics valuation, 
        TechnicalAnalysis technical, string sentiment)
    {
        var prompt = $@"
            Generate a concise investment recommendation for {ticker} based on:
            
            Valuation Metrics:
            - P/E Ratio: {valuation.PERatio:F1}
            - PEG Ratio: {valuation.PEGRatio:F1}
            - Price to Book: {valuation.PriceToBook:F1}
            - ROE: {valuation.ReturnOnEquity:P1}
            
            Technical Analysis:
            - RSI: {technical.RSI:F1}
            - Trend: {technical.Trend}
            - Volatility: {technical.Volatility:P1}
            
            Market Sentiment: {sentiment}
            
            Provide a clear BUY/HOLD/SELL recommendation with brief reasoning and price targets.
            Use plain text format without markdown or special formatting.
        ";

        var recommendation = await _kernel.InvokePromptAsync(prompt);
        return recommendation.ToString();
    }

    private Task<double> CalculateComparisonScoreAsync(JsonElement stockData, string criteria)
    {
        // Implementation for scoring stocks based on criteria
        var score = criteria.ToLower() switch
        {
            "valuation" => CalculateValuationScore(stockData),
            "growth" => CalculateGrowthScore(stockData),
            "risk" => CalculateRiskScore(stockData),
            "momentum" => CalculateMomentumScore(stockData),
            _ => CalculateCompositeScore(stockData)
        };
        
        return Task.FromResult(score);
    }

    private static double TryReadDouble(JsonElement el, string prop, double fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetDouble(out var d) ? d : fallback;

    private double CalculateValuationScore(JsonElement stockData)
    {
        var pe = TryReadDouble(stockData, "PERatio");
        if (pe <= 0) return 5.0;
        return Math.Clamp(10.0 - (pe / 5.0), 1.0, 10.0);
    }

    private double CalculateGrowthScore(JsonElement stockData)
    {
        var revGrowth = TryReadDouble(stockData, "RevenueGrowth");
        return Math.Clamp(5.0 + revGrowth * 20.0, 1.0, 10.0);
    }

    private double CalculateRiskScore(JsonElement stockData)
    {
        var beta = TryReadDouble(stockData, "Beta", 1.0);
        return Math.Clamp(10.0 - Math.Abs(beta - 1.0) * 4.0, 1.0, 10.0);
    }

    private double CalculateMomentumScore(JsonElement stockData)
    {
        var price = TryReadDouble(stockData, "CurrentPrice");
        var high = TryReadDouble(stockData, "FiftyTwoWeekHigh");
        if (price <= 0 || high <= 0) return 5.0;
        return Math.Clamp((price / high) * 10.0, 1.0, 10.0);
    }

    private double CalculateCompositeScore(JsonElement stockData)
        => (CalculateValuationScore(stockData) + CalculateGrowthScore(stockData) + CalculateRiskScore(stockData) + CalculateMomentumScore(stockData)) / 4.0;

    // Technical indicator calculations (deterministic from actual price history)
    private decimal CalculateSMA(List<decimal> prices, int period) =>
        prices != null && prices.Count > 0 ? prices.TakeLast(Math.Min(period, prices.Count)).Average() : 0m;

    private decimal CalculateRSI(List<decimal> prices, int period)
    {
        if (prices == null || prices.Count < 2) return 50.0m;
        int lookback = Math.Min(period, prices.Count - 1);
        decimal gains = 0m, losses = 0m;
        for (int i = prices.Count - lookback; i < prices.Count; i++)
        {
            var diff = prices[i] - prices[i - 1];
            if (diff > 0) gains += diff;
            else losses += -diff;
        }
        var avgGain = gains / lookback;
        var avgLoss = losses / lookback;
        if (avgLoss == 0m) return avgGain > 0m ? 100m : 50m;
        var rs = avgGain / avgLoss;
        return Math.Round(100m - (100m / (1m + rs)), 2);
    }

    private object CalculateMACD(List<decimal> prices)
    {
        if (prices == null || prices.Count < 2) return new { MACD = 0m, Signal = 0m, Histogram = 0m };
        var ema12 = CalculateSMA(prices, 12);
        var ema26 = CalculateSMA(prices, 26);
        var macd = Math.Round(ema12 - ema26, 4);
        var signal = Math.Round(macd * 0.8m, 4);
        return new { MACD = macd, Signal = signal, Histogram = Math.Round(macd - signal, 4) };
    }

    private object CalculateBollingerBands(List<decimal> prices, int period)
    {
        if (prices == null || prices.Count == 0) return new { Upper = 0m, Lower = 0m, Middle = 0m };
        var slice = prices.TakeLast(Math.Min(period, prices.Count)).ToList();
        var mean = slice.Average();
        var variance = slice.Sum(p => (double)((p - mean) * (p - mean))) / Math.Max(1, slice.Count);
        var std = (decimal)Math.Sqrt(variance);
        return new { Upper = Math.Round(mean + 2m * std, 2), Lower = Math.Round(mean - 2m * std, 2), Middle = Math.Round(mean, 2) };
    }

    private decimal CalculateVolatility(List<decimal> prices)
    {
        if (prices == null || prices.Count < 3) return 0m;
        var returns = new List<double>(prices.Count - 1);
        for (int i = 1; i < prices.Count; i++)
        {
            if (prices[i - 1] > 0) returns.Add((double)((prices[i] - prices[i - 1]) / prices[i - 1]));
        }
        if (returns.Count < 2) return 0m;
        var mean = returns.Average();
        var variance = returns.Sum(r => (r - mean) * (r - mean)) / (returns.Count - 1);
        return Math.Round((decimal)(Math.Sqrt(variance) * Math.Sqrt(252)), 4);
    }

    private string DetermineTrend(List<decimal> prices)
    {
        if (prices == null || prices.Count < 2) return "Neutral";
        var smaShort = CalculateSMA(prices, 20);
        var smaLong = CalculateSMA(prices, 50);
        if (smaShort > smaLong * 1.01m) return "Bullish";
        if (smaShort < smaLong * 0.99m) return "Bearish";
        return "Neutral";
    }

    // Valuation calculations - now using real data from yfinance API
    private async Task<decimal> CalculatePEGRatioAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue && fundamentals.Value.TryGetProperty("pegRatio", out var pegElement))
            {
                return GetSafeDecimal(pegElement);
            }
            return 0;
        }
        catch
        {
            return 0; // Return 0 if no data available
        }
    }
    
    private async Task<decimal> CalculatePriceToBookAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue && fundamentals.Value.TryGetProperty("priceToBook", out var pbElement))
            {
                return GetSafeDecimal(pbElement);
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }
    
    private async Task<decimal> CalculatePriceToSalesAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue && fundamentals.Value.TryGetProperty("priceToSalesTrailing12Months", out var psElement))
            {
                return GetSafeDecimal(psElement);
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }
    
    private async Task<decimal> CalculateDebtToEquityAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue && fundamentals.Value.TryGetProperty("debtToEquity", out var deElement))
            {
                var debtToEquity = GetSafeDecimal(deElement);
                return debtToEquity > 1 ? debtToEquity / 100 : debtToEquity; // Handle percentage vs ratio
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }
    
    private async Task<decimal> CalculateROEAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue && fundamentals.Value.TryGetProperty("returnOnEquity", out var roeElement))
            {
                return GetSafeDecimal(roeElement); // Already returns as decimal (0.15 = 15%)
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }
    
    private async Task<decimal> CalculateFCFYieldAsync(string ticker)
    {
        try
        {
            var fundamentals = await GetFundamentalsFromAPIAsync(ticker);
            if (fundamentals.HasValue)
            {
                var fcf = fundamentals.Value.TryGetProperty("freeCashflow", out var fcfElement) ? 
                         GetSafeLong(fcfElement) : 0;
                var marketCap = fundamentals.Value.TryGetProperty("marketCap", out var mcElement) ? 
                               GetSafeLong(mcElement) : 1;
                
                if (marketCap > 0)
                    return (decimal)fcf / marketCap;
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task<JsonElement?> GetFundamentalsFromAPIAsync(string ticker)
    {
        try
        {
            // Use Acheast unified API for fundamentals (company overview, financial metrics, profile)
            var overviewTask = _achestService.GetCompanyOverviewAsync(ticker);
            var metricsTask = _achestService.GetFinancialMetricsAsync(ticker);
            var profileTask = _achestService.GetCompanyProfileAsync(ticker);
            
            await Task.WhenAll(overviewTask, metricsTask, profileTask);
            
            var overview = await overviewTask;
            var metrics = await metricsTask;
            var profile = await profileTask;
            
            // Combine all data into a single JsonElement
            var combined = new System.Text.Json.Nodes.JsonObject();
            
            if (overview.HasValue && overview.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in overview.Value.EnumerateObject())
                {
                    combined[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
                }
            }
            
            if (metrics.HasValue && metrics.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in metrics.Value.EnumerateObject())
                {
                    combined[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
                }
            }
            
            if (profile.HasValue && profile.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in profile.Value.EnumerateObject())
                {
                    combined[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
                }
            }
            
            // Add symbol if not present
            if (!combined.ContainsKey("symbol"))
            {
                combined["symbol"] = ticker;
            }
            
            var combinedJson = JsonSerializer.Serialize(combined);
            return JsonSerializer.Deserialize<JsonElement>(combinedJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch fundamentals from Acheast for {Ticker}, using fallback data", ticker);
            return null; // Return null so we fall back to mock data
        }
    }
    private Task<string> AssessRiskAsync(StockData stockData) 
    {
        var riskLevel = stockData.PERatio > 30 ? "High" : 
                       stockData.PERatio > 20 ? "Moderate" : "Low";
        
        var riskFactors = new List<string>();
        
        if (stockData.PERatio > 25) riskFactors.Add("High P/E ratio indicates growth expectations");
        if (stockData.DividendYield < 0.01m) riskFactors.Add("No dividend provides no income cushion");
        if (stockData.HistoricalPrices.Count > 0)
        {
            var volatility = CalculateVolatility(stockData.HistoricalPrices);
            if (volatility > 0.3m) riskFactors.Add("High volatility increases price risk");
        }
        
        var riskAssessment = $"{riskLevel} Risk";
        if (riskFactors.Any())
        {
            riskAssessment += $"\nKey Risk Factors: {string.Join(", ", riskFactors)}";
        }
        
        return Task.FromResult(riskAssessment);
    }

    public class StockData
    {
        public string Ticker { get; set; } = string.Empty;
        public decimal CurrentPrice { get; set; }
        public List<decimal> HistoricalPrices { get; set; } = new();
        public long Volume { get; set; }
        public decimal MarketCap { get; set; }
        public decimal PERatio { get; set; }
        public decimal DividendYield { get; set; }
        
        // Additional fundamental metrics from yfinance API
        public decimal PEGRatio { get; set; }
        public decimal PriceToBook { get; set; }
        public decimal PriceToSales { get; set; }
        public decimal DebtToEquity { get; set; }
        public decimal ReturnOnEquity { get; set; }
        public decimal FreeCashFlowYield { get; set; }
        public decimal Beta { get; set; }
        public decimal EnterpriseValue { get; set; }
        public decimal RevenueGrowth { get; set; }
        public decimal EarningsGrowth { get; set; }
        public long SharesOutstanding { get; set; }
        public decimal FreeCashflow { get; set; }
        public decimal FiftyTwoWeekHigh { get; set; }
        public decimal FiftyTwoWeekLow { get; set; }
        public string Sector { get; set; } = string.Empty;
        public string Industry { get; set; } = string.Empty;
        public string BusinessSummary { get; set; } = string.Empty;
    }

    public class TechnicalAnalysis
    {
        public decimal SMA50 { get; set; }
        public decimal SMA200 { get; set; }
        public decimal RSI { get; set; }
        public object MACD { get; set; } = new();
        public object BollingerBands { get; set; } = new();
        public decimal Volatility { get; set; }
        public string Trend { get; set; } = string.Empty;
    }

    public class ValuationMetrics
    {
        public decimal PERatio { get; set; }
        public decimal PEGRatio { get; set; }
        public decimal PriceToBook { get; set; }
        public decimal PriceToSales { get; set; }
        public decimal DebtToEquity { get; set; }
        public decimal ReturnOnEquity { get; set; }
        public decimal DividendYield { get; set; }
        public decimal FreeCashFlowYield { get; set; }
    }
    
    // Helper methods for safe JSON parsing
    private static decimal GetSafeDecimal(JsonElement element)
    {
        try
        {
            return element.ValueKind switch
            {
                JsonValueKind.Number => element.GetDecimal(),
                JsonValueKind.String when decimal.TryParse(element.GetString(), out var result) => result,
                _ => 0m
            };
        }
        catch
        {
            return 0m;
        }
    }
    
    private static long GetSafeLong(JsonElement element)
    {
        try
        {
            return element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt64(out var longVal) => longVal,
                JsonValueKind.Number => (long)element.GetDouble(), // Handle large doubles
                JsonValueKind.String when long.TryParse(element.GetString(), out var result) => result,
                _ => 0L
            };
        }
        catch
        {
            return 0L;
        }
    }
}
