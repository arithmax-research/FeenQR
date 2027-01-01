using YahooFinanceApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Core;
using RestSharp;
using System.Collections.Concurrent;
using System.Text.Json;

namespace QuantResearchAgent.Services;

public class MarketDataService
{
    private readonly ILogger<MarketDataService> _logger;
    private readonly IConfiguration _configuration;
    private readonly RestClient _binanceClient;
    private readonly RestClient _alphaVantageClient;
    private readonly AlpacaService _alpacaService;
    private readonly LeanDataService _leanDataService;
    private readonly AchestService? _achestService;
    // ...existing code...
    private readonly ConcurrentDictionary<string, MarketData> _marketDataCache = new(StringComparer.OrdinalIgnoreCase);
    // Fetch times (the bar Timestamp is the market time, NOT when we fetched, so it can't be used for TTL).
    private readonly ConcurrentDictionary<string, DateTime> _marketDataFetchedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _historicalFetchedAt = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxCacheEntries = 1000;

    private static void TrimCache<T>(ConcurrentDictionary<string, T> cache, ConcurrentDictionary<string, DateTime> fetchedAt)
    {
        if (cache.Count <= MaxCacheEntries) return;
        foreach (var key in fetchedAt.OrderBy(kv => kv.Value).Take(cache.Count - MaxCacheEntries + 100).Select(kv => kv.Key).ToList())
        {
            cache.TryRemove(key, out _);
            fetchedAt.TryRemove(key, out _);
        }
    }
    private readonly ConcurrentDictionary<string, List<MarketData>> _historicalDataCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient YahooChartClient = CreateYahooChartClient();

    private static HttpClient CreateYahooChartClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
        return client;
    }

    public MarketDataService(ILogger<MarketDataService> logger, IConfiguration configuration, AlpacaService alpacaService, LeanDataService leanDataService, AchestService? achestService = null)
    {
        _logger = logger;
        _configuration = configuration;
        _binanceClient = new RestClient("https://api.binance.com");
        _alphaVantageClient = new RestClient("https://www.alphavantage.co");
        _alpacaService = alpacaService;
        _leanDataService = leanDataService;
        _achestService = achestService;
    // ...existing code...
    }

    public async Task RefreshMarketDataAsync()
    {
        
        var symbols = new[] { "BTCUSDT", "ETHUSDT", "BNBUSDT", "ADAUSDT", "SOLUSDT" };
        var tasks = symbols.Select(symbol => RefreshSymbolDataAsync(symbol));
        
        await Task.WhenAll(tasks);
        
        _logger.LogInformation("Market data refresh completed for {SymbolCount} symbols", symbols.Length);
    }

    public async Task<MarketData?> GetMarketDataAsync(string symbol)
    {
        // Check cache first
        if (_marketDataCache.TryGetValue(symbol, out var cachedData))
        {
            // Return cached data if it's less than 1 minute old
            if (_marketDataFetchedAt.TryGetValue(symbol, out var fetchedAt) && DateTime.UtcNow - fetchedAt < TimeSpan.FromMinutes(1))
            {
                return cachedData;
            }
        }

        // Fetch fresh data
        var marketData = await FetchMarketDataAsync(symbol);
        if (marketData != null)
        {
            _marketDataCache[symbol] = marketData;
            _marketDataFetchedAt[symbol] = DateTime.UtcNow;
            TrimCache(_marketDataCache, _marketDataFetchedAt);
        }

        return marketData;
    }

    public async Task<List<MarketData>?> GetHistoricalDataAsync(string symbol, int limit = 100)
    {
        var cacheKey = $"{symbol}_{limit}";
        
        // Check cache first
        if (_historicalDataCache.TryGetValue(cacheKey, out var cachedData))
        {
            // Return cached data if it's less than 5 minutes old
            if (cachedData.Any() && _historicalFetchedAt.TryGetValue(cacheKey, out var histFetchedAt) && DateTime.UtcNow - histFetchedAt < TimeSpan.FromMinutes(5))
            {
                return cachedData;
            }
        }

        // Fetch fresh historical data
        var historicalData = await FetchHistoricalDataAsync(symbol, limit);
        if (historicalData != null)
        {
            _historicalDataCache[cacheKey] = historicalData;
            _historicalFetchedAt[cacheKey] = DateTime.UtcNow;
            TrimCache(_historicalDataCache, _historicalFetchedAt);
        }

        return historicalData;
    }

    public async Task<List<double>?> GetHistoricalReturnsAsync(string symbol, DateTime startDate, DateTime endDate)
    {
        try
        {
            var historicalData = await GetHistoricalDataAsync(symbol, 1000); // Get plenty of data
            if (historicalData == null || historicalData.Count < 2)
                return null;

            // Filter data by date range
            var filteredData = historicalData
                .Where(d => d.Timestamp >= startDate && d.Timestamp <= endDate)
                .OrderBy(d => d.Timestamp)
                .ToList();

            if (filteredData.Count < 2)
                return null;

            // Calculate daily returns
            var returns = new List<double>();
            for (int i = 1; i < filteredData.Count; i++)
            {
                var prevPrice = filteredData[i - 1].Close;
                var currPrice = filteredData[i].Close;
                if (prevPrice > 0)
                {
                    var dailyReturn = (currPrice - prevPrice) / prevPrice;
                    returns.Add(dailyReturn);
                }
            }

            return returns;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error calculating historical returns for {symbol}");
            return null;
        }
    }

    public async Task<MarketData?> GetRealTimeQuoteAsync(string symbol)
    {
        return await GetMarketDataAsync(symbol);
    }

    private async Task RefreshSymbolDataAsync(string symbol)
    {
        try
        {
            var marketData = await FetchMarketDataAsync(symbol);
            if (marketData != null)
            {
                _marketDataCache[symbol] = marketData;
                
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh market data for symbol: {Symbol}", symbol);
        }
    }

    private async Task<MarketData?> FetchMarketDataAsync(string symbol)
    {
        return await FetchMarketDataAsync(symbol, frequency: "daily");
    }
    // Overload to allow specifying frequency ("daily" or "minute")
    public async Task<MarketData?> FetchMarketDataAsync(string symbol, string frequency)
    {
        try
        {
            // Preferred source: Arithmax Chest unified API (routes to the correct
            // provider internally — Yahoo for equities, Binance for crypto, ...).
            if (_achestService != null)
            {
                var achestQuote = await _achestService.GetQuoteAsync(symbol, frequency);
                if (achestQuote != null)
                {
                    _logger.LogInformation($"Fetched market data for {symbol} from achest ({frequency})");
                    return achestQuote;
                }
            }

            // Try Binance first for crypto symbols
            if (symbol.Contains("USDT") || symbol.Contains("BTC") || symbol.Contains("ETH"))
            {
                var binanceData = await FetchBinanceDataAsync(symbol);
                if (binanceData != null) binanceData.Source = "binance";
                return binanceData;
            }
            // Try LeanDataService for local equity data first
            var leanSymbol = symbol.Trim().ToUpper();
            var hasLocalData = await _leanDataService.HasDataForSymbolAsync(leanSymbol, frequency == "minute");
            if (hasLocalData)
            {
                var bars = await _leanDataService.GetEquityBarsAsync(leanSymbol, frequency, 2);
                var latestBar = bars.LastOrDefault();
                var prevBar = bars.Count > 1 ? bars[^2] : null;
                if (latestBar != null)
                {
                    _logger.LogInformation($"Fetched market data for {symbol} from local Lean data ({frequency})");
                    double change24h = prevBar != null ? (double)(latestBar.Close - prevBar.Close) : (double)(latestBar.Close - latestBar.Open);
                    double changePercent24h = prevBar != null && prevBar.Close != 0 ? (change24h / (double)prevBar.Close) * 100 : 0;
                    return new MarketData
                    {
                        Symbol = leanSymbol,
                        Price = (double)latestBar.Close,
                        Volume = latestBar.Volume,
                        High24h = (double)latestBar.High,
                        Low24h = (double)latestBar.Low,
                        Change24h = change24h,
                        ChangePercent24h = changePercent24h,
                        Timestamp = latestBar.Time,
                        Source = "local"
                    };
                }
            }
            // Try local zip/csv files if LeanData is missing
            MarketData? localData = null;
            if (frequency == "minute")
            {
                localData = TryReadLatestMinuteData(symbol);
            }
            else
            {
                localData = TryReadLatestDailyData(symbol);
            }
            if (localData != null)
            {
                _logger.LogInformation($"Fetched market data for {symbol} from local {frequency} file");
                return localData;
            }

            // Try Alpaca for US stocks
            var alpacaData = await FetchAlpacaCurrentDataAsync(symbol);
            if (alpacaData != null)
            {
                _logger.LogInformation($"Fetched market data for {symbol} from Alpaca");
                return alpacaData;
            }

            // Fallback to Yahoo if Alpaca fails
            var yahooData = await FetchYahooFinanceCurrentData(symbol);
            if (yahooData != null)
            {
                _logger.LogInformation($"Fetched market data for {symbol} from Yahoo Finance (fallback)");
                return yahooData;
            }

            _logger.LogWarning($"No market data found for {symbol} (all sources failed)");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Failed to fetch market data for symbol: {symbol}");
            return null;
        }
    }

    // Helper to read latest daily data from zip/csv
    private MarketData? TryReadLatestDailyData(string symbol)
    {
        try
        {
            var basePath = "/Users/misango/codechest/ArithmaxResearchChest/data/equity/usa/daily/";
            var fileName = symbol.ToLower() + ".zip";
            var filePath = System.IO.Path.Combine(basePath, fileName);
            if (!System.IO.File.Exists(filePath)) return null;
            using (var archive = System.IO.Compression.ZipFile.OpenRead(filePath))
            {
                var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv"));
                if (entry == null) return null;
                using (var reader = new System.IO.StreamReader(entry.Open()))
                {
                    var validLines = new List<string>();
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith("#"))
                            validLines.Add(line);
                    }
                    if (validLines.Count >= 2)
                    {
                        var prevParts = validLines[validLines.Count - 2].Split(',');
                        var lastParts = validLines[validLines.Count - 1].Split(',');
                        // Assume Lean format: date,open,high,low,close,volume,...
                        var dt = DateTime.ParseExact(lastParts[0], "yyyyMMdd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                        var open = double.Parse(lastParts[1]);
                        var high = double.Parse(lastParts[2]);
                        var low = double.Parse(lastParts[3]);
                        var close = double.Parse(lastParts[4]);
                        var volume = double.Parse(lastParts[5]);
                        var prevClose = double.Parse(prevParts[4]);
                        double change24h = close - prevClose;
                        double changePercent24h = prevClose != 0 ? (change24h / prevClose) * 100 : 0;
                        return new MarketData
                        {
                            Symbol = symbol.ToUpper(),
                            Price = close,
                            Volume = volume,
                            High24h = high,
                            Low24h = low,
                            Change24h = change24h,
                            ChangePercent24h = changePercent24h,
                            Timestamp = dt,
                            Source = "local"
                        };
                    }
                    else if (validLines.Count == 1)
                    {
                        // Fallback: only one line, can't compute change
                        var parts = validLines[0].Split(',');
                        var dt = DateTime.ParseExact(parts[0], "yyyyMMdd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                        var open = double.Parse(parts[1]);
                        var high = double.Parse(parts[2]);
                        var low = double.Parse(parts[3]);
                        var close = double.Parse(parts[4]);
                        var volume = double.Parse(parts[5]);
                        return new MarketData
                        {
                            Symbol = symbol.ToUpper(),
                            Price = close,
                            Volume = volume,
                            High24h = high,
                            Low24h = low,
                            Change24h = close - open,
                            ChangePercent24h = 0,
                            Timestamp = dt,
                            Source = "local"
                        };
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error reading local daily data for {symbol}");
        }
        return null;
    }

    // Helper to read latest minute data from zip/csv
    private MarketData? TryReadLatestMinuteData(string symbol)
    {
        try
        {
            var basePath = $"/Users/misango/codechest/ArithmaxResearchChest/data/equity/usa/minute/{symbol.ToLower()}";
            if (!System.IO.Directory.Exists(basePath)) return null;
            var files = System.IO.Directory.GetFiles(basePath, "*_trade.zip").OrderByDescending(f => f).ToList();
            foreach (var file in files)
            {
                using (var archive = System.IO.Compression.ZipFile.OpenRead(file))
                {
                    var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv"));
                    if (entry == null) continue;
                    using (var reader = new System.IO.StreamReader(entry.Open()))
                    {
                        string? line;
                        string? lastLine = null;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith("#"))
                                lastLine = line;
                        }
                        if (lastLine != null)
                        {
                            var parts = lastLine.Split(',');
                            // Assume Lean format: datetime,open,high,low,close,volume,...
                            var dt = DateTime.ParseExact(parts[0], "yyyyMMdd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                            var open = double.Parse(parts[1]);
                            var high = double.Parse(parts[2]);
                            var low = double.Parse(parts[3]);
                            var close = double.Parse(parts[4]);
                            var volume = double.Parse(parts[5]);
                            return new MarketData
                            {
                                Symbol = symbol.ToUpper(),
                                Price = close,
                                Volume = volume,
                                High24h = high,
                                Low24h = low,
                                Change24h = close - open,
                                Timestamp = dt
                            };
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error reading local minute data for {symbol}");
        }
        return null;
    }

    private async Task<MarketData?> FetchBinanceDataAsync(string symbol)
    {
        try
        {
            // Get 24hr ticker statistics
            var request = new RestRequest($"/api/v3/ticker/24hr");
            request.AddParameter("symbol", symbol);
            
            var response = await _binanceClient.ExecuteAsync(request);
            if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            {
                _logger.LogWarning("Failed to fetch Binance data for {Symbol}: {Error}", symbol, response.ErrorMessage);
                return null;
            }

            var tickerData = JsonSerializer.Deserialize<BinanceTicker>(response.Content);
            if (tickerData == null)
            {
                _logger.LogWarning("Failed to deserialize Binance ticker data for {Symbol}", symbol);
                return null;
            }

            return new MarketData
            {
                Symbol = symbol,
                Price = double.Parse(tickerData.LastPrice),
                Volume = double.Parse(tickerData.Volume),
                Change24h = double.Parse(tickerData.PriceChange),
                ChangePercent24h = double.Parse(tickerData.PriceChangePercent),
                High24h = double.Parse(tickerData.HighPrice),
                Low24h = double.Parse(tickerData.LowPrice),
                Timestamp = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching Binance data for symbol: {Symbol}", symbol);
            return null;
        }
    }

    // Fetch current data from Alpaca
    private async Task<MarketData?> FetchAlpacaCurrentDataAsync(string symbol)
    {
        try
        {
            var quote = await _alpacaService.GetLatestQuoteAsync(symbol);
            if (quote == null)
                return null;

            var bars = await _alpacaService.GetHistoricalBarsAsync(symbol, 2);
            var latestBar = bars?.LastOrDefault();
            var prevBar = bars != null && bars.Count > 1 ? bars[^2] : null;

            if (latestBar == null)
                return null;

            double change24h = prevBar != null ? (double)(latestBar.Close - prevBar.Close) : (double)(latestBar.Close - latestBar.Open);
            double prevClose = prevBar != null ? (double)prevBar.Close : (double)latestBar.Open;
            double changePercent24h = prevClose != 0 ? (change24h / prevClose) * 100 : 0;

            return new MarketData
            {
                Symbol = symbol.ToUpper(),
                Price = (double)latestBar.Close,
                Close = (double)latestBar.Close,
                Volume = (double)latestBar.Volume,
                Change24h = change24h,
                ChangePercent24h = changePercent24h,
                High24h = (double)latestBar.High,
                Low24h = (double)latestBar.Low,
                Timestamp = latestBar.TimeUtc,
                Source = "Alpaca"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching current Alpaca data for symbol: {Symbol}", symbol);
            return null;
        }
    }

    // Fetch current data from Yahoo Finance
    private async Task<MarketData?> FetchYahooFinanceCurrentData(string symbol)
    {
        try
        {
            var securities = await Yahoo.Symbols(symbol).Fields(Field.RegularMarketPrice, Field.RegularMarketVolume, Field.RegularMarketDayHigh, Field.RegularMarketDayLow, Field.RegularMarketPreviousClose, Field.RegularMarketOpen, Field.RegularMarketTime).QueryAsync();
            if (securities.TryGetValue(symbol, out var sec))
            {
                double price = (double?)sec[Field.RegularMarketPrice] ?? 0;
                double prevClose = (double?)sec[Field.RegularMarketPreviousClose] ?? 0;
                double change24h = price - prevClose;
                double changePercent24h = prevClose != 0 ? (change24h / prevClose) * 100 : 0;
                return new MarketData
                {
                    Symbol = symbol.ToUpper(),
                    Price = price,
                    Volume = (double?)sec[Field.RegularMarketVolume] ?? 0,
                    High24h = (double?)sec[Field.RegularMarketDayHigh] ?? 0,
                    Low24h = (double?)sec[Field.RegularMarketDayLow] ?? 0,
                    Change24h = change24h,
                    ChangePercent24h = changePercent24h,
                    Timestamp = sec[Field.RegularMarketTime] is DateTime dt ? dt : DateTime.UtcNow,
                    Source = "yahoo"
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error fetching Yahoo Finance current data for {symbol}");
        }
        return null;
    }

    private async Task<List<MarketData>?> FetchHistoricalDataAsync(string symbol, int limit)
    {
        try
        {
            // Preferred source: Arithmax Chest unified API.
            if (_achestService != null)
            {
                var achestData = await _achestService.GetHistoricalDataAsync(symbol, limit, "daily");
                if (achestData != null && achestData.Any())
                {
                    _logger.LogInformation($"Fetched historical data for {symbol} from achest ({achestData.Count} bars)");
                    return achestData;
                }
            }

            if (symbol.Contains("USDT", StringComparison.OrdinalIgnoreCase))
            {
                var binance = await FetchBinanceHistoricalDataAsync(symbol, limit);
                if (binance != null && binance.Any()) return binance;
                var yahooCrypto = await FetchYahooFinanceHistoricalData(symbol.Replace("USDT", "-USD", StringComparison.OrdinalIgnoreCase), limit);
                if (yahooCrypto != null && yahooCrypto.Any()) return yahooCrypto;
                return null;
            }
            else
            {
                // Live Yahoo Finance v8 daily bars (works for equities, ETFs, indices, FX, crypto — no broker keys needed)
                var yahooData = await FetchYahooFinanceHistoricalData(symbol, limit);
                if (yahooData != null && yahooData.Any())
                {
                    return yahooData;
                }

                // Fallback to Alpaca if configured
                var alpacaData = await FetchAlpacaHistoricalDataAsync(symbol, limit);
                if (alpacaData != null && alpacaData.Any())
                {
                    return alpacaData;
                }

                // Final fallback to local data
                var data = FetchStockHistoricalData(symbol, limit);
                if (data != null && data.Any())
                {
                    var now = DateTime.UtcNow;
                    var fiveYearsAgo = now.AddYears(-5);
                    data = data.Where(d => d.Timestamp < now.AddMinutes(-1) && d.Timestamp >= fiveYearsAgo)
                               .OrderBy(d => d.Timestamp)
                               .TakeLast(limit)
                               .ToList();
                    return data;
                }

                _logger.LogWarning($"No historical data found for {symbol} from any source");
                return null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Failed to fetch historical data for symbol: {symbol}");
            return null;
        }
    }

    // Live historical daily bars via Yahoo Finance v8 chart API (reliable, no API key required)
    private async Task<List<MarketData>?> FetchYahooFinanceHistoricalData(string symbol, int limit)
    {
        try
        {
            var yahooSym = symbol.Trim().ToUpperInvariant().Replace('.', '-');
            var range = limit > 1250 ? "10y" : limit > 500 ? "5y" : limit > 250 ? "2y" : "1y";
            var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSym)}?range={range}&interval=1d";
            using var resp = await YahooChartClient.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Yahoo v8 chart returned HTTP {Status} for {Symbol}", (int)resp.StatusCode, yahooSym);
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("chart", out var chartEl) ||
                !chartEl.TryGetProperty("result", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            var res = results[0];
            if (!res.TryGetProperty("timestamp", out var tsArr) ||
                !res.TryGetProperty("indicators", out var indEl) ||
                !indEl.TryGetProperty("quote", out var qArr) ||
                qArr.GetArrayLength() == 0)
            {
                return null;
            }

            var quote = qArr[0];
            quote.TryGetProperty("open", out var opens);
            quote.TryGetProperty("high", out var highs);
            quote.TryGetProperty("low", out var lows);
            quote.TryGetProperty("close", out var closes);
            quote.TryGetProperty("volume", out var vols);

            var data = new List<MarketData>();
            int len = tsArr.GetArrayLength();
            for (int i = 0; i < len; i++)
            {
                if (closes.ValueKind != JsonValueKind.Array || i >= closes.GetArrayLength() || closes[i].ValueKind != JsonValueKind.Number)
                    continue;
                double close = closes[i].GetDouble();
                if (close <= 0) continue;
                double open = opens.ValueKind == JsonValueKind.Array && i < opens.GetArrayLength() && opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDouble() : close;
                double high = highs.ValueKind == JsonValueKind.Array && i < highs.GetArrayLength() && highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDouble() : Math.Max(open, close);
                double low = lows.ValueKind == JsonValueKind.Array && i < lows.GetArrayLength() && lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDouble() : Math.Min(open, close);
                double vol = vols.ValueKind == JsonValueKind.Array && i < vols.GetArrayLength() && vols[i].ValueKind == JsonValueKind.Number ? vols[i].GetDouble() : 0;
                var dt = DateTimeOffset.FromUnixTimeSeconds(tsArr[i].GetInt64()).UtcDateTime;

                data.Add(new MarketData
                {
                    Symbol = symbol.ToUpperInvariant(),
                    Source = "yahoo",
                    Price = close,
                    Open = open,
                    Close = close,
                    Volume = vol,
                    High24h = high,
                    Low24h = low,
                    Change24h = close - open,
                    ChangePercent24h = open > 0 ? ((close - open) / open) * 100.0 : 0,
                    Timestamp = dt
                });
            }

            var trimmed = data.OrderBy(d => d.Timestamp).TakeLast(limit).ToList();
            _logger.LogInformation("Fetched {Count} daily bars from Yahoo v8 for {Symbol}", trimmed.Count, symbol);
            return trimmed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching Yahoo Finance v8 historical data for {Symbol}", symbol);
            return null;
        }
    }

    private async Task<List<MarketData>?> FetchBinanceHistoricalDataAsync(string symbol, int limit)
    {
        try
        {
            var request = new RestRequest("/api/v3/klines");
            request.AddParameter("symbol", symbol);
            request.AddParameter("interval", "5m"); // 5-minute intervals
            request.AddParameter("limit", limit);

            var response = await _binanceClient.ExecuteAsync(request);
            if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            {
                _logger.LogWarning("Failed to fetch Binance historical data for {Symbol}: {Error}", symbol, response.ErrorMessage);
                return null;
            }

            var klineData = JsonSerializer.Deserialize<System.Text.Json.JsonElement[][]>(response.Content);
            if (klineData == null)
            {
                _logger.LogWarning("Failed to deserialize Binance kline data for {Symbol}", symbol);
                return null;
            }

            var historicalData = new List<MarketData>();
            foreach (var kline in klineData)
            {
                // Binance can return numbers as strings, handle both types
                var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(kline[0].GetInt64()).DateTime;
                var open = ParseDoubleValue(kline[1]);
                var high = ParseDoubleValue(kline[2]);
                var low = ParseDoubleValue(kline[3]);
                var close = ParseDoubleValue(kline[4]);
                var volume = ParseDoubleValue(kline[5]);

                historicalData.Add(new MarketData
                {
                    Symbol = symbol,
                    Price = close,
                    Volume = volume,
                    High24h = high,
                    Low24h = low,
                    Timestamp = timestamp
                });
            }

            return historicalData;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching Binance historical data for symbol: {Symbol}", symbol);
            return null;
        }
    }

    private double ParseDoubleValue(System.Text.Json.JsonElement element)
    {
        try
        {
            if (element.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var stringValue = element.GetString();
                if (double.TryParse(stringValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result))
                {
                    return result;
                }
                return 0.0;
            }
            return element.GetDouble();
        }
        catch
        {
            return 0.0;
        }
    }
    
    private async Task<List<MarketData>?> FetchAlpacaHistoricalDataAsync(string symbol, int limit)
    {
        try
        {
            _logger.LogInformation("Fetching historical bars from Alpaca for {Symbol}", symbol);
            
            // Use AlpacaService to get historical data
            var days = Math.Min(limit, 730); // Max 2 years of daily data
            var bars = await _alpacaService.GetHistoricalBarsAsync(symbol, days);
            if (bars == null || !bars.Any())
            {
                _logger.LogWarning("No historical bars returned from Alpaca for {Symbol}", symbol);
                return null;
            }
            
            var historicalData = bars.Select(b => new MarketData
            {
                Symbol = symbol.ToUpper(),
                Price = (double)b.Close,
                Close = (double)b.Close,
                Volume = (double)b.Volume,
                High24h = (double)b.High,
                Low24h = (double)b.Low,
                Change24h = (double)(b.Close - b.Open),
                Timestamp = b.TimeUtc,
                Source = "Alpaca"
            }).OrderBy(d => d.Timestamp).ToList();
            
            _logger.LogInformation("Fetched {Count} bars from Alpaca for {Symbol}", historicalData.Count, symbol);
            return historicalData;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching Alpaca historical data for {Symbol}", symbol);
            return null;
        }
    }

    private List<MarketData>? FetchStockHistoricalData(string symbol, int limit)
    {
        // Try to load from local data files if available
        try
        {
            var basePath = "/home/misango/codechest/ArithmaxResearchChest/data/equity/usa/daily/";
            var fileName = symbol.ToLower() + ".zip";
            var filePath = System.IO.Path.Combine(basePath, fileName);
            if (System.IO.File.Exists(filePath))
            {
                _logger.LogInformation($"Found local data file for {symbol}: {filePath}");
                var historicalData = new List<MarketData>();
                using (var archive = System.IO.Compression.ZipFile.OpenRead(filePath))
                {
                    var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv"));
                    if (entry != null)
                    {
                        using (var stream = entry.Open())
                        using (var reader = new StreamReader(stream))
                        {
                            string? line;
                            bool isHeader = true;
                            var rows = new List<string>();
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (isHeader) { isHeader = false; continue; }
                                rows.Add(line);
                            }
                            // Take last N rows (limit)
                            foreach (var row in rows.Skip(Math.Max(0, rows.Count - limit)))
                            {
                                var parts = row.Split(',');
                                if (parts.Length < 7) continue;
                                // Lean daily: date,open,high,low,close,volume,dividends,splits
                                // Example: 20240725,200.1,202.5,199.8,201.2,123456,0,0
                                if (!DateTime.TryParseExact(parts[0], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var date))
                                    continue;
                                if (!double.TryParse(parts[1], out var open)) continue;
                                if (!double.TryParse(parts[2], out var high)) continue;
                                if (!double.TryParse(parts[3], out var low)) continue;
                                if (!double.TryParse(parts[4], out var close)) continue;
                                if (!long.TryParse(parts[5], out var volume)) continue;
                                historicalData.Add(new MarketData
                                {
                                    Symbol = symbol,
                                    Price = close,
                                    High24h = high,
                                    Low24h = low,
                                    Volume = volume,
                                    Timestamp = date,
                                    Source = "Local"
                                });
                            }
                        }
                    }
                }
                if (historicalData.Count > 0)
                    return historicalData;
                else
                    _logger.LogWarning($"No valid rows found in local data file for {symbol}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error reading local data file for {symbol}");
        }
        
        // No local data found - return null to trigger API fallback
        _logger.LogInformation($"No local data file found for {symbol}, will use API fallback");
        return null;
    }

    /// <summary>
    /// Gets historical data with Yahoo Finance fallback for corporate action analysis
    /// </summary>
    public async Task<List<MarketData>?> GetHistoricalDataWithYahooFallbackAsync(string symbol, int limit)
    {
        try
        {
            // First try local data
            var data = FetchStockHistoricalData(symbol, limit);
            if (data != null && data.Any())
            {
                // Filter: exclude the most recent minute, and only include up to 5 years ago
                var now = DateTime.UtcNow;
                var fiveYearsAgo = now.AddYears(-5);
                data = data.Where(d => d.Timestamp < now.AddMinutes(-1) && d.Timestamp >= fiveYearsAgo)
                           .OrderBy(d => d.Timestamp)
                           .TakeLast(limit)
                           .ToList();
                return data;
            }

            // Fallback to Yahoo Finance for corporate action analysis
            _logger.LogInformation($"No local data found for {symbol}, falling back to Yahoo Finance");
            return await FetchYahooFinanceHistoricalData(symbol, limit);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error fetching historical data with Yahoo fallback for {symbol}");
            return null;
        }
    }
}

// DTOs for Binance API responses
public class BinanceTicker
{
    public string Symbol { get; set; } = string.Empty;
    public string PriceChange { get; set; } = "0";
    public string PriceChangePercent { get; set; } = "0";
    public string WeightedAvgPrice { get; set; } = "0";
    public string PrevClosePrice { get; set; } = "0";
    public string LastPrice { get; set; } = "0";
    public string LastQty { get; set; } = "0";
    public string BidPrice { get; set; } = "0";
    public string AskPrice { get; set; } = "0";
    public string OpenPrice { get; set; } = "0";
    public string HighPrice { get; set; } = "0";
    public string LowPrice { get; set; } = "0";
    public string Volume { get; set; } = "0";
    public string QuoteVolume { get; set; } = "0";
    public long OpenTime { get; set; }
    public long CloseTime { get; set; }
    public long Count { get; set; }
}
