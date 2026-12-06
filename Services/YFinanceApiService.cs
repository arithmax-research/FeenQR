using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace QuantResearchAgent.Services
{
    /// <summary>
    /// Service to directly fetch data from Yahoo Finance (no Python API needed)
    /// This provides a reliable fallback for fundamental data using Yahoo cookie + crumb auth
    /// </summary>
    public class YFinanceApiService
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<YFinanceApiService> _logger;
        private readonly AchestService? _achest;

        // Shared authenticated HttpClient with cookie jar + cached crumb for Yahoo v10 quoteSummary
        private static readonly CookieContainer YahooCookies = new();
        private static readonly HttpClient YahooAuthClient = CreateYahooAuthClient();
        private static readonly SemaphoreSlim CrumbLock = new(1, 1);
        private static string? _cachedCrumb;
        private static DateTime _crumbExpiresAt = DateTime.MinValue;

        private static HttpClient CreateYahooAuthClient()
        {
            var handler = new SocketsHttpHandler
            {
                CookieContainer = YahooCookies,
                UseCookies = true,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json,text/plain,*/*");
            return client;
        }

        public YFinanceApiService(IHttpClientFactory httpClientFactory, ILogger<YFinanceApiService> logger, AchestService? achest = null)
        {
            _httpClient = httpClientFactory.CreateClient();
            _logger = logger;
            _achest = achest;

            // Set headers to mimic a browser
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        }

        /// <summary>
        /// Acquires and caches a Yahoo Finance session cookie + crumb so v10 quoteSummary succeeds without 401.
        /// </summary>
        public async Task<string?> GetYahooCrumbAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_cachedCrumb) && DateTime.UtcNow < _crumbExpiresAt)
                return _cachedCrumb;

            await CrumbLock.WaitAsync(ct);
            try
            {
                if (!forceRefresh && !string.IsNullOrEmpty(_cachedCrumb) && DateTime.UtcNow < _crumbExpiresAt)
                    return _cachedCrumb;

                try
                {
                    using var seedResp = await YahooAuthClient.GetAsync("https://fc.yahoo.com", ct);
                }
                catch
                {
                    // fc.yahoo.com intentionally returns 404 while setting the A3 session cookie
                }

                using var crumbResp = await YahooAuthClient.GetAsync("https://query1.finance.yahoo.com/v1/test/getcrumb", ct);
                if (crumbResp.IsSuccessStatusCode)
                {
                    var crumb = (await crumbResp.Content.ReadAsStringAsync(ct)).Trim();
                    if (!string.IsNullOrWhiteSpace(crumb) && !crumb.StartsWith("<"))
                    {
                        _cachedCrumb = crumb;
                        _crumbExpiresAt = DateTime.UtcNow.AddMinutes(45);
                        return _cachedCrumb;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to acquire Yahoo Finance crumb");
            }
            finally
            {
                CrumbLock.Release();
            }

            return null;
        }

        /// <summary>
        /// Executes an authenticated Yahoo Finance v10 quoteSummary request with automatic crumb acquisition and 401 retry.
        /// </summary>
        public async Task<JsonDocument?> FetchQuoteSummaryAsync(string symbol, string modules, CancellationToken ct = default)
        {
            var hosts = new[] { "query2.finance.yahoo.com", "query1.finance.yahoo.com" };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (ct.IsCancellationRequested) return null;

                var crumb = await GetYahooCrumbAsync(forceRefresh: attempt > 0, ct);
                var crumbQuery = !string.IsNullOrEmpty(crumb) ? $"&crumb={Uri.EscapeDataString(crumb)}" : string.Empty;
                var url = $"https://{hosts[attempt]}/v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?modules={Uri.EscapeDataString(modules)}{crumbQuery}";

                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqCts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var response = await YahooAuthClient.GetAsync(url, reqCts.Token);
                    if ((response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden) && attempt == 0)
                    {
                        _cachedCrumb = null;
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogDebug("Yahoo Finance quoteSummary returned {StatusCode} for {Symbol}", response.StatusCode, symbol);
                        if (attempt == 0) continue;
                        return null;
                    }

                    var content = await response.Content.ReadAsStringAsync(reqCts.Token);
                    if (string.IsNullOrWhiteSpace(content))
                        return null;

                    return JsonDocument.Parse(content);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex) when (attempt == 0)
                {
                    _logger.LogDebug("Yahoo Finance quoteSummary attempt 1 timed out/failed for {Symbol}: {Message}; retrying alternate host", symbol, ex.Message);
                    _cachedCrumb = null;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("Yahoo Finance quoteSummary failed for {Symbol}: {Message}", symbol, ex.Message);
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Executes an authenticated Yahoo Finance v7 options chain request with automatic crumb acquisition and 401 retry.
        /// </summary>
        public async Task<JsonDocument?> FetchOptionsAsync(string symbol, long? expirationDate = null, CancellationToken ct = default)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var crumb = await GetYahooCrumbAsync(forceRefresh: attempt > 0, ct);
                var queryParts = new List<string>();
                if (expirationDate.HasValue && expirationDate.Value > 0)
                    queryParts.Add($"date={expirationDate.Value}");
                if (!string.IsNullOrEmpty(crumb))
                    queryParts.Add($"crumb={Uri.EscapeDataString(crumb)}");
                var qs = queryParts.Count > 0 ? "?" + string.Join("&", queryParts) : string.Empty;
                var url = $"https://query2.finance.yahoo.com/v7/finance/options/{Uri.EscapeDataString(symbol)}{qs}";

                using var response = await YahooAuthClient.GetAsync(url, ct);
                if ((response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden) && attempt == 0)
                {
                    _cachedCrumb = null;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Yahoo Finance options returned {StatusCode} for {Symbol}", response.StatusCode, symbol);
                    return null;
                }

                var content = await response.Content.ReadAsStringAsync(ct);
                if (string.IsNullOrWhiteSpace(content))
                    return null;

                return JsonDocument.Parse(content);
            }

            return null;
        }

        /// <summary>
        /// Get fundamental data directly from Yahoo Finance (with cookie+crumb auth)
        /// </summary>
        public async Task<YFinanceFundamentals?> GetFundamentalsAsync(string symbol)
        {
            // Preferred source: Arithmax Chest (Eulerpool metrics) for individual equities.
            if (_achest != null)
            {
                try
                {
                    var metrics = await _achest.GetFinancialMetricsAsync(symbol);
                    if (metrics.HasValue && metrics.Value.ValueKind == JsonValueKind.Object)
                    {
                        return MapMetricsToYFinance(symbol, metrics.Value);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "achest fundamentals fallback for {Symbol}", symbol);
                }
            }

            try
            {
                using var jsonDoc = await FetchQuoteSummaryAsync(symbol, "defaultKeyStatistics,financialData,summaryDetail,price,assetProfile");
                if (jsonDoc == null)
                    return null;

                if (!jsonDoc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
                    !qs.TryGetProperty("result", out var results) ||
                    results.ValueKind != JsonValueKind.Array ||
                    results.GetArrayLength() == 0)
                {
                    return null;
                }

                var result = results[0];
                result.TryGetProperty("defaultKeyStatistics", out var defaultKeyStatistics);
                result.TryGetProperty("financialData", out var financialData);
                result.TryGetProperty("summaryDetail", out var summaryDetail);
                result.TryGetProperty("price", out var priceEl);
                result.TryGetProperty("assetProfile", out var assetProfile);

                var fundamentals = new YFinanceFundamentals
                {
                    Symbol = symbol,
                    CurrentPrice = GetDecimalValue(financialData, "currentPrice")
                        ?? GetDecimalValue(priceEl, "regularMarketPrice")
                        ?? GetDecimalValue(summaryDetail, "previousClose"),
                    MarketCap = GetLongValue(summaryDetail, "marketCap") ?? GetLongValue(priceEl, "marketCap"),
                    EnterpriseValue = GetLongValue(defaultKeyStatistics, "enterpriseValue"),
                    TrailingPE = GetDecimalValue(summaryDetail, "trailingPE"),
                    ForwardPE = GetDecimalValue(summaryDetail, "forwardPE") ?? GetDecimalValue(defaultKeyStatistics, "forwardPE"),
                    PegRatio = GetDecimalValue(defaultKeyStatistics, "pegRatio"),
                    PriceToBook = GetDecimalValue(defaultKeyStatistics, "priceToBook"),
                    PriceToSalesTrailing12Months = GetDecimalValue(summaryDetail, "priceToSalesTrailing12Months"),
                    DebtToEquity = GetDecimalValue(financialData, "debtToEquity"),
                    ReturnOnEquity = GetDecimalValue(financialData, "returnOnEquity"),
                    DividendYield = GetDecimalValue(summaryDetail, "dividendYield") ?? GetDecimalValue(summaryDetail, "trailingAnnualDividendYield"),
                    PayoutRatio = GetDecimalValue(summaryDetail, "payoutRatio"),
                    FreeCashflow = GetLongValue(financialData, "freeCashflow"),
                    OperatingCashflow = GetLongValue(financialData, "operatingCashflow"),
                    Beta = GetDecimalValue(summaryDetail, "beta") ?? GetDecimalValue(defaultKeyStatistics, "beta"),
                    FiftyTwoWeekHigh = GetDecimalValue(summaryDetail, "fiftyTwoWeekHigh"),
                    FiftyTwoWeekLow = GetDecimalValue(summaryDetail, "fiftyTwoWeekLow"),
                    AverageVolume = GetLongValue(summaryDetail, "averageVolume"),
                    SharesOutstanding = GetLongValue(defaultKeyStatistics, "sharesOutstanding"),
                    EarningsGrowth = GetDecimalValue(financialData, "earningsGrowth"),
                    RevenueGrowth = GetDecimalValue(financialData, "revenueGrowth"),
                    Sector = GetStringValue(assetProfile, "sector"),
                    Industry = GetStringValue(assetProfile, "industry"),
                    LongBusinessSummary = GetStringValue(assetProfile, "longBusinessSummary"),
                    Source = "yahoo"
                };

                _logger.LogDebug("Fetched Yahoo Finance fundamentals for {Symbol}: PE={PE}, MarketCap={MCap}", symbol, fundamentals.TrailingPE, fundamentals.MarketCap);
                return fundamentals;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error fetching Yahoo Finance data for {Symbol}", symbol);
                return null;
            }
        }

        private static string? GetStringValue(JsonElement element, string propertyName)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propertyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
            return null;
        }

        private decimal? GetDecimalValue(JsonElement element, string propertyName)
        {
            try
            {
                if (element.TryGetProperty(propertyName, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Object && prop.TryGetProperty("raw", out var raw))
                    {
                        return raw.GetDecimal();
                    }
                    else if (prop.ValueKind == JsonValueKind.Number)
                    {
                        return prop.GetDecimal();
                    }
                }
            }
            catch { }
            return null;
        }

        private long? GetLongValue(JsonElement element, string propertyName)
        {
            try
            {
                if (element.TryGetProperty(propertyName, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Object && prop.TryGetProperty("raw", out var raw))
                    {
                        return raw.GetInt64();
                    }
                    else if (prop.ValueKind == JsonValueKind.Number)
                    {
                        return prop.GetInt64();
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Check if Yahoo Finance is accessible
        /// </summary>
        public async Task<bool> IsHealthyAsync()
        {
            try
            {
                // Prefer achest health when available.
                if (_achest != null)
                {
                    return await _achest.IsHealthyAsync();
                }
                var response = await _httpClient.GetAsync("https://finance.yahoo.com");
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Maps an achest Eulerpool financial-metrics JSON object onto YFinance fundamentals.</summary>
        private static YFinanceFundamentals MapMetricsToYFinance(string symbol, JsonElement m)
        {
            static JsonElement? Sub(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
                    ? v : (JsonElement?)null;

            static decimal? Dec(JsonElement? el, string name)
            {
                if (!el.HasValue || !el.Value.TryGetProperty(name, out var v)) return null;
                return v.ValueKind switch
                {
                    JsonValueKind.Number => (decimal)v.GetDouble(),
                    JsonValueKind.String when decimal.TryParse(v.GetString(), out var d) => d,
                    _ => null
                };
            }

            static long? Lng(JsonElement? el, string name)
            {
                if (!el.HasValue || !el.Value.TryGetProperty(name, out var v)) return null;
                return v.ValueKind switch
                {
                    JsonValueKind.Number => (long)v.GetDouble(),
                    JsonValueKind.String when long.TryParse(v.GetString(), out var l) => l,
                    _ => null
                };
            }

            var valuation = Sub(m, "valuation");
            var profitability = Sub(m, "profitability");
            var perShare = Sub(m, "perShare");
            var growth = Sub(m, "growth");
            var other = Sub(m, "other");

            return new YFinanceFundamentals
            {
                Symbol = symbol,
                TrailingPE = Dec(valuation, "pe"),
                PriceToBook = Dec(valuation, "pb"),
                MarketCap = Lng(valuation, "marketCap"),
                EnterpriseValue = Lng(valuation, "enterpriseValue"),
                ReturnOnEquity = Dec(profitability, "roe"),
                DividendYield = Dec(perShare, "dividendYield"),
                EarningsGrowth = Dec(growth, "earningsGrowth3Y"),
                RevenueGrowth = Dec(growth, "revenueGrowth3Y"),
                SharesOutstanding = Lng(other, "shares")
            };
        }
    }

    public class YFinanceFundamentals
    {
        [JsonPropertyName("symbol")]
        public string? Symbol { get; set; }

        [JsonPropertyName("currentPrice")]
        public decimal? CurrentPrice { get; set; }

        [JsonPropertyName("marketCap")]
        public long? MarketCap { get; set; }

        [JsonPropertyName("enterpriseValue")]
        public long? EnterpriseValue { get; set; }

        [JsonPropertyName("trailingPE")]
        public decimal? TrailingPE { get; set; }

        [JsonPropertyName("forwardPE")]
        public decimal? ForwardPE { get; set; }

        [JsonPropertyName("pegRatio")]
        public decimal? PegRatio { get; set; }

        [JsonPropertyName("priceToBook")]
        public decimal? PriceToBook { get; set; }

        [JsonPropertyName("priceToSalesTrailing12Months")]
        public decimal? PriceToSalesTrailing12Months { get; set; }

        [JsonPropertyName("debtToEquity")]
        public decimal? DebtToEquity { get; set; }

        [JsonPropertyName("returnOnEquity")]
        public decimal? ReturnOnEquity { get; set; }

        [JsonPropertyName("dividendYield")]
        public decimal? DividendYield { get; set; }

        [JsonPropertyName("payoutRatio")]
        public decimal? PayoutRatio { get; set; }

        [JsonPropertyName("freeCashflow")]
        public long? FreeCashflow { get; set; }

        [JsonPropertyName("operatingCashflow")]
        public long? OperatingCashflow { get; set; }

        [JsonPropertyName("revenueGrowth")]
        public decimal? RevenueGrowth { get; set; }

        [JsonPropertyName("earningsGrowth")]
        public decimal? EarningsGrowth { get; set; }

        [JsonPropertyName("sharesOutstanding")]
        public long? SharesOutstanding { get; set; }

        [JsonPropertyName("beta")]
        public decimal? Beta { get; set; }

        [JsonPropertyName("fiftyTwoWeekHigh")]
        public decimal? FiftyTwoWeekHigh { get; set; }

        [JsonPropertyName("fiftyTwoWeekLow")]
        public decimal? FiftyTwoWeekLow { get; set; }

        [JsonPropertyName("averageVolume")]
        public long? AverageVolume { get; set; }

        [JsonPropertyName("sector")]
        public string? Sector { get; set; }

        [JsonPropertyName("industry")]
        public string? Industry { get; set; }

        [JsonPropertyName("longBusinessSummary")]
        public string? LongBusinessSummary { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }
    }
}
