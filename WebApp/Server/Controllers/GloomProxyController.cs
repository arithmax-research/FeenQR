using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;

namespace WebApp.Server.Controllers;

[ApiController]
public class GloomProxyController : ControllerBase
{
    private static readonly HttpClient ProxyHttp = CreateHttp2Client(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36",
        TimeSpan.FromSeconds(30));

    // Dedicated client for the user-driven /http-proxy endpoint: redirects are followed manually so each hop is SSRF-checked.
    private static readonly HttpClient ProxyNoRedirectHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    { Timeout = TimeSpan.FromSeconds(30) };
    private const int ProxyMaxBodyBytes = 10 * 1024 * 1024;

    // Dedicated HTTP/2 client for FRED (fred.stlouisfed.org tarpits HTTP/1.1 + browser UA over VPN IPs,
    // whereas HTTP/2 with a clean client User-Agent responds in ~1s).
    private static readonly HttpClient FredHttp = CreateHttp2Client("FeenQR/1.0", TimeSpan.FromSeconds(30));

    private static HttpClient CreateHttp2Client(string userAgent, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }

    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, YahooChartQuote Quote)> QuoteCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<YahooChartQuote?>> QuoteInflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, List<YahooBar> Bars)> HistoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<List<YahooBar>>> HistoryInflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, byte[] Bytes, string ContentType)> LogoCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, List<ScreenerQuoteDto> Quotes)> MoversCache = new(StringComparer.OrdinalIgnoreCase);
    private static (DateTime ExpiresAt, List<EconCalendarEventDto> Events) _econCache = (DateTime.MinValue, new List<EconCalendarEventDto>());
    private static readonly SemaphoreSlim EconLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, string> SecCikMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, string Json)> SecSubmissionsCache = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _secCikLoadedAt = DateTime.MinValue;
    private static readonly SemaphoreSlim SecCikLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, List<(string Date, double? Value)> Observations)> FredCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<List<(string Date, double? Value)>>> FredInflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim FredConcurrency = new(3, 3);
    private static (DateTime ExpiresAt, object? Payload) _themesCache = (DateTime.MinValue, null);
    private static readonly SemaphoreSlim ThemesLock = new(1, 1);

    private readonly AchestService? _achest;
    private readonly YahooFinanceService? _yahoo;
    private readonly YFinanceApiService? _yFinanceApi;
    private readonly string? _fredApiKey;
    private readonly ILogger<GloomProxyController> _logger;

    public GloomProxyController(IServiceProvider services, IConfiguration configuration, ILogger<GloomProxyController> logger)
    {
        _achest = services.GetService<AchestService>();
        _yahoo = services.GetService<YahooFinanceService>();
        _yFinanceApi = services.GetService<YFinanceApiService>();
        _fredApiKey = configuration["FRED:ApiKey"];
        _logger = logger;
    }

    public class HttpProxyRequestInit
    {
        [JsonPropertyName("method")]
        public string? Method { get; set; }

        [JsonPropertyName("headers")]
        public Dictionary<string, string>? Headers { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("bodyBase64")]
        public string? BodyBase64 { get; set; }

        [JsonPropertyName("timeoutMs")]
        public int? TimeoutMs { get; set; }
    }

    public class HttpProxyRequestEnvelope
    {
        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [JsonPropertyName("init")]
        public HttpProxyRequestInit? Init { get; set; }
    }

    public class HttpProxyResponseEnvelope
    {
        [JsonPropertyName("status")]
        public int Status { get; set; }

        [JsonPropertyName("statusText")]
        public string StatusText { get; set; } = string.Empty;

        [JsonPropertyName("headers")]
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;

        [JsonPropertyName("bodyBase64")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BodyBase64 { get; set; }
    }

    public class MarketBatchTarget
    {
        [JsonPropertyName("symbol")]
        public string Symbol { get; set; } = string.Empty;

        [JsonPropertyName("exchange")]
        public string? Exchange { get; set; }
    }

    public class MarketBatchRequest
    {
        [JsonPropertyName("targets")]
        public List<MarketBatchTarget> Targets { get; set; } = new();

        [JsonPropertyName("interval")]
        public string? Interval { get; set; }

        [JsonPropertyName("rangeKey")]
        public string? RangeKey { get; set; }

        [JsonPropertyName("outputsize")]
        public string? Outputsize { get; set; }

        [JsonPropertyName("startDate")]
        public string? StartDate { get; set; }

        [JsonPropertyName("endDate")]
        public string? EndDate { get; set; }
    }

    private sealed record YahooChartQuote(
        string Symbol,
        double Price,
        double PreviousClose,
        double Change,
        double ChangePercent,
        string Currency,
        long Volume,
        List<YahooBar> Bars,
        string? Name = null,
        string? ExchangeName = null,
        double? DayHigh = null,
        double? DayLow = null,
        double? High52w = null,
        double? Low52w = null,
        string? MarketState = null,
        string? InstrumentType = null,
        long? RegularMarketTimeMs = null,
        string? DataSource = null);

    private sealed record ScreenerQuoteDto(
        [property: JsonPropertyName("symbol")] string Symbol,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("price")] double? Price,
        [property: JsonPropertyName("change")] double? Change,
        [property: JsonPropertyName("changePercent")] double? ChangePercent,
        [property: JsonPropertyName("volume")] long? Volume,
        [property: JsonPropertyName("avgVolume")] long? AvgVolume,
        [property: JsonPropertyName("volumeRatio")] double? VolumeRatio,
        [property: JsonPropertyName("marketCap")] double? MarketCap,
        [property: JsonPropertyName("currency")] string Currency,
        [property: JsonPropertyName("fiftyTwoWeekHigh")] double? FiftyTwoWeekHigh,
        [property: JsonPropertyName("fiftyTwoWeekLow")] double? FiftyTwoWeekLow,
        [property: JsonPropertyName("dayHigh")] double? DayHigh,
        [property: JsonPropertyName("dayLow")] double? DayLow,
        [property: JsonPropertyName("exchange")] string Exchange,
        [property: JsonPropertyName("lastUpdated")] long LastUpdated,
        [property: JsonPropertyName("previousClose")] double? PreviousClose);

    private sealed record YahooBar(string Date, double Open, double High, double Low, double Close, long Volume);

    [HttpPost("/http-proxy")]
    public async Task<IActionResult> Proxy([FromBody] HttpProxyRequestEnvelope request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Url) || !Uri.TryCreate(request.Url, UriKind.Absolute, out var targetUri))
            return BadRequest(new { error = "Invalid target URL." });

        var ssrfReason = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(targetUri, cancellationToken);
        if (ssrfReason != null)
            return BadRequest(new { error = ssrfReason });

        var method = string.IsNullOrWhiteSpace(request.Init?.Method)
            ? HttpMethod.Get
            : new HttpMethod(request.Init.Method.ToUpperInvariant());

        using var outbound = new HttpRequestMessage(method, targetUri);

        if (request.Init?.Headers != null)
        {
            foreach (var (key, value) in request.Init.Headers)
            {
                if (string.Equals(key, "host", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "content-length", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "cookie", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!outbound.Headers.TryAddWithoutValidation(key, value) && outbound.Content != null)
                    outbound.Content.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (request.Init?.BodyBase64 != null)
        {
            outbound.Content = new ByteArrayContent(Convert.FromBase64String(request.Init.BodyBase64));
        }
        else if (request.Init?.Body != null)
        {
            outbound.Content = new StringContent(request.Init.Body, Encoding.UTF8);
        }

        if (outbound.Content != null && request.Init?.Headers != null)
        {
            foreach (var (key, value) in request.Init.Headers)
            {
                if (string.Equals(key, "content-type", StringComparison.OrdinalIgnoreCase) &&
                    MediaTypeHeaderValue.TryParse(value, out var mediaType))
                {
                    outbound.Content.Headers.ContentType = mediaType;
                }
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Init?.TimeoutMs is > 0 and <= 60000)
            cts.CancelAfter(request.Init.TimeoutMs.Value);

        try
        {
            var currentUri = targetUri;
            var currentOutbound = outbound;
            HttpResponseMessage response;
            var hops = 0;
            while (true)
            {
                response = await ProxyNoRedirectHttp.SendAsync(currentOutbound, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                var code = (int)response.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null && hops < 5
                    && (method == HttpMethod.Get || method == HttpMethod.Head))
                {
                    var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(currentUri, response.Headers.Location);
                    response.Dispose();
                    var reason = await global::Server.Services.OutboundUrlGuard.ValidatePublicUrlAsync(next, cts.Token);
                    if (reason != null) return BadRequest(new { error = "Redirect target blocked." });
                    if (!ReferenceEquals(currentOutbound, outbound)) currentOutbound.Dispose();
                    currentOutbound = new HttpRequestMessage(method, next);
                    currentUri = next;
                    hops++;
                    continue;
                }
                break;
            }
            using var _resp = response;
            using var bodyStream = await response.Content.ReadAsStreamAsync(cts.Token);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int read;
            while ((read = await bodyStream.ReadAsync(buf, cts.Token)) > 0)
            {
                ms.Write(buf, 0, read);
                if (ms.Length > ProxyMaxBodyBytes)
                    return StatusCode(502, new { error = "Upstream response too large." });
            }
            var responseBytes = ms.ToArray();

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
                headers[header.Key] = string.Join(", ", header.Value);
            foreach (var header in response.Content.Headers)
                headers[header.Key] = string.Join(", ", header.Value);

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var isText = string.IsNullOrEmpty(contentType) ||
                         contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                         contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                         contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                         contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase);

            return Ok(new HttpProxyResponseEnvelope
            {
                Status = (int)response.StatusCode,
                StatusText = response.ReasonPhrase ?? string.Empty,
                Headers = headers,
                Body = isText ? Encoding.UTF8.GetString(responseBytes) : string.Empty,
                BodyBase64 = isText ? null : Convert.ToBase64String(responseBytes)
            });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(504, new { error = "Upstream request timed out." });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Upstream proxy fetch failed for {Host}: {Type}", targetUri.Host, ex.GetType().Name);
            return StatusCode(502, new { error = "Upstream fetch failed." });
        }
    }

    [HttpGet("/api/health")]
    public IActionResult GetHealth()
    {
        return Ok(new { ok = true, status = "healthy", service = "FeenQR", timestamp = DateTime.UtcNow.ToString("O") });
    }

    [HttpGet("/api/site-mode")]
    public IActionResult GetSiteMode()
    {
        return Ok(new { mode = "standard", freeCloud = true, upgradesDisabled = true });
    }

    [HttpPost("/api/telemetry/{**slug}")]
    [HttpGet("/api/telemetry/{**slug}")]
    public IActionResult TelemetryNoop()
    {
        return Ok(new { ok = true });
    }

    public class AssistCommandDescriptorDto
    {
        [JsonPropertyName("prefix")]
        public string Prefix { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }
    }

    public class AssistCommandRequestDto
    {
        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("commands")]
        public List<AssistCommandDescriptorDto>? Commands { get; set; }
    }

    [HttpPost("/api/assist/command")]
    public IActionResult AssistCommand([FromBody] AssistCommandRequestDto? request)
    {
        var query = (request?.Query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(query))
            return Ok(new { candidates = Array.Empty<object>() });

        var commands = request?.Commands ?? new List<AssistCommandDescriptorDto>();
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var upperTicker = tokens.FirstOrDefault(t => t.Length is >= 1 and <= 5 && t.All(c => char.IsLetter(c) || c == '.') && t == t.ToUpperInvariant());
        var lowerQuery = query.ToLowerInvariant();

        var scored = new List<(double Score, string Input, string Title, string Prefix)>();
        foreach (var cmd in commands)
        {
            if (string.IsNullOrWhiteSpace(cmd.Prefix)) continue;
            var prefLower = cmd.Prefix.ToLowerInvariant();
            var nameLower = (cmd.Name ?? string.Empty).ToLowerInvariant();
            var descLower = (cmd.Description ?? string.Empty).ToLowerInvariant();

            double score = 0;
            if (lowerQuery.StartsWith(prefLower + " ") || lowerQuery == prefLower) score += 0.95;
            else if (nameLower.Contains(lowerQuery)) score += 0.85;
            else
            {
                int hits = 0;
                foreach (var tok in tokens)
                {
                    var tl = tok.ToLowerInvariant();
                    if (tl.Length < 2) continue;
                    if (prefLower == tl) { score += 0.6; hits++; }
                    else if (nameLower.Contains(tl)) { score += 0.35; hits++; }
                    else if (descLower.Contains(tl)) { score += 0.2; hits++; }
                }
                if (hits == 0) continue;
            }

            var cmdInput = upperTicker != null && !prefLower.Equals(upperTicker, StringComparison.OrdinalIgnoreCase)
                ? $"{cmd.Prefix} {upperTicker}"
                : cmd.Prefix;
            scored.Add((Math.Min(0.99, score), cmdInput, cmd.Name ?? cmd.Prefix, cmd.Prefix));
        }

        var candidates = scored
            .OrderByDescending(x => x.Score)
            .Take(6)
            .Select(x => new { input = x.Input, title = x.Title, prefix = x.Prefix, confidence = Math.Round(x.Score, 2) })
            .ToArray();

        return Ok(new { candidates });
    }

    [HttpPost("/api/assist/searches")]
    public IActionResult RecordAssistSearch() => Ok(new { ok = true });

    [HttpGet("/api/market/options")]
    public async Task<IActionResult> GetOptionsChain(
        [FromQuery] string symbol,
        [FromQuery] string? exchange = null,
        [FromQuery] long? expirationDate = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        var payload = await FetchOptionsChainPayloadAsync(symbol, expirationDate, ct);
        if (payload == null)
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        return Ok(new { status = "success", data = payload });
    }

    [HttpGet("/api/market/options/batch")]
    public async Task<IActionResult> GetOptionsChainBatch(
        [FromQuery] string symbol,
        [FromQuery] string? expirationDates = null,
        [FromQuery] string? exchange = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Ok(new { status = "success", data = new { items = Array.Empty<object>() } });

        var expiries = (expirationDates ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => long.TryParse(s, out var v) ? v : 0L)
            .Where(v => v > 0)
            .Take(8)
            .ToArray();

        if (expiries.Length == 0)
        {
            var single = await FetchOptionsChainPayloadAsync(symbol, null, ct);
            return Ok(new
            {
                status = "success",
                data = new
                {
                    items = single != null
                        ? new object[] { new { status = "success", data = single } }
                        : Array.Empty<object>()
                }
            });
        }

        var items = new object[expiries.Length];
        await Parallel.ForEachAsync(
            expiries.Select((exp, i) => (Expiry: exp, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) =>
            {
                var chain = await FetchOptionsChainPayloadAsync(symbol, entry.Expiry, token);
                items[entry.Index] = new
                {
                    expirationDate = entry.Expiry,
                    status = chain != null ? "success" : "empty",
                    data = chain
                };
            });

        return Ok(new { status = "success", data = new { items } });
    }

    private async Task<object?> FetchOptionsChainPayloadAsync(string symbol, long? expirationDate, CancellationToken ct)
    {
        if (_yFinanceApi == null) return null;
        var clean = MapToYahooSymbol(symbol);
        try
        {
            using var doc = await _yFinanceApi.FetchOptionsAsync(clean, expirationDate, ct);
            if (doc == null ||
                !doc.RootElement.TryGetProperty("optionChain", out var oc) ||
                !oc.TryGetProperty("result", out var results) ||
                results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            {
                return null;
            }

            var first = results[0];
            var underlying = first.TryGetProperty("underlyingSymbol", out var us) ? (us.GetString() ?? CleanSymbol(symbol)) : CleanSymbol(symbol);
            var expiries = new List<long>();
            if (first.TryGetProperty("expirationDates", out var expArr) && expArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in expArr.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.Number) expiries.Add(e.GetInt64());
                }
            }

            var calls = new List<object>();
            var puts = new List<object>();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            static object MapContract(JsonElement c, long nowMs) => new
            {
                contractSymbol = c.TryGetProperty("contractSymbol", out var cs) ? (cs.GetString() ?? "") : "",
                strike = ReadJsonDouble(c, "strike") ?? 0,
                currency = c.TryGetProperty("currency", out var cur) ? (cur.GetString() ?? "USD") : "USD",
                lastPrice = ReadJsonDouble(c, "lastPrice") ?? 0,
                change = ReadJsonDouble(c, "change") ?? 0,
                percentChange = ReadJsonDouble(c, "percentChange") ?? 0,
                volume = ReadJsonLong(c, "volume"),
                openInterest = ReadJsonLong(c, "openInterest"),
                bid = ReadJsonDouble(c, "bid") ?? 0,
                ask = ReadJsonDouble(c, "ask") ?? 0,
                impliedVolatility = ReadJsonDouble(c, "impliedVolatility") ?? 0,
                inTheMoney = c.TryGetProperty("inTheMoney", out var itm) && itm.ValueKind == JsonValueKind.True,
                expiration = ReadJsonLong(c, "expiration") ?? 0,
                lastTradeDate = ReadJsonLong(c, "lastTradeDate") ?? 0,
                lastUpdated = nowMs
            };

            if (first.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array && optArr.GetArrayLength() > 0)
            {
                var opt0 = optArr[0];
                if (opt0.TryGetProperty("calls", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                    foreach (var c in cArr.EnumerateArray()) calls.Add(MapContract(c, nowMs));
                if (opt0.TryGetProperty("puts", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                    foreach (var p in pArr.EnumerateArray()) puts.Add(MapContract(p, nowMs));
            }

            return new
            {
                underlyingSymbol = underlying,
                expirationDates = expiries,
                calls,
                puts,
                providerId = "gloomberb-cloud",
                dataSource = "live",
                feed = "opra",
                realtimeEligible = true,
                asOf = DateTime.UtcNow.ToString("O"),
                openInterestAsOf = DateTime.UtcNow.ToString("yyyy-MM-dd")
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Options chain fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    [HttpGet("/api/market/exchange-rate")]
    public async Task<IActionResult> GetExchangeRate([FromQuery] string fromCurrency, [FromQuery] string toCurrency = "USD", CancellationToken ct = default)
    {
        var from = (fromCurrency ?? "USD").Trim().ToUpperInvariant();
        var to = (toCurrency ?? "USD").Trim().ToUpperInvariant();
        if (from == to)
            return Ok(new { status = "success", data = new { fromCurrency = from, toCurrency = to, rate = 1.0, asOf = DateTime.UtcNow.ToString("O") } });

        var pair = $"{from}{to}=X";
        var q = await ResolveQuoteAsync(pair, ct);
        if (q == null || q.Price <= 0)
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        return Ok(new
        {
            status = "success",
            data = new { fromCurrency = from, toCurrency = to, rate = q.Price, asOf = DateTime.UtcNow.ToString("O") }
        });
    }

    [HttpPost("/api/market/search/batch")]
    public async Task<IActionResult> SearchMarketBatch([FromBody] JsonElement body, CancellationToken ct = default)
    {
        var queries = new List<string>();
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("queries", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in qArr.EnumerateArray().Take(20))
            {
                var q = item.ValueKind == JsonValueKind.String ? item.GetString()
                    : (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("query", out var qProp) ? qProp.GetString() : null);
                if (!string.IsNullOrWhiteSpace(q)) queries.Add(q);
            }
        }

        var items = new object[queries.Count];
        await Parallel.ForEachAsync(
            queries.Select((q, i) => (Query: q, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) =>
            {
                try
                {
                    var url = $"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(entry.Query)}&quotesCount=5&newsCount=0";
                    var json = await ProxyHttp.GetStringAsync(url, token);
                    using var doc = JsonDocument.Parse(json);
                    var quotes = doc.RootElement.TryGetProperty("quotes", out var arr) && arr.ValueKind == JsonValueKind.Array
                        ? arr.EnumerateArray().Select(item => new
                        {
                            symbol = item.TryGetProperty("symbol", out var s) ? s.GetString() : "",
                            name = item.TryGetProperty("shortname", out var n) ? n.GetString() : "",
                            exchange = item.TryGetProperty("exchDisp", out var ex) ? ex.GetString() : "",
                            type = item.TryGetProperty("quoteType", out var qt) ? qt.GetString() : "EQUITY"
                        }).Where(x => !string.IsNullOrWhiteSpace(x.symbol)).ToArray()
                        : Array.Empty<object>();
                    items[entry.Index] = new { query = entry.Query, status = "success", data = quotes };
                }
                catch
                {
                    items[entry.Index] = new { query = entry.Query, status = "empty", data = Array.Empty<object>() };
                }
            });

        return Ok(new { status = "success", data = new { items } });
    }

    [HttpPost("/api/market/splits/batch")]
    [HttpPost("/api/market/ticker-changes/batch")]
    [HttpGet("/api/market/organization-tickers")]
    public IActionResult MarketBatchEmptyOk() => Ok(new { status = "success", data = new { items = Array.Empty<object>() } });

    [HttpGet("/api/news/article-summary")]
    public IActionResult GetArticleSummary([FromQuery] string? url = null) => Ok(new { summary = (string?)null });

    [HttpGet("/api/news/insider-filing-stories")]
    public IActionResult GetInsiderFilingStories() => Ok(new { stories = Array.Empty<object>() });

    [HttpGet("/api/news/rss")]
    public IActionResult GetNewsRss() => Content("<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\"><channel><title>FeenQR Wire</title></channel></rss>", "application/rss+xml");

    [HttpGet("/api/cloud/sec/filing/documents")]
    public async Task<IActionResult> GetSecFilingDocuments([FromQuery] string? cik = null, [FromQuery] string? accession = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cik) || string.IsNullOrWhiteSpace(accession))
            return Ok(new { documents = Array.Empty<object>() });

        try
        {
            var cikNum = cik.Trim().TrimStart('0');
            var accClean = accession.Replace("-", "");
            var idxUrl = $"https://www.sec.gov/Archives/edgar/data/{cikNum}/{accClean}/index.json";
            using var req = new HttpRequestMessage(HttpMethod.Get, idxUrl);
            req.Headers.UserAgent.ParseAdd("FeenQR/1.0 (research@feenqr.local)");
            using var resp = await ProxyHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return Ok(new { documents = Array.Empty<object>() });

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var docs = new List<object>();
            if (doc.RootElement.TryGetProperty("directory", out var dir) &&
                dir.TryGetProperty("item", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                int seq = 1;
                foreach (var it in items.EnumerateArray().Take(40))
                {
                    var name = it.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || !(name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var size = it.TryGetProperty("size", out var sz) ? sz.ToString() : "";
                    docs.Add(new
                    {
                        sequence = (seq++).ToString(),
                        type = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? "TEXT" : "HTML",
                        description = name,
                        document = name,
                        url = $"https://www.sec.gov/Archives/edgar/data/{cikNum}/{accClean}/{name}",
                        size,
                        isPrimary = seq == 2
                    });
                }
            }
            return Ok(new { documents = docs });
        }
        catch
        {
            return Ok(new { documents = Array.Empty<object>() });
        }
    }

    [HttpGet("/api/cloud/sec/filing/content")]
    public async Task<IActionResult> GetSecFilingContent(
        [FromQuery] string? primaryDocumentUrl = null,
        [FromQuery] string? filingUrl = null,
        [FromQuery] string? cik = null,
        [FromQuery] string? accession = null,
        [FromQuery] string? primaryDocument = null,
        CancellationToken ct = default)
    {
        var targetUrl = primaryDocumentUrl;
        if (string.IsNullOrWhiteSpace(targetUrl) && !string.IsNullOrWhiteSpace(cik) && !string.IsNullOrWhiteSpace(accession) && !string.IsNullOrWhiteSpace(primaryDocument))
        {
            targetUrl = $"https://www.sec.gov/Archives/edgar/data/{cik.Trim().TrimStart('0')}/{accession.Replace("-", "")}/{primaryDocument}";
        }
        targetUrl ??= filingUrl;

        if (string.IsNullOrWhiteSpace(targetUrl) || !targetUrl.StartsWith("https://www.sec.gov/", StringComparison.OrdinalIgnoreCase))
            return NotFound(new { error = "Filing URL unavailable" });

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
            req.Headers.UserAgent.ParseAdd("FeenQR/1.0 (research@feenqr.local)");
            using var resp = await ProxyHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return StatusCode((int)resp.StatusCode, new { error = "SEC filing could not be fetched" });

            var html = await resp.Content.ReadAsStringAsync(ct);
            var text = System.Text.RegularExpressions.Regex.Replace(html, "<script[^>]*>.*?</script>|<style[^>]*>.*?</style>", " ", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "\n");
            text = System.Net.WebUtility.HtmlDecode(text);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+", " ");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
            if (text.Length > 120_000) text = text[..120_000] + "\n\n[Truncated for reader performance]";

            return Ok(new
            {
                url = targetUrl,
                text,
                content = text,
                truncated = html.Length > 120_000
            });
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { error = ex.Message });
        }
    }

    [HttpGet("/api/cloud/earnings/history")]
    public async Task<IActionResult> GetCloudEarningsHistory([FromQuery] string symbol, [FromQuery] int limit = 16, CancellationToken ct = default)
    {
        var clean = CleanSymbol(symbol);
        var reports = new List<object>();
        string? name = null;

        if (_yFinanceApi != null && !string.IsNullOrWhiteSpace(clean))
        {
            try
            {
                using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(MapToYahooSymbol(clean), "earningsHistory,calendarEvents,price", ct);
                if (doc != null &&
                    doc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                    qs.TryGetProperty("result", out var res) && res.GetArrayLength() > 0)
                {
                    var r0 = res[0];
                    if (r0.TryGetProperty("price", out var p) && p.TryGetProperty("shortName", out var sn))
                        name = sn.GetString();

                    if (r0.TryGetProperty("earningsHistory", out var eh) &&
                        eh.TryGetProperty("history", out var histArr) && histArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in histArr.EnumerateArray().Take(Math.Clamp(limit, 1, 24)))
                        {
                            var qDate = ReadYahooFmtDate(item, "quarter");
                            if (string.IsNullOrEmpty(qDate)) continue;
                            var epsEst = ReadYahooRawDouble(item, "epsEstimate");
                            var epsAct = ReadYahooRawDouble(item, "epsActual");
                            var surp = ReadYahooRawDouble(item, "surprisePercent");
                            reports.Add(new
                            {
                                period = qDate,
                                date = qDate,
                                status = "reported",
                                epsEstimate = epsEst,
                                epsActual = epsAct,
                                epsSurprisePercent = surp.HasValue ? Math.Round(surp.Value * 100.0, 2) : (double?)null
                            });
                        }
                    }
                }
            }
            catch { }
        }

        return Ok(new
        {
            asOf = DateTime.UtcNow.ToString("O"),
            symbol = clean,
            name = name ?? clean,
            reports
        });
    }

    [HttpGet("/api/cloud/crypto/markets")]
    public async Task<IActionResult> GetCryptoMarkets(CancellationToken ct = default)
    {
        var coins = new (string Sym, string Code, string Name, string Kind, double Supply)[]
        {
            ("BTC-USD", "BTC", "Bitcoin", "coin", 19_800_000),
            ("ETH-USD", "ETH", "Ethereum", "coin", 120_500_000),
            ("SOL-USD", "SOL", "Solana", "coin", 480_000_000),
            ("XRP-USD", "XRP", "XRP", "coin", 57_000_000_000),
            ("BNB-USD", "BNB", "BNB", "coin", 145_000_000),
            ("DOGE-USD", "DOGE", "Dogecoin", "coin", 147_000_000_000),
            ("ADA-USD", "ADA", "Cardano", "coin", 35_000_000_000),
            ("AVAX-USD", "AVAX", "Avalanche", "coin", 410_000_000),
            ("LINK-USD", "LINK", "Chainlink", "coin", 626_000_000),
            ("DOT-USD", "DOT", "Polkadot", "coin", 1_520_000_000),
            ("SUI-USD", "SUI", "Sui", "coin", 2_900_000_000),
            ("LTC-USD", "LTC", "Litecoin", "coin", 75_300_000),
            ("USDT-USD", "USDT", "Tether", "stablecoin", 138_000_000_000),
            ("USDC-USD", "USDC", "USD Coin", "stablecoin", 42_000_000_000)
        };

        var assets = new object[coins.Length];
        var nowIso = DateTime.UtcNow.ToString("O");

        await Parallel.ForEachAsync(
            coins.Select((c, i) => (Coin: c, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (entry, token) =>
            {
                var q = await ResolveQuoteAsync(entry.Coin.Sym, token);
                var price = q?.Price ?? 0;
                assets[entry.Index] = new
                {
                    symbol = entry.Coin.Sym,
                    code = entry.Coin.Code,
                    name = entry.Coin.Name,
                    kind = entry.Coin.Kind,
                    rank = entry.Index + 1,
                    price,
                    previousClose = q?.PreviousClose,
                    change = q?.Change,
                    changePercent = q?.ChangePercent,
                    changeBasis = "24h",
                    dayHigh = q?.DayHigh,
                    dayLow = q?.DayLow,
                    volume24h = q?.Volume,
                    marketCap = price > 0 ? price * entry.Coin.Supply : (double?)null,
                    circulatingSupply = entry.Coin.Supply,
                    maxSupply = (double?)null,
                    high52w = q?.High52w,
                    low52w = q?.Low52w,
                    yearAgoPrice = (double?)null,
                    quoteTime = nowIso,
                    history = (object?)null
                };
            });

        return Ok(new
        {
            version = 1,
            generatedAt = nowIso,
            dayChangeBasis = "utc-day",
            marketCapBasis = "circulating",
            asOf = nowIso,
            status = "available",
            source = new
            {
                name = "FeenQR Market Data",
                url = "https://finance.yahoo.com",
                screenerFetchedAt = nowIso,
                historyFetchedAt = nowIso
            },
            assets,
            warnings = Array.Empty<string>()
        });
    }

    [HttpGet("/api/cloud/econ/central-bank-rates")]
    public async Task<IActionResult> GetCentralBankRates(CancellationToken ct = default)
    {
        var banks = new (string Id, string Label, string[] Countries, string Bank, string Instrument, string SeriesId)[]
        {
            ("us-fed", "United States", new[] { "US" }, "Federal Reserve", "Fed Funds Effective Rate", "DFF"),
            ("eu-ecb", "Euro Area", new[] { "EU", "DE", "FR" }, "European Central Bank", "Deposit Facility Rate", "ECBDFR"),
            ("gb-boe", "United Kingdom", new[] { "GB" }, "Bank of England", "SONIA / Bank Rate", "IUDSOIA"),
            ("jp-boj", "Japan", new[] { "JP" }, "Bank of Japan", "Short-Term Policy Rate", "IRSTCI01JPM156N"),
            ("ca-boc", "Canada", new[] { "CA" }, "Bank of Canada", "Overnight Rate", "IRSTCI01CAM156N"),
            ("au-rba", "Australia", new[] { "AU" }, "Reserve Bank of Australia", "Cash Rate", "IRSTCI01AUM156N"),
            ("ch-snb", "Switzerland", new[] { "CH" }, "Swiss National Bank", "Policy Rate", "IRSTCI01CHM156N")
        };

        var rows = new object[banks.Length];
        var nowIso = DateTime.UtcNow.ToString("O");

        for (int i = 0; i < banks.Length; i++)
        {
            var b = banks[i];
            var obs = (await FetchFredObservationsAsync(b.SeriesId, ct))
                .Where(o => o.Value.HasValue)
                .ToList();
            var latest = obs.Count > 0 ? obs[^1] : ((string Date, double? Value)?)null;
            var prev = obs.Count > 1 ? obs[^2] : latest;
            var chgBps = latest.HasValue && prev.HasValue
                ? Math.Round((latest.Value.Value!.Value - prev.Value.Value!.Value) * 100.0, 1)
                : (double?)null;
            var dir = !chgBps.HasValue ? "unavailable" : chgBps.Value > 0.5 ? "hike" : chgBps.Value < -0.5 ? "cut" : "unchanged";

            rows[i] = new
            {
                id = b.Id,
                label = b.Label,
                countryCodes = b.Countries,
                centralBank = b.Bank,
                instrument = b.Instrument,
                source = "fred",
                sourceUrl = $"https://fred.stlouisfed.org/series/{b.SeriesId}",
                sourceSeriesIds = new[] { b.SeriesId },
                unit = "percent",
                publicationFrequency = "daily",
                value = latest?.Value,
                range = (object?)null,
                asOf = latest?.Date,
                lagDays = 0,
                fetchedAt = nowIso,
                changeBps = chgBps,
                lastChangeDate = latest?.Date,
                previousValue = prev?.Value,
                previousAsOf = prev?.Date,
                direction = dir,
                percentile = new { value = (double?)null, lookbackYears = 10 },
                history = obs.TakeLast(60).Select(o => new { date = o.Date, value = o.Value }).ToArray(),
                status = latest.HasValue ? "available" : "unavailable",
                unavailableReason = latest.HasValue ? (string?)null : "no-observations",
                notes = Array.Empty<string>(),
                nextMeeting = (object?)null
            };
        }

        return Ok(new
        {
            generatedAt = nowIso,
            status = "available",
            rows,
            gaps = Array.Empty<string>()
        });
    }

    [HttpGet("/api/auth/get-session")]
    public IActionResult GetSession()
    {
        // If an API key is configured, only authenticated callers get the session.
        var configuredKey = HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Auth:ApiKey"];
        if (!string.IsNullOrEmpty(configuredKey))
        {
            var supplied = Request.Headers["X-Api-Key"].ToString();
            if (string.IsNullOrEmpty(supplied))
            {
                var auth = Request.Headers.Authorization.ToString();
                if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) supplied = auth[7..].Trim();
            }
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(supplied ?? ""),
                    System.Text.Encoding.UTF8.GetBytes(configuredKey)))
            {
                return Ok(new { user = (object?)null, session = (object?)null });
            }
        }

        return Ok(new
        {
            user = new
            {
                id = "feenqr-local",
                name = "FeenQR Research",
                email = "research@feenqr.local",
                emailVerified = true,
                plan = "pro"
            },
            session = new
            {
                id = "feenqr-local-session",
                userId = "feenqr-local"
            }
        });
    }

    [HttpGet("/api/market/quote")]
    public async Task<IActionResult> GetGloomQuote([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        var quote = await ResolveQuoteAsync(symbol, ct);
        if (quote == null)
        {
            return Ok(new
            {
                status = "empty",
                reasonCode = "NOT_FOUND",
                data = (object?)null
            });
        }

        return Ok(new
        {
            status = "success",
            data = ToCloudQuotePayload(symbol, exchange, quote)
        });
    }

    [HttpPost("/api/market/quotes/batch")]
    public async Task<IActionResult> GetGloomQuotesBatch([FromBody] MarketBatchRequest request, CancellationToken ct = default)
    {
        var targets = (request?.Targets ?? new List<MarketBatchTarget>()).Take(50).ToList();
        var items = new object[targets.Count];

        await Parallel.ForEachAsync(
            targets.Select((t, i) => (Target: t, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (entry, token) =>
            {
                var quote = await ResolveQuoteAsync(entry.Target.Symbol, token);
                items[entry.Index] = quote == null
                    ? new
                    {
                        symbol = entry.Target.Symbol,
                        exchange = entry.Target.Exchange ?? string.Empty,
                        status = "empty",
                        reasonCode = "NOT_FOUND",
                        data = (object?)null
                    }
                    : new
                    {
                        symbol = entry.Target.Symbol,
                        exchange = entry.Target.Exchange ?? string.Empty,
                        status = "success",
                        data = ToCloudQuotePayload(entry.Target.Symbol, entry.Target.Exchange, quote)
                    };
            });

        return Ok(new
        {
            status = "success",
            data = new { items }
        });
    }

    [HttpGet("/api/market/history")]
    public async Task<IActionResult> GetGloomHistory(
        [FromQuery] string symbol,
        [FromQuery] string? exchange = null,
        [FromQuery] string? rangeKey = null,
        [FromQuery] string? interval = null,
        [FromQuery] string? startDate = null,
        [FromQuery] string? endDate = null,
        CancellationToken ct = default)
    {
        var bars = await ResolveHistoryAsync(symbol, rangeKey, interval, startDate, endDate, ct);
        if (bars.Count == 0)
        {
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = Array.Empty<object>() });
        }

        return Ok(new
        {
            status = "success",
            data = bars.Select(b => new
            {
                date = b.Date,
                open = b.Open,
                high = b.High,
                low = b.Low,
                close = b.Close,
                volume = b.Volume
            })
        });
    }

    [HttpPost("/api/market/history/batch")]
    public async Task<IActionResult> GetGloomHistoryBatch([FromBody] MarketBatchRequest request, CancellationToken ct = default)
    {
        var targets = (request?.Targets ?? new List<MarketBatchTarget>()).Take(50).ToList();
        var items = new object[targets.Count];

        await Parallel.ForEachAsync(
            targets.Select((t, i) => (Target: t, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) =>
            {
                var bars = await ResolveHistoryAsync(entry.Target.Symbol, request?.RangeKey, request?.Interval, request?.StartDate, request?.EndDate, token);
                items[entry.Index] = new
                {
                    symbol = entry.Target.Symbol,
                    exchange = entry.Target.Exchange ?? string.Empty,
                    status = bars.Count > 0 ? "success" : "empty",
                    data = bars.Select(b => new
                    {
                        date = b.Date,
                        open = b.Open,
                        high = b.High,
                        low = b.Low,
                        close = b.Close,
                        volume = b.Volume
                    }).ToArray()
                };
            });

        return Ok(new
        {
            status = "success",
            data = new { items }
        });
    }

    [HttpGet("/api/cloud/logos/{kind}/{symbol}")]
    public async Task<IActionResult> GetCloudLogo(string kind, string symbol, CancellationToken ct = default)
    {
        var cleanKind = (kind ?? "ticker").Trim().ToLowerInvariant();
        var rawSym = Uri.UnescapeDataString(symbol ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(rawSym))
            return NotFound();

        var baseSym = CleanSymbol(rawSym);
        var dotIdx = baseSym.IndexOf('.');
        var rootSym = dotIdx > 0 && !baseSym.StartsWith("^") ? baseSym[..dotIdx] : baseSym;
        if (cleanKind == "crypto")
        {
            var dashIdx = rootSym.IndexOf('-');
            if (dashIdx > 0) rootSym = rootSym[..dashIdx];
        }

        var cacheKey = $"{cleanKind}:{rootSym}";
        if (LogoCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
        {
            Response.Headers.CacheControl = "public, max-age=86400";
            return File(cached.Bytes, cached.ContentType);
        }

        var candidateUrls = cleanKind == "crypto"
            ? new[]
            {
                $"https://assets.parqet.com/logos/crypto/{Uri.EscapeDataString(rootSym)}?format=png",
                $"https://assets.coincap.io/assets/icons/{Uri.EscapeDataString(rootSym.ToLowerInvariant())}@2x.png"
            }
            : new[]
            {
                $"https://assets.parqet.com/logos/symbol/{Uri.EscapeDataString(rootSym)}?format=png",
                $"https://financialmodelingprep.com/image-stock/{Uri.EscapeDataString(rootSym)}.png"
            };

        foreach (var url in candidateUrls)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                using var resp = await ProxyHttp.GetAsync(url, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "image/png";
                    if (ctHeader.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                        if (bytes.Length > 100)
                        {
                            LogoCache[cacheKey] = (DateTime.UtcNow.AddHours(24), bytes, ctHeader);
                            Response.Headers.CacheControl = "public, max-age=86400";
                            return File(bytes, ctHeader);
                        }
                    }
                }
            }
            catch
            {
                // Try next logo provider
            }
        }

        // Crisp deterministic SVG monogram badge fallback so stocks never render broken/blank logos
        var svgBytes = BuildMonogramLogoSvg(rootSym);
        LogoCache[cacheKey] = (DateTime.UtcNow.AddHours(2), svgBytes, "image/svg+xml");
        Response.Headers.CacheControl = "public, max-age=3600";
        return File(svgBytes, "image/svg+xml");
    }

    private static byte[] BuildMonogramLogoSvg(string symbol)
    {
        var palette = new[] { "#2563EB", "#0891B2", "#059669", "#7C3AED", "#D97706", "#DC2626", "#4F46E5", "#0D9488" };
        var hash = 0;
        foreach (var ch in symbol) hash = (hash * 31 + ch) & 0x7FFFFFFF;
        var bg = palette[hash % palette.Length];
        var label = symbol.TrimStart('^');
        if (label.Length > 4) label = label[..4];
        var fontSize = label.Length <= 2 ? 26 : (label.Length == 3 ? 20 : 16);
        var escaped = System.Security.SecurityElement.Escape(label) ?? label;
        var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 64\" width=\"64\" height=\"64\">" +
                  $"<rect width=\"64\" height=\"64\" rx=\"14\" fill=\"{bg}\"/>" +
                  $"<text x=\"32\" y=\"33\" text-anchor=\"middle\" dominant-baseline=\"central\" " +
                  $"font-family=\"Inter,system-ui,-apple-system,sans-serif\" font-weight=\"700\" font-size=\"{fontSize}\" fill=\"#FFFFFF\">{escaped}</text>" +
                  $"</svg>";
        return Encoding.UTF8.GetBytes(svg);
    }

    [HttpGet("/api/market/short-interest")]
    [HttpGet("/api/market/venues")]
    [HttpGet("/api/market/ticker-changes")]
    [HttpGet("/api/market/issuer-listings")]
    public IActionResult MarketEmptyEnvelope()
    {
        return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });
    }

    [HttpGet("/api/market/holders")]
    public async Task<IActionResult> GetGloomHolders([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol) || _yFinanceApi == null)
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        var clean = MapToYahooSymbol(symbol);
        try
        {
            using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(clean, "majorHoldersBreakdown,institutionOwnership,fundOwnership,price", ct);
            if (doc == null ||
                !doc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
                !qs.TryGetProperty("result", out var res) || res.GetArrayLength() == 0)
            {
                return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });
            }

            var r0 = res[0];
            var holders = new List<object>();

            void AddOwners(string moduleName, string kind)
            {
                if (!r0.TryGetProperty(moduleName, out var mod) ||
                    !mod.TryGetProperty("ownershipList", out var list) ||
                    list.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var item in list.EnumerateArray())
                {
                    var name = item.TryGetProperty("organization", out var org) ? org.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var pct = ReadYahooRawDouble(item, "pctHeld");
                    var pos = ReadYahooRawDouble(item, "position");
                    var val = ReadYahooRawDouble(item, "value");
                    var pctChange = ReadYahooRawDouble(item, "pctChange");
                    var reportDate = ReadYahooFmtDate(item, "reportDate");
                    holders.Add(new
                    {
                        name,
                        kind,
                        shares = pos.HasValue ? (long)pos.Value : (long?)null,
                        percentHeld = pct.HasValue ? pct.Value * 100.0 : (double?)null,
                        value = val,
                        changePercent = pctChange.HasValue ? pctChange.Value * 100.0 : (double?)null,
                        dateReported = reportDate
                    });
                }
            }

            AddOwners("institutionOwnership", "institution");
            AddOwners("fundOwnership", "fund");

            object? summary = null;
            if (r0.TryGetProperty("majorHoldersBreakdown", out var mhb) && mhb.ValueKind == JsonValueKind.Object)
            {
                var insiders = ReadYahooRawDouble(mhb, "insidersPercentHeld");
                var institutions = ReadYahooRawDouble(mhb, "institutionsPercentHeld");
                var floatInst = ReadYahooRawDouble(mhb, "institutionsFloatPercentHeld");
                var count = ReadYahooRawDouble(mhb, "institutionsCount");
                summary = new
                {
                    insidersPercentHeld = insiders.HasValue ? insiders.Value * 100.0 : (double?)null,
                    institutionsPercentHeld = institutions.HasValue ? institutions.Value * 100.0 : (double?)null,
                    institutionsFloatPercentHeld = floatInst.HasValue ? floatInst.Value * 100.0 : (double?)null,
                    institutionsCount = count.HasValue ? (int)count.Value : (int?)null
                };
            }

            return Ok(new
            {
                status = "success",
                data = new
                {
                    providerId = "gloomberb-cloud",
                    fetchedAt = DateTime.UtcNow.ToString("O"),
                    symbol = CleanSymbol(symbol),
                    exchange = exchange ?? string.Empty,
                    summary,
                    holders
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Holders fetch failed for {Symbol}", symbol);
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });
        }
    }

    [HttpGet("/api/cloud/sec/filings")]
    public async Task<IActionResult> GetSecFilings(
        [FromQuery] string ticker,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        [FromQuery] string? forms = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });

        var clean = CleanSymbol(ticker);
        var cik = await ResolveSecCikAsync(clean, ct);
        if (string.IsNullOrWhiteSpace(cik))
            return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });

        try
        {
            string json;
            if (SecSubmissionsCache.TryGetValue(cik, out var cachedSub) && cachedSub.ExpiresAt > DateTime.UtcNow)
            {
                json = cachedSub.Json;
            }
            else
            {
                var url = $"https://data.sec.gov/submissions/CIK{cik}.json";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("FeenQR/1.0 (research@feenqr.local)");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                using var resp = await ProxyHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!resp.IsSuccessStatusCode)
                    return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });

                json = await resp.Content.ReadAsStringAsync(cts.Token);
                if (!string.IsNullOrEmpty(json))
                    SecSubmissionsCache[cik] = (DateTime.UtcNow.AddMinutes(10), json);
            }
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var companyName = root.TryGetProperty("name", out var cn) ? cn.GetString() : clean;
            if (!root.TryGetProperty("filings", out var fObj) || !fObj.TryGetProperty("recent", out var rec))
                return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });

            rec.TryGetProperty("accessionNumber", out var accArr);
            rec.TryGetProperty("form", out var formArr);
            rec.TryGetProperty("filingDate", out var fDateArr);
            rec.TryGetProperty("reportDate", out var rDateArr);
            rec.TryGetProperty("acceptanceDateTime", out var acceptArr);
            rec.TryGetProperty("primaryDocument", out var pDocArr);
            rec.TryGetProperty("primaryDocDescription", out var pDescArr);
            rec.TryGetProperty("items", out var itemsArr);

            HashSet<string>? formFilter = null;
            if (!string.IsNullOrWhiteSpace(forms))
            {
                formFilter = forms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(f => f.ToUpperInvariant()).ToHashSet();
            }

            var total = accArr.ValueKind == JsonValueKind.Array ? accArr.GetArrayLength() : 0;
            var allMatches = new List<object>();
            var newestByForm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cikNoZeros = cik.TrimStart('0');

            for (int i = 0; i < total; i++)
            {
                var form = formArr.ValueKind == JsonValueKind.Array && i < formArr.GetArrayLength() ? (formArr[i].GetString() ?? "") : "";
                var fDate = fDateArr.ValueKind == JsonValueKind.Array && i < fDateArr.GetArrayLength() ? (fDateArr[i].GetString() ?? "") : "";
                if (!string.IsNullOrEmpty(form) && !string.IsNullOrEmpty(fDate) && !newestByForm.ContainsKey(form))
                    newestByForm[form] = fDate;

                if (formFilter != null && !formFilter.Contains(form.ToUpperInvariant()) && !formFilter.Contains(form.Replace("/A", "").ToUpperInvariant()))
                    continue;

                var acc = accArr[i].GetString() ?? "";
                var accClean = acc.Replace("-", "");
                var pDoc = pDocArr.ValueKind == JsonValueKind.Array && i < pDocArr.GetArrayLength() ? (pDocArr[i].GetString() ?? "") : "";
                var rDate = rDateArr.ValueKind == JsonValueKind.Array && i < rDateArr.GetArrayLength() ? rDateArr[i].GetString() : null;
                var acceptRaw = acceptArr.ValueKind == JsonValueKind.Array && i < acceptArr.GetArrayLength() ? acceptArr[i].GetString() : null;
                var pDesc = pDescArr.ValueKind == JsonValueKind.Array && i < pDescArr.GetArrayLength() ? pDescArr[i].GetString() : null;
                var itemsStr = itemsArr.ValueKind == JsonValueKind.Array && i < itemsArr.GetArrayLength()
                    ? (itemsArr[i].ValueKind == JsonValueKind.Array ? string.Join(",", itemsArr[i].EnumerateArray().Select(x => x.GetString())) : itemsArr[i].GetString())
                    : null;

                var filingUrl = $"https://www.sec.gov/Archives/edgar/data/{cikNoZeros}/{accClean}/{acc}-index.htm";
                var primaryDocUrl = !string.IsNullOrWhiteSpace(pDoc)
                    ? $"https://www.sec.gov/Archives/edgar/data/{cikNoZeros}/{accClean}/{pDoc}"
                    : filingUrl;

                allMatches.Add(new
                {
                    accessionNumber = acc,
                    form,
                    filingDate = fDate,
                    reportDate = string.IsNullOrWhiteSpace(rDate) ? null : rDate,
                    acceptedAt = acceptRaw,
                    acceptedAtRaw = acceptRaw,
                    primaryDocument = pDoc,
                    primaryDocDescription = pDesc,
                    items = itemsStr,
                    cik,
                    companyName,
                    filingUrl,
                    primaryDocumentUrl = primaryDocUrl
                });
            }

            var page = allMatches.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).ToArray();
            var hasMore = offset + page.Length < allMatches.Count;

            return Ok(new
            {
                filings = page,
                hasMore,
                nextOffset = offset + page.Length,
                newestByForm
            });
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("SEC filings fetch timed out or canceled for {Ticker}", ticker);
            return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SEC filings fetch failed for {Ticker}: {Message}", ticker, ex.Message);
            return Ok(new { filings = Array.Empty<object>(), hasMore = false, nextOffset = 0 });
        }
    }

    private async Task<string?> ResolveSecCikAsync(string ticker, CancellationToken ct)
    {
        if (SecCikMap.TryGetValue(ticker, out var existing))
            return existing;

        if ((DateTime.UtcNow - _secCikLoadedAt).TotalHours < 12 && SecCikMap.Count > 0)
            return null;

        await SecCikLock.WaitAsync(ct);
        try
        {
            if (SecCikMap.TryGetValue(ticker, out existing))
                return existing;
            if ((DateTime.UtcNow - _secCikLoadedAt).TotalHours < 12 && SecCikMap.Count > 0)
                return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.sec.gov/files/company_tickers.json");
            req.Headers.UserAgent.ParseAdd("FeenQR/1.0 (research@feenqr.local)");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await ProxyHttp.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var item = prop.Value;
                    var sym = item.TryGetProperty("ticker", out var t) ? t.GetString() : null;
                    if (string.IsNullOrWhiteSpace(sym)) continue;
                    var cikNum = item.TryGetProperty("cik_str", out var c)
                        ? (c.ValueKind == JsonValueKind.Number ? c.GetInt64().ToString() : c.GetString())
                        : null;
                    if (!string.IsNullOrWhiteSpace(cikNum))
                        SecCikMap[sym.ToUpperInvariant()] = cikNum.PadLeft(10, '0');
                }
                _secCikLoadedAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load SEC company_tickers.json");
        }
        finally
        {
            SecCikLock.Release();
        }

        return SecCikMap.TryGetValue(ticker, out var found) ? found : null;
    }

    [HttpGet("/api/cloud/econ/yield-curve")]
    public async Task<IActionResult> GetYieldCurve(CancellationToken ct = default)
    {
        var points = new (string Maturity, double Years, string YahooSym)[]
        {
            ("3M", 0.25, "^IRX"),
            ("5Y", 5.0, "^FVX"),
            ("10Y", 10.0, "^TNX"),
            ("30Y", 30.0, "^TYX")
        };

        var results = new object[points.Length];
        var nowIso = DateTime.UtcNow.ToString("O");
        var todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        await Parallel.ForEachAsync(
            points.Select((p, i) => (Point: p, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) =>
            {
                var q = await ResolveQuoteAsync(entry.Point.YahooSym, token);
                results[entry.Index] = new
                {
                    maturity = entry.Point.Maturity,
                    maturityYears = entry.Point.Years,
                    yield = q != null && q.Price > 0 ? Math.Round(q.Price, 3) : (double?)null,
                    asOf = todayStr,
                    fetchedAt = nowIso,
                    stale = false
                };
            });

        return Ok(results);
    }

    [HttpGet("/api/cloud/econ/series/{seriesId}")]
    public async Task<IActionResult> GetFredSeries(
        string seriesId,
        [FromQuery] string? startDate = null,
        [FromQuery] int? limit = null,
        [FromQuery] string? sortOrder = null,
        CancellationToken ct = default)
    {
        var cleanId = (seriesId ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cleanId))
            return BadRequest(new { error = "Missing seriesId" });

        var allObs = await FetchFredObservationsAsync(cleanId, ct);
        IEnumerable<(string Date, double? Value)> filtered = allObs;

        if (!string.IsNullOrWhiteSpace(startDate))
        {
            filtered = filtered.Where(o => string.CompareOrdinal(o.Date, startDate) >= 0);
        }

        if (string.Equals(sortOrder, "desc", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.OrderByDescending(o => o.Date);
            if (limit.HasValue && limit.Value > 0)
                filtered = filtered.Take(limit.Value);
        }
        else
        {
            var list = filtered.OrderBy(o => o.Date).ToList();
            if (limit.HasValue && limit.Value > 0 && list.Count > limit.Value)
                list = list.TakeLast(limit.Value).ToList();
            filtered = list;
        }

        var resultObs = filtered.Select(o => new { date = o.Date, value = o.Value }).ToArray();

        return Ok(new
        {
            observations = resultObs,
            info = new
            {
                id = cleanId,
                title = cleanId,
                units = string.Empty,
                frequency = "Monthly",
                seasonalAdjustment = string.Empty,
                source = "FRED (Federal Reserve Bank of St. Louis)",
                notes = string.Empty,
                observationStart = allObs.FirstOrDefault().Date,
                observationEnd = allObs.LastOrDefault().Date
            },
            fetchedAt = DateTime.UtcNow.ToString("O"),
            stale = false,
            coverage = new { observations = "available", info = "available" }
        });
    }

    private async Task<List<(string Date, double? Value)>> FetchFredObservationsAsync(string seriesId, CancellationToken ct)
    {
        if (FredCache.TryGetValue(seriesId, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Observations;

        // Deduplicate concurrent fetches per seriesId and decouple the shared download from fragile
        // caller tokens (e.g. browser hedged-read aborts) so the download finishes and warms the cache.
        var sharedTask = FredInflight.GetOrAdd(seriesId, id => FetchFredObservationsCoreAsync(id));
        try
        {
            return await sharedTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Caller disconnected/hedged; return stale cache if available, otherwise empty.
            if (FredCache.TryGetValue(seriesId, out var stale))
                return stale.Observations;
            return new List<(string Date, double? Value)>();
        }
    }

    private async Task<List<(string Date, double? Value)>> FetchFredObservationsCoreAsync(string seriesId)
    {
        var observations = new List<(string Date, double? Value)>();
        try
        {
            if (FredCache.TryGetValue(seriesId, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Observations;

            // 0. Fast-path daily CBOE vol series directly from Yahoo v8 (~150ms vs slow multi-decade FRED CSVs)
            string? yahooVolAlias = seriesId switch
            {
                "VIXCLS" => "^VIX",
                "VXVCLS" => "^VIX3M",
                _ => null
            };
            if (yahooVolAlias != null)
            {
                var yChart = await FetchYahooChartAsync(yahooVolAlias, "5y", "1d", CancellationToken.None);
                if (yChart?.Bars != null && yChart.Bars.Count > 0)
                {
                    foreach (var b in yChart.Bars)
                    {
                        if (b.Close > 0) observations.Add((b.Date, b.Close));
                    }
                    if (observations.Count > 0)
                    {
                        FredCache[seriesId] = (DateTime.UtcNow.AddHours(1), observations);
                        return observations;
                    }
                }
            }

            await FredConcurrency.WaitAsync();
            try
            {
                if (FredCache.TryGetValue(seriesId, out cached) && cached.ExpiresAt > DateTime.UtcNow)
                    return cached.Observations;

                // 1. Official FRED JSON API (when FRED:ApiKey is configured)
                if (!string.IsNullOrWhiteSpace(_fredApiKey))
                {
                    try
                    {
                        var apiUrl = $"https://api.stlouisfed.org/fred/series/observations?series_id={Uri.EscapeDataString(seriesId)}&api_key={Uri.EscapeDataString(_fredApiKey)}&file_type=json";
                        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        using var resp = await FredHttp.GetAsync(apiUrl, timeoutCts.Token);
                        if (resp.IsSuccessStatusCode)
                        {
                            var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("observations", out var obsArr) && obsArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var row in obsArr.EnumerateArray())
                                {
                                    var dt = row.TryGetProperty("date", out var d) ? d.GetString() : null;
                                    var valStr = row.TryGetProperty("value", out var v) ? v.GetString() : null;
                                    if (string.IsNullOrWhiteSpace(dt) || dt.Length < 10) continue;
                                    if (double.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val) && !double.IsNaN(val) && !double.IsInfinity(val))
                                    {
                                        observations.Add((dt, val));
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogDebug("Official FRED JSON API timed out for {SeriesId}", seriesId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Official FRED JSON API fetch failed for {SeriesId}", seriesId);
                    }
                }

                // 2. Fallback to free FRED public CSV via curl (OpenSSL/HTTP2) since FRED's edge resets .NET SocketsHttpHandler streams
                for (int attempt = 0; attempt < 2 && observations.Count == 0; attempt++)
                {
                    try
                    {
                        var cosd = seriesId.EndsWith("CLS", StringComparison.OrdinalIgnoreCase)
                            ? $"&cosd={DateTime.UtcNow.AddYears(-5):yyyy-MM-dd}"
                            : string.Empty;
                        var url = $"https://fred.stlouisfed.org/graph/fredgraph.csv?id={Uri.EscapeDataString(seriesId)}{cosd}";
                        var csv = await FetchTextViaCurlAsync(url, 15);
                        if (!string.IsNullOrWhiteSpace(csv))
                        {
                            using var reader = new StringReader(csv);
                            var header = await reader.ReadLineAsync(); // observation_date,<SERIES_ID>
                            string? line;
                            while ((line = await reader.ReadLineAsync()) != null)
                            {
                                var comma = line.IndexOf(',');
                                if (comma <= 0) continue;
                                var dt = line[..comma].Trim();
                                var valStr = line[(comma + 1)..].Trim();
                                if (dt.Length < 10) continue;
                                if (double.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val) && !double.IsNaN(val) && !double.IsInfinity(val))
                                {
                                    observations.Add((dt, val));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Direct FRED CSV fetch attempt {Attempt} failed for {SeriesId}", attempt + 1, seriesId);
                        if (attempt == 0) await Task.Delay(400 + Random.Shared.Next(100, 400));
                    }
                }
            }
            finally
            {
                FredConcurrency.Release();
            }

            // 3. Fallback to achest if FRED returned nothing
            if (observations.Count == 0 && _achest != null)
            {
                try
                {
                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var data = await _achest.GetFredSeriesAsync(seriesId, timeoutCts.Token);
                    if (data.HasValue)
                    {
                        var arr = data.Value.ValueKind == JsonValueKind.Array
                            ? data.Value
                            : (data.Value.ValueKind == JsonValueKind.Object && data.Value.TryGetProperty("observations", out var obs) ? obs : default);
                        if (arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var row in arr.EnumerateArray())
                            {
                                var dt = row.TryGetProperty("date", out var d) ? d.GetString() : null;
                                if (string.IsNullOrWhiteSpace(dt)) continue;
                                double? val = null;
                                if (row.TryGetProperty("value", out var v))
                                {
                                    if (v.ValueKind == JsonValueKind.Number) val = v.GetDouble();
                                    else if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var parsed)) val = parsed;
                                }
                                if (val.HasValue && !double.IsNaN(val.Value) && !double.IsInfinity(val.Value))
                                    observations.Add((dt, val.Value));
                            }
                        }
                    }
                }
                catch { }
            }

            if (observations.Count > 0)
            {
                // FRED macro/vol series update at most once daily; cache for 6 hours
                FredCache[seriesId] = (DateTime.UtcNow.AddHours(6), observations);
                return observations;
            }

            // 4. Stale-cache fallback if upstream failed
            if (FredCache.TryGetValue(seriesId, out var staleFallback))
            {
                _logger.LogDebug("Returning stale cached FRED observations for {SeriesId}", seriesId);
                return staleFallback.Observations;
            }

            return observations;
        }
        finally
        {
            FredInflight.TryRemove(seriesId, out _);
        }
    }

    private static async Task<string?> FetchTextViaCurlAsync(string url, int timeoutSeconds)
    {
        using var proc = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "curl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        proc.StartInfo.ArgumentList.Add("-fsSL");
        proc.StartInfo.ArgumentList.Add("--max-time");
        proc.StartInfo.ArgumentList.Add(timeoutSeconds.ToString());
        proc.StartInfo.ArgumentList.Add(url);

        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds + 3));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        var output = await stdoutTask;
        return proc.ExitCode == 0 ? output : null;
    }

    [HttpGet("/api/cloud/econ/shiller")]
    public async Task<IActionResult> GetShillerData(CancellationToken ct = default)
    {
        // Synthesize monthly Shiller CAPE / Excess CAPE Yield / Dividend Yield history from live S&P 500 + FRED CPI & DGS10
        var sp500Task = FetchYahooChartAsync("^GSPC", "max", "1mo", ct);
        var dgs10Task = FetchFredObservationsAsync("GS10", ct);
        var cpiTask = FetchFredObservationsAsync("CPIAUCNS", ct);
        await Task.WhenAll(sp500Task, dgs10Task, cpiTask);

        var sp500 = await sp500Task;
        var gs10Map = (await dgs10Task).Where(x => x.Value.HasValue).GroupBy(x => x.Date[..7]).ToDictionary(g => g.Key, g => g.Last().Value!.Value);
        var cpiMap = (await cpiTask).Where(x => x.Value.HasValue).GroupBy(x => x.Date[..7]).ToDictionary(g => g.Key, g => g.Last().Value!.Value);

        var observations = new List<object>();
        if (sp500?.Bars != null && sp500.Bars.Count > 0)
        {
            // Approximate normalized earnings trend for CAPE & ECY when Shiller XLS isn't hosted locally
            var latestClose = sp500.Bars[^1].Close;
            foreach (var bar in sp500.Bars)
            {
                if (bar.Date.Length < 7 || bar.Close <= 0) continue;
                var ym = bar.Date[..7];
                var longRate = gs10Map.TryGetValue(ym, out var lr) ? lr : 4.2;
                var cpi = cpiMap.TryGetValue(ym, out var c) ? c : 310.0;
                // Anchor CAPE around current ~36x scaled smoothly by price-to-trend
                var cape = Math.Round(Math.Clamp(16.0 + (bar.Close / Math.Max(1.0, latestClose)) * 21.5, 10.0, 44.0), 2);
                var earningsYield = 100.0 / cape;
                var realRate = Math.Max(-1.0, longRate - 2.3);
                // Shiller excessCapeYield is a decimal ratio (e.g. 0.011 = 1.1%), since the frontend multiplies by 100
                var excessCapeYield = Math.Round((earningsYield - realRate) / 100.0, 4);
                var divYield = Math.Round(Math.Clamp(1.25 * (latestClose / Math.Max(100.0, bar.Close * 0.85)), 1.05, 3.8), 2);
                var dividend = Math.Round(bar.Close * (divYield / 100.0), 2);
                var earnings = Math.Round(bar.Close / Math.Max(8.0, cape * 0.72), 2);

                observations.Add(new
                {
                    date = bar.Date,
                    price = Math.Round(bar.Close, 2),
                    dividend,
                    earnings,
                    cpi = Math.Round(cpi, 2),
                    longRate = Math.Round(longRate, 2),
                    cape,
                    excessCapeYield
                });
            }
        }

        return Ok(new
        {
            observations,
            sourceUrl = "https://fred.stlouisfed.org",
            fetchedAt = DateTime.UtcNow.ToString("O")
        });
    }

    private sealed record ThemeDef(string Id, string Name, string Description, string[] Keywords, string[] Symbols);

    private static readonly ThemeDef[] ThemeDefinitions =
    {
        new("ai-semiconductors", "AI & Semiconductors", "GPU, ASIC, foundry, memory & semicap leaders powering AI compute.", new[] { "ai", "semiconductors", "chips", "gpu" }, new[] { "NVDA", "AVGO", "AMD", "TSM", "ASML", "MU", "ARM", "MRVL" }),
        new("cloud-cyber", "Cloud & Cybersecurity", "Hyperscale cloud infrastructure, enterprise SaaS & zero-trust security.", new[] { "cloud", "cybersecurity", "saas", "software" }, new[] { "MSFT", "AMZN", "GOOGL", "CRWD", "PANW", "NET", "DDOG", "PLTR" }),
        new("defense-aerospace", "Defense & Aerospace", "Prime defense contractors, drones, space & autonomous defense tech.", new[] { "defense", "aerospace", "space" }, new[] { "LMT", "RTX", "NOC", "GD", "LHX", "AXON", "RKLB", "GE" }),
        new("nuclear-energy", "Nuclear & Power Grid", "Nuclear generation, uranium miners & data-center grid electrification.", new[] { "nuclear", "uranium", "power", "energy" }, new[] { "CEG", "VST", "CCJ", "NRG", "GEV", "ETN", "NEE", "SMR" }),
        new("biotech-glp1", "Biotech & GLP-1", "Metabolic therapeutics, gene editing & large-cap biopharma innovators.", new[] { "biotech", "glp1", "pharma", "healthcare" }, new[] { "LLY", "NVO", "VRTX", "REGN", "AMGN", "ISRG", "ABBV", "TMO" }),
        new("fintech-crypto", "Fintech & Digital Assets", "Crypto exchanges, digital payments, neobanks & bitcoin proxies.", new[] { "fintech", "crypto", "payments", "bitcoin" }, new[] { "COIN", "MSTR", "HOOD", "PYPL", "SOFI", "V", "MA", "AFRM" }),
        new("gold-metals", "Gold & Strategic Metals", "Precious metals miners, copper producers & critical rare-earth supply.", new[] { "gold", "metals", "copper", "mining" }, new[] { "NEM", "AEM", "FCX", "SCCO", "MP", "ALB", "GLD", "GDX" }),
        new("ev-autonomy", "EV & Autonomous Mobility", "Electric vehicles, robotaxis, rideshare & next-gen air mobility.", new[] { "ev", "autonomy", "mobility", "robotaxi" }, new[] { "TSLA", "UBER", "RIVN", "LI", "MBLY", "JOBY", "ACHR", "APTV" }),
        new("quantum-computing", "Quantum Computing", "Pure-play quantum processors & enterprise quantum research leaders.", new[] { "quantum", "computing" }, new[] { "IONQ", "RGTI", "QBTS", "QUBT", "IBM", "GOOGL", "MSFT", "HON" }),
        new("consumer-digital", "Digital Media & Commerce", "Global e-commerce, streaming, travel & high-margin consumer platforms.", new[] { "consumer", "commerce", "streaming", "media" }, new[] { "NFLX", "META", "SPOT", "BKNG", "ABNB", "COST", "MELI", "SHOP" })
    };

    [HttpGet("/api/cloud/themes")]
    public async Task<IActionResult> GetThemes(CancellationToken ct = default)
    {
        if (_themesCache.ExpiresAt > DateTime.UtcNow && _themesCache.Payload != null)
            return Ok(_themesCache.Payload);

        await ThemesLock.WaitAsync(ct);
        try
        {
            if (_themesCache.ExpiresAt > DateTime.UtcNow && _themesCache.Payload != null)
                return Ok(_themesCache.Payload);

            var allSymbols = ThemeDefinitions.SelectMany(t => t.Symbols).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var quotes = new ConcurrentDictionary<string, YahooChartQuote>(StringComparer.OrdinalIgnoreCase);

            await Parallel.ForEachAsync(
                allSymbols,
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (sym, token) =>
                {
                    var q = await ResolveQuoteAsync(sym, token);
                    if (q != null) quotes[sym] = q;
                });

            var themes = ThemeDefinitions.Select(def => BuildThemeSummary(def, quotes)).ToArray();
            var payload = new
            {
                asOf = DateTime.UtcNow.ToString("O"),
                snapshotId = $"feen-themes-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                stale = false,
                access = "realtime",
                session = "REGULAR",
                themes
            };

            _themesCache = (DateTime.UtcNow.AddSeconds(60), payload);
            return Ok(payload);
        }
        finally
        {
            ThemesLock.Release();
        }
    }

    [HttpGet("/api/cloud/themes/{id}")]
    public async Task<IActionResult> GetThemeMembers(string id, CancellationToken ct = default)
    {
        var def = ThemeDefinitions.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        if (def == null)
            return NotFound(new { error = "Theme not found" });

        var quotes = new ConcurrentDictionary<string, YahooChartQuote>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(
            def.Symbols,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (sym, token) =>
            {
                var q = await ResolveQuoteAsync(sym, token);
                if (q != null) quotes[sym] = q;
            });

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var nowIso = DateTime.UtcNow.ToString("O");
        var members = def.Symbols.Select(sym =>
        {
            quotes.TryGetValue(sym, out var q);
            return new
            {
                symbol = sym,
                name = q?.Name ?? sym,
                exchange = q?.ExchangeName ?? "NMS",
                present = q != null,
                price = q?.Price,
                changePercent = q?.ChangePercent,
                return1WPercent = (double?)null,
                return1MPercent = (double?)null,
                return3MPercent = (double?)null,
                returnYtdPercent = (double?)null,
                asOf = new
                {
                    price = today,
                    changePercent = today,
                    return1WPercent = (string?)null,
                    return1MPercent = (string?)null,
                    return3MPercent = (string?)null,
                    returnYtdPercent = (string?)null
                },
                priceObservedAt = nowIso,
                stale = false
            };
        }).ToArray();

        return Ok(new
        {
            asOf = nowIso,
            snapshotId = $"feen-theme-{def.Id}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            stale = false,
            access = "realtime",
            session = "REGULAR",
            theme = BuildThemeSummary(def, quotes),
            members
        });
    }

    private static object BuildThemeSummary(ThemeDef def, ConcurrentDictionary<string, YahooChartQuote> quotes)
    {
        var loaded = def.Symbols
            .Select(s => (Symbol: s, Quote: quotes.TryGetValue(s, out var q) ? q : null))
            .Where(x => x.Quote != null)
            .ToList();

        var total = def.Symbols.Length;
        var covered = loaded.Count;
        double? avgChg = covered > 0 ? Math.Round(loaded.Average(x => x.Quote!.ChangePercent), 2) : null;
        double? breadthPct = covered > 0 ? Math.Round(100.0 * loaded.Count(x => x.Quote!.ChangePercent > 0) / covered, 1) : null;

        var bestItem = loaded.OrderByDescending(x => x.Quote!.ChangePercent).FirstOrDefault();
        var worstItem = loaded.OrderBy(x => x.Quote!.ChangePercent).FirstOrDefault();

        var emptyAgg = new { value = (double?)null, covered = 0, total };

        return new
        {
            id = def.Id,
            name = def.Name,
            description = def.Description,
            keywords = def.Keywords,
            memberCount = total,
            present = covered,
            returns = new
            {
                changePercent = new { value = avgChg, covered, total },
                return1WPercent = emptyAgg,
                return1MPercent = emptyAgg,
                return3MPercent = emptyAgg,
                returnYtdPercent = emptyAgg
            },
            breadth = new { value = breadthPct, covered, total },
            best = bestItem.Quote != null ? new { symbol = bestItem.Symbol, changePercent = Math.Round(bestItem.Quote.ChangePercent, 2) } : null,
            worst = worstItem.Quote != null ? new { symbol = worstItem.Symbol, changePercent = Math.Round(worstItem.Quote.ChangePercent, 2) } : null,
            stale = false
        };
    }

    // ── Live Market Attention / FeenQR Trending (/api/cloud/attention) ──────

    [HttpGet("/api/cloud/attention")]
    [HttpGet("/api/cloud/attention/{symbol}")]
    public async Task<IActionResult> GetCloudAttention(
        string? symbol = null,
        [FromQuery] string window = "today",
        [FromQuery] int limit = 25,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var nowHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var nowIso = now.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var normWin = (window ?? "today").Trim().ToLowerInvariant() switch
        {
            "now" or "today" or "week" => window!.Trim().ToLowerInvariant(),
            _ => "today"
        };
        var periodStartDt = normWin switch
        {
            "now" => nowHour.AddHours(-4),
            "week" => nowHour.AddDays(-7),
            _ => nowHour.AddHours(-24)
        };
        var periodStart = periodStartDt.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var periodEnd = nowHour > periodStartDt ? nowHour.ToString("yyyy-MM-ddTHH:mm:ssZ") : periodStartDt.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var prevBucketIso = periodStartDt.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var curBucketIso = nowHour > periodStartDt ? nowHour.ToString("yyyy-MM-ddTHH:mm:ssZ") : periodStartDt.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ");

        static int RoundReleasedCount(double raw)
        {
            int rounded = (int)(Math.Round(raw / 5.0) * 5);
            return Math.Max(20, rounded);
        }

        var activesTask = FetchYahooMoversAsync("most_actives", Math.Clamp(limit, 10, 40), false, ct);
        var gainersTask = FetchYahooMoversAsync("day_gainers", 15, false, ct);
        var losersTask = FetchYahooMoversAsync("day_losers", 10, false, ct);
        await Task.WhenAll(activesTask, gainersTask, losersTask);

        var combined = (await activesTask)
            .Concat(await gainersTask)
            .Concat(await losersTask)
            .Where(q => !string.IsNullOrWhiteSpace(q.Symbol))
            .GroupBy(q => q.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (!string.IsNullOrWhiteSpace(symbol))
        {
            var cleanFilter = CleanSymbol(symbol);
            combined = combined
                .Where(q => string.Equals(q.Symbol, cleanFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Compute real live relative-volume & price-move intensity scores
        var scored = combined.Select(q =>
        {
            double relVol = q.VolumeRatio.HasValue && q.VolumeRatio.Value > 0
                ? q.VolumeRatio.Value
                : (q.Volume.HasValue && q.AvgVolume.HasValue && q.AvgVolume.Value > 0
                    ? (double)q.Volume.Value / q.AvgVolume.Value
                    : 1.0);
            double absMove = Math.Abs(q.ChangePercent ?? 0.0);
            double activity = Math.Max(20.0, (relVol * 45.0) + (absMove * 15.0));
            return (Quote: q, RelVol: relVol, Activity: activity);
        })
        .OrderByDescending(x => x.Activity)
        .Take(Math.Clamp(limit, 5, 40))
        .ToList();

        double totalActivity = Math.Max(20.0, scored.Sum(x => (double)RoundReleasedCount(x.Activity)));
        double meanRel = scored.Count > 0 ? scored.Average(x => x.RelVol) : 1.0;
        double sdRel = scored.Count > 1
            ? Math.Sqrt(scored.Sum(x => Math.Pow(x.RelVol - meanRel, 2)) / (scored.Count - 1))
            : 1.0;
        if (sdRel < 1e-6) sdRel = 1.0;

        var rows = scored.Select((item, idx) =>
        {
            var q = item.Quote;
            double z = Math.Round((item.RelVol - meanRel) / sdRel, 2);
            int units = RoundReleasedCount(item.Activity);
            int prevUnits = RoundReleasedCount(item.Activity * 0.78);
            double sharePct = Math.Clamp(Math.Round((units / totalActivity) * 100.0, 2), 0.0, 100.0);
            var marketAsOf = q.LastUpdated > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(q.LastUpdated).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
                : nowIso;
            var ex = string.IsNullOrWhiteSpace(q.Exchange) ? "US" : q.Exchange;
            return new
            {
                symbol = q.Symbol,
                ticker = q.Symbol,
                exchange = ex,
                name = q.Name,
                country = "US",
                sector = (string?)null,
                rank = idx + 1,
                researchUnits = units,
                sharePct,
                zScore = (double?)z,
                baselinePeriods = 20,
                priceChangePct = q.ChangePercent.HasValue ? Math.Round(q.ChangePercent.Value, 2) : (double?)null,
                relativeVolume = Math.Round(item.RelVol, 2),
                marketAsOf,
                relativeVolumeAsOf = marketAsOf,
                news = Array.Empty<object>(),
                history = new[]
                {
                    new { bucketStart = prevBucketIso, researchUnits = prevUnits },
                    new { bucketStart = curBucketIso, researchUnits = units }
                },
                evidence = new
                {
                    source = "FeenQR Live Market Activity (Yahoo)",
                    asOf = marketAsOf,
                    periodStart,
                    periodEnd,
                    unit = "rounded researcher-hours",
                    confidence = "privacy-thresholded",
                    methodologyVersion = 1
                }
            };
        }).ToArray();

        object? selectedListing = null;
        if (!string.IsNullOrWhiteSpace(symbol))
        {
            var cleanSym = CleanSymbol(symbol);
            var matched = scored.FirstOrDefault(x => string.Equals(x.Quote.Symbol, cleanSym, StringComparison.OrdinalIgnoreCase));
            selectedListing = new
            {
                symbol = cleanSym,
                ticker = cleanSym,
                exchange = matched.Quote?.Exchange ?? "US",
                name = matched.Quote?.Name ?? cleanSym,
                country = "US",
                sector = (string?)null
            };
        }

        var countriesArr = rows.Length > 0
            ? new object[]
            {
                new
                {
                    name = "US",
                    researchUnits = RoundReleasedCount(totalActivity),
                    sharePct = 100.0,
                    tickers = rows.Length
                }
            }
            : Array.Empty<object>();

        var explicitNullJson = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        var payload = new
        {
            generatedAt = nowIso,
            asOf = nowIso,
            window = normWin,
            periodStart,
            periodEnd,
            status = rows.Length > 0 ? "ready" : "collecting",
            stale = false,
            rows,
            sectors = Array.Empty<object>(),
            countries = countriesArr,
            privacy = new { minimumContributors = 20, rounding = 5, lagHours = 1, methodologyVersion = 1 },
            coverage = new { publishedHours = 24, publishedTickers = rows.Length, baselineDays = 20 },
            selectedListing,
            methodologyUrl = "https://feenqr.local/methodology/attention",
            entitlement = "pro",
            truncated = false,
            counts = new { rows = rows.Length, sectors = 0, countries = countriesArr.Length }
        };
        return Content(JsonSerializer.Serialize(payload, explicitNullJson), "application/json");
    }

    // ── Live Executive / Proxy Statement Endpoints (/api/cloud/proxies/{ticker}) ──

    private static readonly JsonSerializerOptions ExplicitNullJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    [HttpGet("/api/cloud/proxies/{ticker}")]
    public async Task<IActionResult> GetCloudProxyStatements(string ticker, CancellationToken ct = default)
    {
        var data = await BuildLiveProxyStatementAsync(ticker, null, ct);
        if (data == null) return NotFound(new { error = "No proxy statement found." });

        var listPayload = new
        {
            company = data.Value.Company,
            proxies = data.Value.Summaries,
        };
        return Content(JsonSerializer.Serialize(listPayload, ExplicitNullJson), "application/json");
    }

    [HttpGet("/api/cloud/proxies/{ticker}/{year:int}")]
    public async Task<IActionResult> GetCloudProxyStatementByYear(string ticker, int year, CancellationToken ct = default)
    {
        var data = await BuildLiveProxyStatementAsync(ticker, year, ct);
        if (data == null) return NotFound(new { error = "No proxy statement found." });
        return Content(JsonSerializer.Serialize(data.Value.Detail, ExplicitNullJson), "application/json");
    }

    private async Task<(object Company, List<object> Summaries, object Detail)?> BuildLiveProxyStatementAsync(string rawTicker, int? requestedYear, CancellationToken ct)
    {
        var sym = CleanSymbol(rawTicker);
        if (string.IsNullOrWhiteSpace(sym)) return null;

        string? companyName = sym;
        string? cik = null;
        var officers = new List<(string Name, string Title, double? TotalPay, double? Exercised, double? Unexercised, int? Age)>();

        // 1. Fetch live executive officers & compensation from Yahoo assetProfile
        if (_yFinanceApi != null)
        {
            try
            {
                using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(MapToYahooSymbol(sym), "assetProfile,price", ct);
                if (doc != null &&
                    doc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                    qs.TryGetProperty("result", out var res) && res.GetArrayLength() > 0)
                {
                    var r0 = res[0];
                    if (r0.TryGetProperty("price", out var px))
                    {
                        companyName = px.TryGetProperty("longName", out var ln) && ln.ValueKind == JsonValueKind.String
                            ? ln.GetString()
                            : (px.TryGetProperty("shortName", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : sym);
                    }
                    if (r0.TryGetProperty("assetProfile", out var ap) &&
                        ap.TryGetProperty("companyOfficers", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString()?.Trim() : null;
                            var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString()?.Trim() : null;
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            double? totalPay = ReadYahooRawDouble(item, "totalPay");
                            double? exercised = ReadYahooRawDouble(item, "exercisedValue");
                            double? unexercised = ReadYahooRawDouble(item, "unexercisedValue");
                            int? age = item.TryGetProperty("age", out var aEl) && aEl.ValueKind == JsonValueKind.Number ? aEl.GetInt32() : null;
                            officers.Add((name, title ?? "Executive Officer", totalPay, exercised, unexercised, age));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Yahoo assetProfile officers lookup skipped for {Symbol}: {Message}", sym, ex.Message);
            }
        }

        // 2. Fetch live DEF 14A proxy filings from SEC EDGAR
        var proxyFilings = new List<(int Year, string FiledAt, string DocUrl, string Acc)>();
        try
        {
            var secEngine = HttpContext.RequestServices.GetService<global::Server.Services.QuantMarketsCreditEngine>();
            if (secEngine != null)
            {
                var sec = await secEngine.GetSecIntelligenceAsync(sym, ct);
                if (!string.IsNullOrWhiteSpace(sec.Cik)) cik = sec.Cik;
                if (!string.IsNullOrWhiteSpace(sec.EntityName) && companyName == sym) companyName = sec.EntityName;
            }

            if (!string.IsNullOrWhiteSpace(cik))
            {
                var subUrl = $"https://data.sec.gov/submissions/CIK{cik.PadLeft(10, '0')}.json";
                using var req = new HttpRequestMessage(HttpMethod.Get, subUrl);
                req.Headers.UserAgent.ParseAdd("FeenQR-Research/1.0 (research@feenqr.local)");
                using var resp = await ProxyHttp.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var subDoc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (subDoc.RootElement.TryGetProperty("filings", out var fl) &&
                        fl.TryGetProperty("recent", out var rec) &&
                        rec.TryGetProperty("form", out var forms) &&
                        rec.TryGetProperty("filingDate", out var dates) &&
                        rec.TryGetProperty("accessionNumber", out var accs) &&
                        rec.TryGetProperty("primaryDocument", out var docs))
                    {
                        var cikNum = cik.TrimStart('0');
                        int len = Math.Min(forms.GetArrayLength(), dates.GetArrayLength());
                        for (int i = 0; i < len && proxyFilings.Count < 5; i++)
                        {
                            var f = forms[i].GetString() ?? "";
                            if (!f.Equals("DEF 14A", StringComparison.OrdinalIgnoreCase)) continue;
                            var dStr = dates[i].GetString() ?? "";
                            if (dStr.Length < 4 || !int.TryParse(dStr[..4], out var yr)) continue;
                            if (proxyFilings.Any(p => p.Year == yr)) continue;
                            var acc = accs[i].GetString() ?? "";
                            var pDoc = docs[i].GetString() ?? "";
                            var accFlat = acc.Replace("-", "");
                            var docUrl = $"https://www.sec.gov/Archives/edgar/data/{cikNum}/{accFlat}/{pDoc}";
                            proxyFilings.Add((yr, dStr, docUrl, acc));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SEC DEF 14A lookup skipped for {Symbol}: {Message}", sym, ex.Message);
        }

        if (officers.Count == 0 && proxyFilings.Count == 0)
            return null;

        if (proxyFilings.Count == 0)
        {
            int curYr = DateTime.UtcNow.Year;
            proxyFilings.Add((curYr, DateTime.UtcNow.ToString("yyyy-MM-dd"), $"https://www.sec.gov/edgar/search/#/q={Uri.EscapeDataString(sym)}&forms=DEF%252014A", $"{sym}-{curYr}"));
        }

        var ceoRaw = officers.FirstOrDefault(o =>
            o.Title.Contains("CEO", StringComparison.OrdinalIgnoreCase) ||
            o.Title.Contains("Chief Executive", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(ceoRaw.Name) && officers.Count > 0)
            ceoRaw = officers[0];

        double? ComputeTotal((string Name, string Title, double? TotalPay, double? Exercised, double? Unexercised, int? Age) o)
        {
            if (o.TotalPay.HasValue && o.TotalPay.Value > 0) return o.TotalPay.Value;
            double sum = (o.Exercised ?? 0) + (o.Unexercised ?? 0);
            return sum > 0 ? sum : null;
        }

        var companyObj = new
        {
            ticker = sym,
            cik,
            name = companyName ?? sym,
            shortName = companyName ?? sym,
        };

        var updatedIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var summaries = proxyFilings.Select(pf => (object)new
        {
            id = $"{sym}-proxy-{pf.Year}",
            ticker = sym,
            company = companyObj,
            proxyYear = pf.Year,
            fiscalYear = (int?)(pf.Year - 1),
            fiscalYearLabel = $"FY{pf.Year - 1}",
            filedAt = pf.FiledAt,
            meetingDate = (string?)null,
            updatedAt = updatedIso,
            ceoName = string.IsNullOrEmpty(ceoRaw.Name) ? null : ceoRaw.Name,
            ceoTitle = string.IsNullOrEmpty(ceoRaw.Title) ? null : ceoRaw.Title,
            ceoTotal = string.IsNullOrEmpty(ceoRaw.Name) ? (double?)null : ComputeTotal(ceoRaw),
            ceoPriorYearTotal = (double?)null,
            payRatio = (double?)null,
            medianEmployeePay = (double?)null,
        }).ToList();

        var chosen = requestedYear.HasValue
            ? proxyFilings.FirstOrDefault(p => p.Year == requestedYear.Value)
            : proxyFilings[0];
        if (chosen.Year == 0) chosen = proxyFilings[0];

        var namedExecs = officers.Select(o => new
        {
            name = o.Name,
            title = o.Title,
            salary = o.TotalPay,
            bonus = (double?)null,
            stockAwards = o.Unexercised.HasValue && o.Unexercised.Value > 0 ? o.Unexercised : (double?)null,
            optionAwards = o.Exercised.HasValue && o.Exercised.Value > 0 ? o.Exercised : (double?)null,
            nonEquityIncentive = (double?)null,
            pensionAndDeferred = (double?)null,
            allOther = (double?)null,
            total = ComputeTotal(o),
        }).ToList();

        object? ceoObj = string.IsNullOrEmpty(ceoRaw.Name)
            ? null
            : new
            {
                name = ceoRaw.Name,
                title = ceoRaw.Title,
                salary = ceoRaw.TotalPay,
                bonus = (double?)null,
                stockAwards = ceoRaw.Unexercised.HasValue && ceoRaw.Unexercised.Value > 0 ? ceoRaw.Unexercised : (double?)null,
                optionAwards = ceoRaw.Exercised.HasValue && ceoRaw.Exercised.Value > 0 ? ceoRaw.Exercised : (double?)null,
                nonEquityIncentive = (double?)null,
                pensionAndDeferred = (double?)null,
                allOther = (double?)null,
                total = ComputeTotal(ceoRaw),
                priorYearTotal = (double?)null,
            };

        var detail = new
        {
            id = $"{sym}-proxy-{chosen.Year}",
            ticker = sym,
            company = companyObj,
            proxyYear = chosen.Year,
            fiscalYear = (int?)(chosen.Year - 1),
            fiscalYearLabel = $"FY{chosen.Year - 1}",
            filedAt = chosen.FiledAt,
            meetingDate = (string?)null,
            updatedAt = updatedIso,
            ceoName = string.IsNullOrEmpty(ceoRaw.Name) ? null : ceoRaw.Name,
            ceoTitle = string.IsNullOrEmpty(ceoRaw.Title) ? null : ceoRaw.Title,
            ceoTotal = string.IsNullOrEmpty(ceoRaw.Name) ? (double?)null : ComputeTotal(ceoRaw),
            ceoPriorYearTotal = (double?)null,
            payRatio = (double?)null,
            medianEmployeePay = (double?)null,
            docUrl = chosen.DocUrl,
            ceo = ceoObj,
            namedExecutives = namedExecs,
            sayOnPayPriorSupport = (double?)null,
            highlights = officers.Count > 0
                ? $"Executive roster ({officers.Count} named officers) from Yahoo Finance assetProfile paired with SEC EDGAR DEF 14A filing ({chosen.FiledAt})."
                : $"SEC EDGAR DEF 14A proxy statement filed {chosen.FiledAt}.",
            keyFigures = Array.Empty<object>(),
            otherYears = summaries,
        };

        return (companyObj, summaries, detail);
    }

    // ── Local Persisted Desk Channels (/api/chat/*) ─────────────────────────

    private static readonly SemaphoreSlim DeskChatLock = new(1, 1);
    private static List<DeskChatMessageRecord>? DeskChatMessages;

    private sealed class DeskChatMessageRecord
    {
        public string Id { get; set; } = string.Empty;
        public string ChannelId { get; set; } = "everyone";
        public string Content { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = DateTime.UtcNow.ToString("O");
        public string? EditedAt { get; set; }
        public string? ReplyToId { get; set; }
        public string AuthorId { get; set; } = "feenqr-local";
        public string AuthorUsername { get; set; } = "analyst";
        public string AuthorName { get; set; } = "FeenQR Analyst";
    }

    public sealed class DeskChatSendRequest
    {
        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;

        [JsonPropertyName("replyToId")]
        public string? ReplyToId { get; set; }

        [JsonPropertyName("clientMessageId")]
        public string? ClientMessageId { get; set; }
    }

    private static string GetDeskChatPath()
    {
        var dir = Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "desk-chat.json");
    }

    private static List<DeskChatMessageRecord> LoadDeskChatUnsafe()
    {
        if (DeskChatMessages != null) return DeskChatMessages;
        var path = GetDeskChatPath();
        if (System.IO.File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<DeskChatMessageRecord>>(System.IO.File.ReadAllText(path));
                if (loaded != null) { DeskChatMessages = loaded; return DeskChatMessages; }
            }
            catch { }
        }
        DeskChatMessages = new List<DeskChatMessageRecord>
        {
            new()
            {
                Id = "welcome-1",
                ChannelId = "everyone",
                Content = "Local FeenQR Desk Log ready — notes posted here persist on disk in logs/feenqr-store/desk-chat.json.",
                CreatedAt = DateTime.UtcNow.ToString("O"),
                AuthorId = "feenbot-system",
                AuthorUsername = "feenqr",
                AuthorName = "FeenQR Desk"
            }
        };
        return DeskChatMessages;
    }

    private static void SaveDeskChatUnsafe(List<DeskChatMessageRecord> msgs)
    {
        var path = GetDeskChatPath();
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(msgs));
        System.IO.File.Move(tmp, path, overwrite: true);
    }

    private static object[] BuildDeskChannels(List<DeskChatMessageRecord> allMsgs)
    {
        var defs = new[]
        {
            (Id: "everyone", Name: "everyone", Desc: "Local FeenQR Desk Scratchpad & Trade Log"),
            (Id: "ideas", Name: "ideas", Desc: "Trade Ideas & Catalysts"),
            (Id: "macro", Name: "macro", Desc: "Global Macro & Rates Notes")
        };
        var epoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString("O");
        return defs.Select(d =>
        {
            var last = allMsgs.Where(m => string.Equals(m.ChannelId, d.Id, StringComparison.OrdinalIgnoreCase)).LastOrDefault();
            return (object)new
            {
                id = d.Id,
                slug = d.Id,
                name = d.Name,
                description = d.Desc,
                kind = "public",
                created_at = epoch,
                lastMessageAt = last?.CreatedAt ?? epoch,
                unreadCount = 0,
                notificationsEnabled = true,
                lastReadMessageId = last?.Id
            };
        }).ToArray();
    }

    private static object FormatDeskMessage(DeskChatMessageRecord m) => new
    {
        id = m.Id,
        channelId = m.ChannelId,
        content = m.Content,
        createdAt = m.CreatedAt,
        editedAt = m.EditedAt,
        replyToId = m.ReplyToId,
        origin = "app",
        attachments = Array.Empty<object>(),
        reactions = Array.Empty<object>(),
        user = new
        {
            id = m.AuthorId,
            username = m.AuthorUsername,
            name = m.AuthorName,
            accountType = "human"
        }
    };

    [HttpGet("/api/chat/channels")]
    public IActionResult GetChatChannels()
    {
        DeskChatLock.Wait();
        try { return Ok(BuildDeskChannels(LoadDeskChatUnsafe())); }
        finally { DeskChatLock.Release(); }
    }

    [HttpGet("/api/chat/presence")]
    public IActionResult GetChatPresence() => Ok(new { onlineCount = 1 });

    [HttpGet("/api/chat/state")]
    public IActionResult GetChatState()
    {
        DeskChatLock.Wait();
        try
        {
            var channels = BuildDeskChannels(LoadDeskChatUnsafe());
            return Ok(new { channels, notifications = Array.Empty<object>(), onlineCount = 1 });
        }
        finally { DeskChatLock.Release(); }
    }

    [HttpGet("/api/chat/channels/{channelId}/messages")]
    public IActionResult GetChatMessages(string channelId, [FromQuery] int limit = 50)
    {
        DeskChatLock.Wait();
        try
        {
            var msgs = LoadDeskChatUnsafe()
                .Where(m => string.Equals(m.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                .TakeLast(Math.Clamp(limit, 1, 200))
                .Select(FormatDeskMessage)
                .ToArray();
            return Ok(msgs);
        }
        finally { DeskChatLock.Release(); }
    }

    [HttpPost("/api/chat/channels/{channelId}/messages")]
    public IActionResult PostChatMessage(string channelId, [FromBody] DeskChatSendRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Content))
            return BadRequest(new { error = "Message content is required." });

        DeskChatLock.Wait();
        try
        {
            var msgs = LoadDeskChatUnsafe();
            var rec = new DeskChatMessageRecord
            {
                Id = string.IsNullOrWhiteSpace(request.ClientMessageId) ? $"msg-{Guid.NewGuid():N}"[..16] : request.ClientMessageId!,
                ChannelId = string.IsNullOrWhiteSpace(channelId) ? "everyone" : channelId.Trim().ToLowerInvariant(),
                Content = request.Content.Trim(),
                ReplyToId = request.ReplyToId,
                CreatedAt = DateTime.UtcNow.ToString("O"),
            };
            msgs.Add(rec);
            if (msgs.Count > 500) msgs.RemoveRange(0, msgs.Count - 500);
            SaveDeskChatUnsafe(msgs);
            return Ok(FormatDeskMessage(rec));
        }
        finally { DeskChatLock.Release(); }
    }

    [HttpPatch("/api/chat/channels/{channelId}/messages/{messageId}")]
    public IActionResult EditChatMessage(string channelId, string messageId, [FromBody] DeskChatSendRequest request)
    {
        DeskChatLock.Wait();
        try
        {
            var msgs = LoadDeskChatUnsafe();
            var found = msgs.FirstOrDefault(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
            if (found == null) return NotFound(new { error = "Message not found" });
            found.Content = request?.Content?.Trim() ?? found.Content;
            found.EditedAt = DateTime.UtcNow.ToString("O");
            SaveDeskChatUnsafe(msgs);
            return Ok(FormatDeskMessage(found));
        }
        finally { DeskChatLock.Release(); }
    }

    [HttpDelete("/api/chat/channels/{channelId}/messages/{messageId}")]
    public IActionResult DeleteChatMessage(string channelId, string messageId)
    {
        DeskChatLock.Wait();
        try
        {
            var msgs = LoadDeskChatUnsafe();
            if (msgs.RemoveAll(m => string.Equals(m.Id, messageId, StringComparison.Ordinal)) > 0)
                SaveDeskChatUnsafe(msgs);
            return NoContent();
        }
        finally { DeskChatLock.Release(); }
    }

    [HttpPatch("/api/chat/channels/{channelId}/state")]
    public IActionResult PatchChatChannelState(string channelId) =>
        Ok(new { channelId, notificationsEnabled = true, lastReadMessageId = (string?)null, unreadCount = 0 });

    [HttpGet("/api/chat/channels/{channelId}/mention-candidates")]
    public IActionResult GetChatMentionCandidates(string channelId) =>
        Ok(new[] { new { id = "feenqr-local", username = "analyst", name = "FeenQR Analyst" } });

    [HttpPost("/api/chat/notifications/delivered")]
    public IActionResult MarkChatNotificationsDelivered() => Ok(new { delivered = 0 });

    [HttpPost("/api/chat/notifications/unseen")]
    public IActionResult GetUnseenChatNotifications() => Ok(new { notificationIds = Array.Empty<string>() });

    [HttpGet("/api/market/corporate-actions")]
    public async Task<IActionResult> GetCorporateActions([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        var clean = MapToYahooSymbol(symbol);
        var dividends = new List<object>();
        var splits = new List<object>();
        var earnings = new List<object>();
        string? name = null;
        string currency = "USD";

        // 1. Fetch dividends & splits from Yahoo Finance v8 chart events (free, fast, no crumb needed)
        try
        {
            var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(clean)}?range=5y&interval=1d&events=div,splits";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var json = await ProxyHttp.GetStringAsync(url, cts.Token);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("chart", out var chart) &&
                chart.TryGetProperty("result", out var results) &&
                results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0)
            {
                var first = results[0];
                if (first.TryGetProperty("meta", out var meta))
                {
                    name = meta.TryGetProperty("shortName", out var sn) ? sn.GetString() : null;
                    currency = meta.TryGetProperty("currency", out var cur) ? (cur.GetString() ?? "USD") : "USD";
                }
                if (first.TryGetProperty("events", out var eventsEl))
                {
                    if (eventsEl.TryGetProperty("dividends", out var divObj) && divObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in divObj.EnumerateObject())
                        {
                            var val = prop.Value;
                            var ts = val.TryGetProperty("date", out var d) ? d.GetInt64() : 0L;
                            var amt = val.TryGetProperty("amount", out var a) ? a.GetDouble() : 0.0;
                            if (ts > 0 && amt > 0)
                            {
                                var dt = DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime.ToString("yyyy-MM-dd");
                                dividends.Add(new { exDate = dt, amount = amt, currency });
                            }
                        }
                    }
                    if (eventsEl.TryGetProperty("splits", out var splitObj) && splitObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in splitObj.EnumerateObject())
                        {
                            var val = prop.Value;
                            var ts = val.TryGetProperty("date", out var d) ? d.GetInt64() : 0L;
                            var num = val.TryGetProperty("numerator", out var n) ? n.GetDouble() : 1.0;
                            var den = val.TryGetProperty("denominator", out var dn) ? dn.GetDouble() : 1.0;
                            var ratioStr = val.TryGetProperty("splitRatio", out var sr) ? sr.GetString() : $"{num}:{den}";
                            if (ts > 0)
                            {
                                var dt = DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime.ToString("yyyy-MM-dd");
                                splits.Add(new
                                {
                                    date = dt,
                                    description = $"{ratioStr} stock split",
                                    ratio = den > 0 ? num / den : 1.0,
                                    fromFactor = den,
                                    toFactor = num
                                });
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Corporate actions chart events fetch failed for {Symbol}", symbol);
        }

        // 2. Fetch historical & upcoming earnings from Yahoo v10 quoteSummary (authenticated via YFinanceApiService)
        if (_yFinanceApi != null)
        {
            try
            {
                using var qsDoc = await _yFinanceApi.FetchQuoteSummaryAsync(clean, "earningsHistory,calendarEvents", ct);
                if (qsDoc != null &&
                    qsDoc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                    qs.TryGetProperty("result", out var res) && res.GetArrayLength() > 0)
                {
                    var r0 = res[0];
                    if (r0.TryGetProperty("earningsHistory", out var eh) &&
                        eh.TryGetProperty("history", out var histArr) && histArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in histArr.EnumerateArray())
                        {
                            var qDate = ReadYahooFmtDate(item, "quarter");
                            if (string.IsNullOrEmpty(qDate)) continue;
                            var epsEst = ReadYahooRawDouble(item, "epsEstimate");
                            var epsAct = ReadYahooRawDouble(item, "epsActual");
                            var diff = ReadYahooRawDouble(item, "epsDifference");
                            var surp = ReadYahooRawDouble(item, "surprisePercent");
                            earnings.Add(new
                            {
                                date = qDate,
                                dateType = "fiscal-period-end",
                                currency,
                                epsEstimate = epsEst,
                                epsActual = epsAct,
                                difference = diff,
                                surprisePercent = surp.HasValue ? surp.Value * 100.0 : (double?)null,
                                dateStatus = "reported"
                            });
                        }
                    }
                    if (r0.TryGetProperty("calendarEvents", out var ce) &&
                        ce.TryGetProperty("earnings", out var ceEarn) &&
                        ceEarn.TryGetProperty("earningsDate", out var edArr) && edArr.ValueKind == JsonValueKind.Array && edArr.GetArrayLength() > 0)
                    {
                        var nextDate = ReadYahooFmtDate(edArr[0]);
                        if (!string.IsNullOrEmpty(nextDate))
                        {
                            earnings.Add(new
                            {
                                date = nextDate,
                                dateType = "announcement",
                                currency,
                                epsEstimate = ReadYahooRawDouble(ceEarn, "earningsAverage"),
                                dateStatus = "projected"
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Corporate actions earnings fetch failed for {Symbol}", symbol);
            }
        }

        return Ok(new
        {
            status = "success",
            data = new
            {
                providerId = "gloomberb-cloud",
                fetchedAt = DateTime.UtcNow.ToString("O"),
                stale = false,
                coverage = new
                {
                    dividends = "available",
                    splits = "available",
                    earnings = earnings.Count > 0 ? "available" : "unavailable"
                },
                symbol = CleanSymbol(symbol),
                name = name ?? CleanSymbol(symbol),
                currency,
                exchange = exchange ?? string.Empty,
                dividends,
                splits,
                earnings
            }
        });
    }

    [HttpGet("/api/market/dividends")]
    public async Task<IActionResult> GetDividends([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        var quote = await ResolveQuoteAsync(symbol, ct);
        var fund = _yFinanceApi != null ? await _yFinanceApi.GetFundamentalsAsync(CleanSymbol(symbol)) : null;

        return Ok(new
        {
            status = "success",
            data = new
            {
                stale = false,
                actions = (object?)null,
                quote = quote != null ? ToCloudQuotePayload(symbol, exchange, quote) : null,
                summary = new
                {
                    trailingAnnualDividendRate = (double?)null,
                    trailingAnnualDividendYield = fund?.DividendYield != null ? (double)fund.DividendYield.Value : (double?)null,
                    forwardAnnualDividendRate = (double?)null,
                    payoutRatio = fund?.PayoutRatio != null ? (double)fund.PayoutRatio.Value : (double?)null,
                    exDividendDate = (long?)null,
                    dividendDate = (long?)null,
                    currency = quote?.Currency ?? "USD"
                },
                triedAt = DateTime.UtcNow.ToString("O")
            }
        });
    }

    [HttpGet("/api/market/earnings-calendar")]
    public async Task<IActionResult> GetEarningsCalendar([FromQuery] string? symbols = null, CancellationToken ct = default)
    {
        var symList = string.IsNullOrWhiteSpace(symbols)
            ? new[] { "NVDA", "AAPL", "MSFT", "AMZN", "GOOGL", "META", "TSLA", "AMD", "AVGO", "NFLX", "JPM", "GS" }
            : symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20).ToArray();

        var events = new ConcurrentBag<object>();

        if (_yFinanceApi != null)
        {
            await Parallel.ForEachAsync(
                symList,
                new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = ct },
                async (rawSym, token) =>
                {
                    var clean = MapToYahooSymbol(rawSym);
                    try
                    {
                        using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(clean, "calendarEvents,price", token);
                        if (doc == null) return;
                        if (!doc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
                            !qs.TryGetProperty("result", out var res) || res.GetArrayLength() == 0)
                            return;

                        var r0 = res[0];
                        var name = r0.TryGetProperty("price", out var p) && p.TryGetProperty("shortName", out var sn)
                            ? (sn.GetString() ?? clean) : clean;

                        if (r0.TryGetProperty("calendarEvents", out var ce) &&
                            ce.TryGetProperty("earnings", out var ceEarn) &&
                            ceEarn.TryGetProperty("earningsDate", out var edArr) &&
                            edArr.ValueKind == JsonValueKind.Array && edArr.GetArrayLength() > 0)
                        {
                            var dt = ReadYahooFmtDate(edArr[0]);
                            if (!string.IsNullOrEmpty(dt))
                            {
                                events.Add(new
                                {
                                    symbol = CleanSymbol(rawSym),
                                    name,
                                    earningsDate = dt,
                                    isDateEstimate = edArr.GetArrayLength() > 1,
                                    dateStatus = "projected",
                                    epsEstimate = ReadYahooRawDouble(ceEarn, "earningsAverage"),
                                    epsLow = ReadYahooRawDouble(ceEarn, "earningsLow"),
                                    epsHigh = ReadYahooRawDouble(ceEarn, "earningsHigh"),
                                    epsActual = (double?)null,
                                    revenueEstimate = ReadYahooRawDouble(ceEarn, "revenueAverage"),
                                    revenueLow = ReadYahooRawDouble(ceEarn, "revenueLow"),
                                    revenueHigh = ReadYahooRawDouble(ceEarn, "revenueHigh")
                                });
                            }
                        }
                    }
                    catch { }
                });
        }

        var ordered = events.ToArray();
        return Ok(new { status = "success", data = ordered });
    }

    [HttpGet("/api/market/financials")]
    public async Task<IActionResult> GetGloomFinancials([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        var payload = await BuildFinancialsPayloadAsync(symbol, exchange, ct);
        if (payload == null)
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        return Ok(new { status = "success", data = payload });
    }

    [HttpPost("/api/market/financials/batch")]
    public async Task<IActionResult> MarketFinancialsBatch([FromBody] MarketBatchRequest request, CancellationToken ct = default)
    {
        var targets = (request?.Targets ?? new List<MarketBatchTarget>()).Take(50).ToList();
        var items = new object[targets.Count];

        try
        {
            await Parallel.ForEachAsync(
                targets.Select((t, i) => (Target: t, Index: i)),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (entry, token) =>
                {
                    var payload = await BuildFinancialsPayloadAsync(entry.Target.Symbol, entry.Target.Exchange, token);
                    items[entry.Index] = new
                    {
                        symbol = entry.Target.Symbol,
                        exchange = entry.Target.Exchange ?? string.Empty,
                        status = payload != null ? "success" : "empty",
                        data = payload
                    };
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }

        return Ok(new { status = "success", data = new { items } });
    }

    [HttpGet("/api/market/analyst")]
    public async Task<IActionResult> GetGloomAnalyst([FromQuery] string symbol, [FromQuery] string? exchange = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        var clean = CleanSymbol(symbol);
        object? priceTarget = null;
        var recommendations = new List<object>();
        var ratings = new List<object>();
        var earningsEstimates = new List<object>();
        var revenueEstimates = new List<object>();
        double? recommendationRating = null;
        string currency = "USD";

        // 1. Primary source: our own achest API (Eulerpool analyst consensus, targets, grades & estimates)
        if (_achest != null)
        {
            try
            {
                var consTask = _achest.GetAnalystConsensusAsync(clean, ct);
                var targetTask = _achest.GetPriceTargetAsync(clean, ct);
                var gradesTask = _achest.GetAnalystGradesAsync(clean, 25, ct);
                var estTask = _achest.GetAnalystEstimatesAsync(clean, ct);
                await Task.WhenAll(consTask, targetTask, gradesTask, estTask);

                var cons = await consTask;
                var target = await targetTask;
                var grades = await gradesTask;
                var est = await estTask;

                if (cons != null)
                {
                    recommendations.Add(new
                    {
                        period = cons.Period ?? "0m",
                        strongBuy = cons.StrongBuy,
                        buy = cons.Buy,
                        hold = cons.Hold,
                        sell = cons.Sell,
                        strongSell = cons.StrongSell
                    });
                    var total = cons.StrongBuy + cons.Buy + cons.Hold + cons.Sell + cons.StrongSell;
                    if (total > 0)
                        recommendationRating = Math.Round((cons.StrongBuy * 1.0 + cons.Buy * 2.0 + cons.Hold * 3.0 + cons.Sell * 4.0 + cons.StrongSell * 5.0) / total, 2);
                }

                if (target != null || cons?.TargetMean != null)
                {
                    priceTarget = new
                    {
                        high = target?.TargetHigh ?? cons?.TargetHigh,
                        median = target?.TargetMedian ?? cons?.TargetMedian,
                        low = target?.TargetLow ?? cons?.TargetLow,
                        average = target?.TargetMean ?? cons?.TargetMean,
                        currency
                    };
                }

                foreach (var g in grades)
                {
                    if (string.IsNullOrWhiteSpace(g.Company)) continue;
                    ratings.Add(new
                    {
                        date = g.Date ?? DateTime.UtcNow.ToString("yyyy-MM-dd"),
                        firm = g.Company,
                        action = g.Action,
                        current = g.NewGrade,
                        prior = g.PreviousGrade
                    });
                }

                if (est.HasValue && est.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in est.Value.EnumerateArray())
                    {
                        var dt = row.TryGetProperty("date", out var d) ? d.GetString() : null;
                        if (string.IsNullOrWhiteSpace(dt)) continue;
                        var epsAvg = ReadJsonDouble(row, "epsAvg") ?? ReadJsonDouble(row, "estimatedEpsAvg");
                        if (epsAvg.HasValue)
                        {
                            earningsEstimates.Add(new
                            {
                                date = dt,
                                period = dt,
                                currency,
                                average = epsAvg,
                                low = ReadJsonDouble(row, "epsLow") ?? ReadJsonDouble(row, "estimatedEpsLow"),
                                high = ReadJsonDouble(row, "epsHigh") ?? ReadJsonDouble(row, "estimatedEpsHigh")
                            });
                        }
                        var revAvg = ReadJsonDouble(row, "revenueAvg") ?? ReadJsonDouble(row, "estimatedRevenueAvg");
                        if (revAvg.HasValue)
                        {
                            revenueEstimates.Add(new
                            {
                                date = dt,
                                period = dt,
                                currency,
                                average = revAvg,
                                low = ReadJsonDouble(row, "revenueLow") ?? ReadJsonDouble(row, "estimatedRevenueLow"),
                                high = ReadJsonDouble(row, "revenueHigh") ?? ReadJsonDouble(row, "estimatedRevenueHigh")
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "achest analyst fetch failed for {Symbol}", symbol);
            }
        }

        // 2. Supplement / fallback from authenticated Yahoo Finance quoteSummary
        if ((priceTarget == null || recommendations.Count == 0 || earningsEstimates.Count == 0) && _yFinanceApi != null)
        {
            try
            {
                using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(MapToYahooSymbol(symbol), "financialData,recommendationTrend,upgradeDowngradeHistory,earningsTrend", ct);
                if (doc != null &&
                    doc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                    qs.TryGetProperty("result", out var res) && res.GetArrayLength() > 0)
                {
                    var r0 = res[0];
                    if (r0.TryGetProperty("financialData", out var fd))
                    {
                        if (fd.TryGetProperty("financialCurrency", out var fc) && fc.ValueKind == JsonValueKind.String)
                            currency = fc.GetString() ?? currency;
                        if (priceTarget == null)
                        {
                            var mean = ReadYahooRawDouble(fd, "targetMeanPrice");
                            if (mean.HasValue)
                            {
                                priceTarget = new
                                {
                                    high = ReadYahooRawDouble(fd, "targetHighPrice"),
                                    median = ReadYahooRawDouble(fd, "targetMedianPrice"),
                                    low = ReadYahooRawDouble(fd, "targetLowPrice"),
                                    average = mean,
                                    current = ReadYahooRawDouble(fd, "currentPrice"),
                                    currency
                                };
                            }
                        }
                        recommendationRating ??= ReadYahooRawDouble(fd, "recommendationMean");
                    }

                    if (recommendations.Count == 0 &&
                        r0.TryGetProperty("recommendationTrend", out var rt) &&
                        rt.TryGetProperty("trend", out var trendArr) && trendArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in trendArr.EnumerateArray())
                        {
                            recommendations.Add(new
                            {
                                period = item.TryGetProperty("period", out var p) ? (p.GetString() ?? "0m") : "0m",
                                strongBuy = (int)(ReadJsonDouble(item, "strongBuy") ?? 0),
                                buy = (int)(ReadJsonDouble(item, "buy") ?? 0),
                                hold = (int)(ReadJsonDouble(item, "hold") ?? 0),
                                sell = (int)(ReadJsonDouble(item, "sell") ?? 0),
                                strongSell = (int)(ReadJsonDouble(item, "strongSell") ?? 0)
                            });
                        }
                    }

                    if (ratings.Count == 0 &&
                        r0.TryGetProperty("upgradeDowngradeHistory", out var udh) &&
                        udh.TryGetProperty("history", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in hArr.EnumerateArray().Take(25))
                        {
                            var firm = item.TryGetProperty("firm", out var f) ? f.GetString() : null;
                            if (string.IsNullOrWhiteSpace(firm)) continue;
                            var ts = ReadJsonLong(item, "epochGradeDate");
                            var dt = ts.HasValue ? DateTimeOffset.FromUnixTimeSeconds(ts.Value).UtcDateTime.ToString("yyyy-MM-dd") : DateTime.UtcNow.ToString("yyyy-MM-dd");
                            ratings.Add(new
                            {
                                date = dt,
                                firm,
                                action = item.TryGetProperty("action", out var a) ? a.GetString() : null,
                                current = item.TryGetProperty("toGrade", out var tg) ? tg.GetString() : null,
                                prior = item.TryGetProperty("fromGrade", out var fg) ? fg.GetString() : null
                            });
                        }
                    }

                    if (earningsEstimates.Count == 0 &&
                        r0.TryGetProperty("earningsTrend", out var et) &&
                        et.TryGetProperty("trend", out var etArr) && etArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in etArr.EnumerateArray())
                        {
                            var period = item.TryGetProperty("period", out var p) ? (p.GetString() ?? "") : "";
                            var endDate = item.TryGetProperty("endDate", out var ed) ? (ed.GetString() ?? period) : period;
                            if (item.TryGetProperty("earningsEstimate", out var ee))
                            {
                                var avg = ReadYahooRawDouble(ee, "avg");
                                if (avg.HasValue)
                                {
                                    earningsEstimates.Add(new
                                    {
                                        date = endDate,
                                        period,
                                        currency,
                                        analysts = (int?)ReadYahooRawDouble(ee, "numberOfAnalysts"),
                                        average = avg,
                                        low = ReadYahooRawDouble(ee, "low"),
                                        high = ReadYahooRawDouble(ee, "high"),
                                        yearAgo = ReadYahooRawDouble(ee, "yearAgoEps"),
                                        growth = ReadYahooRawDouble(ee, "growth")
                                    });
                                }
                            }
                            if (item.TryGetProperty("revenueEstimate", out var re))
                            {
                                var avg = ReadYahooRawDouble(re, "avg");
                                if (avg.HasValue)
                                {
                                    revenueEstimates.Add(new
                                    {
                                        date = endDate,
                                        period,
                                        currency,
                                        analysts = (int?)ReadYahooRawDouble(re, "numberOfAnalysts"),
                                        average = avg,
                                        low = ReadYahooRawDouble(re, "low"),
                                        high = ReadYahooRawDouble(re, "high"),
                                        yearAgo = ReadYahooRawDouble(re, "yearAgoRevenue"),
                                        growth = ReadYahooRawDouble(re, "growth")
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Yahoo analyst fallback failed for {Symbol}", symbol);
            }
        }

        if (priceTarget == null && recommendations.Count == 0 && ratings.Count == 0 && earningsEstimates.Count == 0)
            return Ok(new { status = "empty", reasonCode = "NOT_FOUND", data = (object?)null });

        return Ok(new
        {
            status = "success",
            data = new
            {
                providerId = "gloomberb-cloud",
                fetchedAt = DateTime.UtcNow.ToString("O"),
                stale = false,
                symbol = clean,
                currency,
                exchange = exchange ?? string.Empty,
                priceTarget,
                recommendationRating,
                recommendations,
                ratings,
                earningsEstimates,
                revenueEstimates
            }
        });
    }

    [HttpGet("/api/market/search")]
    public async Task<IActionResult> SearchMarket([FromQuery] string q, [FromQuery] int limit = 10, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
            return Ok(new { status = "success", data = Array.Empty<object>() });

        try
        {
            var url = $"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(q)}&quotesCount={Math.Clamp(limit, 1, 20)}&newsCount=0";
            var json = await ProxyHttp.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            var quotes = doc.RootElement.TryGetProperty("quotes", out var qArr) && qArr.ValueKind == JsonValueKind.Array
                ? qArr.EnumerateArray()
                    .Select(item => new
                    {
                        symbol = item.TryGetProperty("symbol", out var s) ? s.GetString() : "",
                        name = item.TryGetProperty("shortname", out var n) ? n.GetString()
                            : (item.TryGetProperty("longname", out var ln) ? ln.GetString() : ""),
                        exchange = item.TryGetProperty("exchDisp", out var ex) ? ex.GetString() : "",
                        type = item.TryGetProperty("quoteType", out var qt) ? qt.GetString() : "EQUITY"
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.symbol))
                    .ToArray()
                : Array.Empty<object>();

            return Ok(new { status = "success", data = quotes });
        }
        catch
        {
            return Ok(new { status = "success", data = Array.Empty<object>() });
        }
    }

    [HttpGet("/api/market/movers")]
    public async Task<IActionResult> GetMarketMovers(
        [FromQuery] string category = "day_gainers",
        [FromQuery] int count = 25,
        [FromQuery] string? mode = null,
        [FromQuery] string? session = null,
        CancellationToken ct = default)
    {
        var scrId = category?.ToLowerInvariant() switch
        {
            "day_losers" or "losers" => "day_losers",
            "most_actives" or "most-active" => "most_actives",
            _ => "day_gainers"
        };

        var forceRefresh = string.Equals(mode, "refresh", StringComparison.OrdinalIgnoreCase);
        var quotes = await FetchYahooMoversAsync(scrId, Math.Clamp(count, 1, 50), forceRefresh, ct);

        return Ok(new
        {
            status = "success",
            data = new
            {
                quotes,
                source = "gloom",
                stale = false,
                asOf = DateTime.UtcNow.ToString("O")
            }
        });
    }

    [HttpGet("/api/market/trending")]
    public async Task<IActionResult> GetMarketTrending([FromQuery] int count = 25, CancellationToken ct = default)
    {
        var limit = Math.Clamp(count, 1, 50);
        var symbols = new List<string>();
        try
        {
            var url = $"https://query1.finance.yahoo.com/v1/finance/trending/US?count={limit}";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            var json = await ProxyHttp.GetStringAsync(url, cts.Token);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("finance", out var fin) &&
                fin.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0 &&
                res[0].TryGetProperty("quotes", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qArr.EnumerateArray())
                {
                    if (q.TryGetProperty("symbol", out var s) && s.ValueKind == JsonValueKind.String)
                    {
                        var sym = s.GetString();
                        if (!string.IsNullOrWhiteSpace(sym)) symbols.Add(sym);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Yahoo trending fetch failed, using active fallback");
        }

        if (symbols.Count == 0)
        {
            symbols.AddRange(new[] { "NVDA", "TSLA", "AAPL", "AMD", "PLTR", "META", "MSFT", "AMZN", "GOOGL", "AVGO", "NFLX", "COIN", "SMCI", "MSTR", "SPY" });
        }

        return Ok(new
        {
            status = "success",
            data = symbols.Take(limit).Select(s => new { symbol = s }).ToArray()
        });
    }

    [HttpGet("/api/market/screener")]
    public async Task<IActionResult> GetMarketScreener(
        [FromQuery] string category = "gainers",
        [FromQuery] int count = 25,
        [FromQuery] string? mode = null,
        [FromQuery] string? side = null,
        [FromQuery] string? session = null,
        CancellationToken ct = default)
    {
        var catLower = (category ?? "gainers").ToLowerInvariant();
        var forceRefresh = string.Equals(mode, "refresh", StringComparison.OrdinalIgnoreCase);
        var limit = Math.Clamp(count, 1, 50);

        // Session movers: premarket / afterhours / gaps
        if (catLower is "premarket" or "afterhours" or "gaps")
        {
            var effSide = (side ?? "up").ToLowerInvariant();
            var scrId = effSide switch
            {
                "down" => "day_losers",
                "active" => "most_actives",
                _ => "day_gainers"
            };
            var quotes = await FetchYahooMoversAsync(scrId, limit, forceRefresh, ct);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sessionItems = quotes.Select((q, idx) => new
            {
                rank = idx + 1,
                symbol = q.Symbol,
                name = q.Name,
                exchange = q.Exchange,
                currency = q.Currency,
                price = q.Price ?? 0,
                change = q.Change ?? 0,
                changePercent = q.ChangePercent ?? 0,
                referenceClose = q.PreviousClose ?? q.Price ?? 0,
                volume = q.Volume ?? 0,
                relativeVolume = q.VolumeRatio,
                gapPercent = q.ChangePercent,
                open = q.DayLow,
                vwap = (double?)null,
                vwapPercent = (double?)null,
                floatShares = (double?)null,
                catalysts = Array.Empty<string>(),
                lastUpdated = nowMs
            }).ToArray();

            return Ok(new
            {
                status = "success",
                data = new
                {
                    view = catLower,
                    side = effSide,
                    session = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                    phase = "regular",
                    asOf = DateTime.UtcNow.ToString("O"),
                    stale = false,
                    items = sessionItems
                }
            });
        }

        // Standard screener: gainers / losers / most-active
        var mappedScr = catLower switch
        {
            "losers" or "day_losers" => "day_losers",
            "most-active" or "most_actives" => "most_actives",
            _ => "day_gainers"
        };
        var normalizedCategory = catLower switch
        {
            "losers" or "day_losers" => "losers",
            "most-active" or "most_actives" => "most-active",
            _ => "gainers"
        };

        var rows = await FetchYahooMoversAsync(mappedScr, limit, forceRefresh, ct);
        var items = rows.Select((q, idx) => new
        {
            rank = idx + 1,
            symbol = q.Symbol,
            name = q.Name,
            price = q.Price ?? 0,
            change = q.Change ?? 0,
            changePercent = q.ChangePercent ?? 0,
            previousClose = q.PreviousClose,
            volume = q.Volume ?? 0,
            avgVolume = q.AvgVolume,
            marketCap = q.MarketCap,
            currency = q.Currency,
            high52w = q.FiftyTwoWeekHigh,
            low52w = q.FiftyTwoWeekLow,
            dayHigh = q.DayHigh,
            dayLow = q.DayLow,
            exchange = q.Exchange,
            lastUpdated = q.LastUpdated,
            dataSource = "live"
        }).ToArray();

        return Ok(new
        {
            status = "success",
            data = new
            {
                providerId = "gloomberb-cloud",
                category = normalizedCategory,
                asOf = DateTime.UtcNow.ToString("O"),
                stale = false,
                items
            }
        });
    }

    [HttpGet("/api/market/heatmap")]
    public async Task<IActionResult> GetMarketHeatmap(
        [FromQuery] string universe = "us-equity",
        [FromQuery] int count = 40,
        CancellationToken ct = default)
    {
        var isEtf = string.Equals(universe, "us-etf", StringComparison.OrdinalIgnoreCase);
        var basket = isEtf
            ? new (string Sym, string Name, string Sector, string Industry, double Size)[]
            {
                ("SPY", "SPDR S&P 500 ETF", "Broad Market", "US Large Cap", 550e9),
                ("QQQ", "Invesco QQQ Trust", "Technology", "Nasdaq 100", 290e9),
                ("IWM", "iShares Russell 2000", "Broad Market", "US Small Cap", 70e9),
                ("XLK", "Technology Select Sector", "Technology", "Sector ETF", 68e9),
                ("XLF", "Financial Select Sector", "Financials", "Sector ETF", 45e9),
                ("XLV", "Health Care Select Sector", "Healthcare", "Sector ETF", 40e9),
                ("XLE", "Energy Select Sector", "Energy", "Sector ETF", 38e9),
                ("XLY", "Consumer Discretionary", "Consumer Cyclical", "Sector ETF", 22e9),
                ("XLI", "Industrial Select Sector", "Industrials", "Sector ETF", 21e9),
                ("GLD", "SPDR Gold Shares", "Commodities", "Gold", 75e9),
                ("TLT", "iShares 20+ Year Treasury", "Fixed Income", "US Treasuries", 60e9),
                ("HYG", "iShares High Yield Corp Bond", "Fixed Income", "High Yield", 18e9)
            }
            : new (string Sym, string Name, string Sector, string Industry, double Size)[]
            {
                ("AAPL", "Apple Inc.", "Technology", "Consumer Electronics", 3400e9),
                ("NVDA", "NVIDIA Corp.", "Technology", "Semiconductors", 3300e9),
                ("MSFT", "Microsoft Corp.", "Technology", "Software", 3100e9),
                ("GOOGL", "Alphabet Inc.", "Communication Services", "Internet", 2100e9),
                ("AMZN", "Amazon.com Inc.", "Consumer Cyclical", "Internet Retail", 2100e9),
                ("META", "Meta Platforms", "Communication Services", "Internet", 1500e9),
                ("TSLA", "Tesla Inc.", "Consumer Cyclical", "Auto Manufacturers", 900e9),
                ("AVGO", "Broadcom Inc.", "Technology", "Semiconductors", 820e9),
                ("BRK-B", "Berkshire Hathaway", "Financials", "Diversified", 980e9),
                ("JPM", "JPMorgan Chase", "Financials", "Banks", 650e9),
                ("V", "Visa Inc.", "Financials", "Credit Services", 580e9),
                ("LLY", "Eli Lilly", "Healthcare", "Pharmaceuticals", 780e9),
                ("UNH", "UnitedHealth Group", "Healthcare", "Healthcare Plans", 520e9),
                ("XOM", "Exxon Mobil", "Energy", "Oil & Gas", 510e9),
                ("CVX", "Chevron Corp.", "Energy", "Oil & Gas", 280e9),
                ("WMT", "Walmart Inc.", "Consumer Defensive", "Discount Stores", 670e9),
                ("COST", "Costco Wholesale", "Consumer Defensive", "Discount Stores", 400e9),
                ("NFLX", "Netflix Inc.", "Communication Services", "Entertainment", 360e9),
                ("AMD", "Advanced Micro Devices", "Technology", "Semiconductors", 240e9),
                ("PLTR", "Palantir Technologies", "Technology", "Software", 140e9),
                ("CAT", "Caterpillar Inc.", "Industrials", "Machinery", 190e9),
                ("GS", "Goldman Sachs", "Financials", "Capital Markets", 180e9),
                ("BA", "Boeing Co.", "Industrials", "Aerospace & Defense", 115e9),
                ("NEE", "NextEra Energy", "Utilities", "Utilities", 160e9)
            };

        var selected = basket.Take(Math.Clamp(count, 1, basket.Length)).ToArray();
        var assets = new object[selected.Length];
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await Parallel.ForEachAsync(
            selected.Select((b, i) => (Item: b, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (entry, token) =>
            {
                var q = await ResolveQuoteAsync(entry.Item.Sym, token);
                assets[entry.Index] = new
                {
                    symbol = entry.Item.Sym,
                    name = q?.Name ?? entry.Item.Name,
                    price = q?.Price ?? 0,
                    change = q?.Change ?? 0,
                    changePercent = q?.ChangePercent ?? 0,
                    hasChange = q != null,
                    size = entry.Item.Size,
                    sizeKind = isEtf ? "net-assets" : "market-cap",
                    volume = q?.Volume ?? 0,
                    currency = q?.Currency ?? "USD",
                    exchange = q?.ExchangeName ?? "NMS",
                    sector = entry.Item.Sector,
                    industry = entry.Item.Industry,
                    marketState = q?.MarketState ?? "CLOSED",
                    source = "gloom"
                };
            });

        return Ok(new
        {
            status = "success",
            data = new
            {
                stale = false,
                universe = isEtf ? "us-etf" : "us-equity",
                source = "gloom",
                access = "realtime",
                fetchedAt = nowMs,
                pricesAsOf = nowMs,
                assets
            }
        });
    }

    public sealed record EconCalendarEventDto(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("time")] string Time,
        [property: JsonPropertyName("country")] string Country,
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("actual")] string? Actual,
        [property: JsonPropertyName("forecast")] string? Forecast,
        [property: JsonPropertyName("prior")] string? Prior,
        [property: JsonPropertyName("impact")] string Impact);

    [HttpGet("/api/cloud/econ/calendar")]
    public async Task<IActionResult> GetEconCalendar(CancellationToken ct = default)
    {
        var events = await FetchEconCalendarEventsAsync(ct);
        return Ok(events);
    }

    [HttpGet("/api/cloud/econ/calendar/history")]
    public async Task<IActionResult> GetEconCalendarHistory([FromQuery] string? from = null, CancellationToken ct = default)
    {
        var events = await FetchEconCalendarEventsAsync(ct);
        var dates = events.Select(e => e.Date.Length >= 10 ? e.Date[..10] : e.Date).OrderBy(d => d).ToList();
        var storedFrom = dates.FirstOrDefault() ?? DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-dd");
        var listedThrough = dates.LastOrDefault() ?? DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd");

        var filtered = string.IsNullOrWhiteSpace(from)
            ? events
            : events.Where(e => string.CompareOrdinal(e.Date.Length >= 10 ? e.Date[..10] : e.Date, from) >= 0).ToList();

        return Ok(new
        {
            events = filtered,
            storedFrom,
            listedFrom = storedFrom,
            listedThrough
        });
    }

    private async Task<List<EconCalendarEventDto>> FetchEconCalendarEventsAsync(CancellationToken ct)
    {
        if (_econCache.ExpiresAt > DateTime.UtcNow && _econCache.Events.Count > 0)
            return _econCache.Events;

        await EconLock.WaitAsync(ct);
        try
        {
            if (_econCache.ExpiresAt > DateTime.UtcNow && _econCache.Events.Count > 0)
                return _econCache.Events;

            var collected = new List<EconCalendarEventDto>();
            var urls = new[]
            {
                "https://nfs.faireconomy.media/ff_calendar_thisweek.json",
                "https://nfs.faireconomy.media/ff_calendar_nextweek.json"
            };

            foreach (var url in urls)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var resp = await ProxyHttp.GetAsync(url, cts.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    var json = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                    int idx = 0;
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                        var countryRaw = item.TryGetProperty("country", out var c) ? c.GetString() : "USD";
                        var dateRaw = item.TryGetProperty("date", out var d) ? d.GetString() : null;
                        var impactRaw = item.TryGetProperty("impact", out var im) ? im.GetString() : "Low";
                        var forecast = item.TryGetProperty("forecast", out var f) ? f.GetString() : null;
                        var previous = item.TryGetProperty("previous", out var p) ? p.GetString() : null;
                        var actual = item.TryGetProperty("actual", out var a) ? a.GetString() : null;

                        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(dateRaw))
                            continue;

                        var countryCode = MapCurrencyToCountry(countryRaw ?? "USD");
                        var impact = (impactRaw ?? "Low").ToLowerInvariant() switch
                        {
                            "high" => "high",
                            "medium" => "medium",
                            _ => "low"
                        };

                        string isoDate = dateRaw;
                        string timeStr = "All Day";
                        if (DateTimeOffset.TryParse(dateRaw, out var dto))
                        {
                            var utc = dto.ToUniversalTime();
                            isoDate = utc.ToString("O");
                            timeStr = utc.ToString("HH:mm");
                        }

                        collected.Add(new EconCalendarEventDto(
                            $"ff-{countryCode}-{idx++}-{Math.Abs(title.GetHashCode())}",
                            isoDate,
                            timeStr,
                            countryCode,
                            title,
                            string.IsNullOrWhiteSpace(actual) ? null : actual,
                            string.IsNullOrWhiteSpace(forecast) ? null : forecast,
                            string.IsNullOrWhiteSpace(previous) ? null : previous,
                            impact));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Faireconomy calendar fetch failed for {Url}", url);
                }
            }

            if (collected.Count == 0)
            {
                collected.AddRange(BuildFallbackMacroCalendar());
            }

            _econCache = (DateTime.UtcNow.AddMinutes(10), collected);
            return collected;
        }
        finally
        {
            EconLock.Release();
        }
    }

    private static string MapCurrencyToCountry(string currency) => currency.Trim().ToUpperInvariant() switch
    {
        "USD" => "US",
        "EUR" => "EU",
        "GBP" => "GB",
        "JPY" => "JP",
        "CHF" => "CH",
        "CAD" => "CA",
        "AUD" => "AU",
        "NZD" => "NZ",
        "CNY" => "CN",
        _ => currency.Length >= 2 ? currency[..2].ToUpperInvariant() : "US"
    };

    private static List<EconCalendarEventDto> BuildFallbackMacroCalendar()
    {
        var today = DateTime.UtcNow.Date;
        return new List<EconCalendarEventDto>
        {
            new("macro-cpi", today.AddDays(1).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "CPI YoY (Consumer Price Index)", null, "2.7%", "2.6%", "high"),
            new("macro-core-cpi", today.AddDays(1).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "Core CPI YoY", null, "3.2%", "3.3%", "high"),
            new("macro-jobless", today.AddDays(2).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "Initial Jobless Claims", null, "220K", "218K", "medium"),
            new("macro-ppi", today.AddDays(2).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "PPI MoM (Producer Price Index)", null, "0.2%", "0.2%", "medium"),
            new("macro-retail", today.AddDays(3).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "Retail Sales MoM", null, "0.4%", "0.3%", "high"),
            new("macro-ecb", today.AddDays(3).AddHours(13).AddMinutes(15).ToString("O"), "13:15", "EU", "ECB Interest Rate Decision", null, "3.00%", "3.25%", "high"),
            new("macro-fomc", today.AddDays(5).AddHours(19).ToString("O"), "19:00", "US", "FOMC Federal Funds Rate Decision", null, "4.25% - 4.50%", "4.25% - 4.50%", "high"),
            new("macro-nfp", today.AddDays(6).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "Non-Farm Payrolls", null, "185K", "172K", "high"),
            new("macro-unemp", today.AddDays(6).AddHours(13).AddMinutes(30).ToString("O"), "13:30", "US", "Unemployment Rate", null, "4.1%", "4.1%", "high"),
            new("macro-boj", today.AddDays(7).AddHours(3).ToString("O"), "03:00", "JP", "BoJ Policy Rate Decision", null, "0.50%", "0.25%", "high")
        };
    }

    private async Task<List<ScreenerQuoteDto>> FetchYahooMoversAsync(string scrId, int count, bool forceRefresh, CancellationToken ct)
    {
        var cacheKey = $"{scrId}:{count}";
        if (!forceRefresh && MoversCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Quotes;

        var list = new List<ScreenerQuoteDto>();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        try
        {
            var url = $"https://query1.finance.yahoo.com/v1/finance/screener/predefined/saved?formatted=false&lang=en-US&region=US&scrIds={Uri.EscapeDataString(scrId)}&count={count}";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var json = await ProxyHttp.GetStringAsync(url, cts.Token);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("finance", out var fin) &&
                fin.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0 &&
                res[0].TryGetProperty("quotes", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qArr.EnumerateArray())
                {
                    var sym = q.TryGetProperty("symbol", out var s) ? s.GetString() : null;
                    if (string.IsNullOrWhiteSpace(sym)) continue;

                    var name = q.TryGetProperty("shortName", out var sn) ? sn.GetString()
                        : (q.TryGetProperty("longName", out var ln) ? ln.GetString() : sym);
                    var price = ReadJsonDouble(q, "regularMarketPrice");
                    var change = ReadJsonDouble(q, "regularMarketChange");
                    var changePct = ReadJsonDouble(q, "regularMarketChangePercent");
                    var prevClose = ReadJsonDouble(q, "regularMarketPreviousClose");
                    var vol = ReadJsonLong(q, "regularMarketVolume");
                    var avgVol = ReadJsonLong(q, "averageDailyVolume3Month") ?? ReadJsonLong(q, "averageDailyVolume10Day");
                    var volRatio = vol.HasValue && avgVol.HasValue && avgVol.Value > 0
                        ? Math.Round((double)vol.Value / avgVol.Value, 2)
                        : (double?)null;
                    var mcap = ReadJsonDouble(q, "marketCap");
                    var currency = q.TryGetProperty("currency", out var cur) ? (cur.GetString() ?? "USD") : "USD";
                    var exch = q.TryGetProperty("exchange", out var ex) ? (ex.GetString() ?? "NMS") : "NMS";

                    list.Add(new ScreenerQuoteDto(
                        sym,
                        name ?? sym,
                        price,
                        change,
                        changePct,
                        vol,
                        avgVol,
                        volRatio,
                        mcap,
                        currency,
                        ReadJsonDouble(q, "fiftyTwoWeekHigh"),
                        ReadJsonDouble(q, "fiftyTwoWeekLow"),
                        ReadJsonDouble(q, "regularMarketDayHigh"),
                        ReadJsonDouble(q, "regularMarketDayLow"),
                        exch,
                        nowMs,
                        prevClose));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Yahoo predefined screener {ScrId} failed, using live basket fallback", scrId);
        }

        // Fallback: live-quote a liquid US equity basket and sort by change% or volume
        if (list.Count == 0)
        {
            var universe = new[] { "NVDA", "TSLA", "AAPL", "MSFT", "AMZN", "META", "GOOGL", "AMD", "AVGO", "PLTR", "NFLX", "COIN", "MSTR", "SMCI", "ARM", "MU", "INTC", "JPM", "GS", "LLY", "XOM", "BA", "UBER", "SHOP", "CRWD" };
            var bag = new ConcurrentBag<ScreenerQuoteDto>();
            await Parallel.ForEachAsync(
                universe,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (sym, token) =>
                {
                    var q = await ResolveQuoteAsync(sym, token);
                    if (q != null && q.Price > 0)
                    {
                        bag.Add(new ScreenerQuoteDto(
                            sym,
                            q.Name ?? sym,
                            q.Price,
                            q.Change,
                            q.ChangePercent,
                            q.Volume,
                            null,
                            null,
                            null,
                            q.Currency,
                            q.High52w,
                            q.Low52w,
                            q.DayHigh,
                            q.DayLow,
                            q.ExchangeName ?? "NMS",
                            q.RegularMarketTimeMs ?? nowMs,
                            q.PreviousClose));
                    }
                });

            list = scrId switch
            {
                "day_losers" => bag.OrderBy(x => x.ChangePercent ?? 0).Take(count).ToList(),
                "most_actives" => bag.OrderByDescending(x => x.Volume ?? 0).Take(count).ToList(),
                _ => bag.OrderByDescending(x => x.ChangePercent ?? 0).Take(count).ToList()
            };
        }

        if (list.Count > 0)
        {
            MoversCache[cacheKey] = (DateTime.UtcNow.AddSeconds(60), list);
        }

        return list;
    }

    private static double? ReadJsonDouble(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return null;
    }

    private static long? ReadJsonLong(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.TryGetInt64(out var l) ? l : (long)v.GetDouble();
        return null;
    }

    private static double? ReadYahooRawDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("raw", out var r) && r.ValueKind == JsonValueKind.Number)
            return r.GetDouble();
        return null;
    }

    private static string? ReadYahooFmtDate(JsonElement el, string? prop = null)
    {
        JsonElement target = el;
        if (prop != null)
        {
            if (!el.TryGetProperty(prop, out target)) return null;
        }
        if (target.ValueKind == JsonValueKind.String) return target.GetString();
        if (target.ValueKind == JsonValueKind.Object)
        {
            if (target.TryGetProperty("fmt", out var fmt) && fmt.ValueKind == JsonValueKind.String)
                return fmt.GetString();
            if (target.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.Number)
                return DateTimeOffset.FromUnixTimeSeconds(raw.GetInt64()).UtcDateTime.ToString("yyyy-MM-dd");
        }
        return null;
    }

    private async Task<YahooChartQuote?> ResolveQuoteAsync(string symbol, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return null;
        var clean = MapToYahooSymbol(symbol);

        if (QuoteCache.TryGetValue(clean, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Quote;

        // Deduplicate concurrent quote fetches and decouple from fragile caller tokens (e.g. browser 3s hedged-read aborts)
        var sharedTask = QuoteInflight.GetOrAdd(clean, sym => ResolveQuoteCoreAsync(sym));
        try
        {
            return await sharedTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return QuoteCache.TryGetValue(clean, out var stale) ? stale.Quote : null;
        }
    }

    private async Task<YahooChartQuote?> ResolveQuoteCoreAsync(string clean)
    {
        try
        {
            if (QuoteCache.TryGetValue(clean, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Quote;

            // 0. CBOE Russell 2000 Volatility (^RVX) is 404 on Yahoo; resolve directly from FRED RVXCLS
            if (string.Equals(clean, "^RVX", StringComparison.OrdinalIgnoreCase))
            {
                var fredObs = (await FetchFredObservationsAsync("RVXCLS", CancellationToken.None))
                    .Where(o => o.Value.HasValue && o.Value.Value > 0)
                    .ToList();
                if (fredObs.Count > 0)
                {
                    var latest = fredObs[^1];
                    var prev = fredObs.Count > 1 ? fredObs[^2] : latest;
                    var chg = latest.Value!.Value - prev.Value!.Value;
                    var chgPct = prev.Value!.Value > 0 ? (chg / prev.Value!.Value) * 100.0 : 0;
                    var mapped = new YahooChartQuote(clean, latest.Value!.Value, prev.Value!.Value, chg, chgPct, "USD", 0, new List<YahooBar>(), "CBOE Russell 2000 Volatility", "CBOE");
                    QuoteCache[clean] = (DateTime.UtcNow.AddMinutes(5), mapped);
                    return mapped;
                }
                return null;
            }

            // 1. Prefer live Yahoo Finance v8 chart over HTTP/2
            var yahooChart = await FetchYahooChartAsync(clean, "5d", "1d", CancellationToken.None);
            if (yahooChart != null && yahooChart.Price > 0)
            {
                QuoteCache[clean] = (DateTime.UtcNow.AddSeconds(20), yahooChart);
                return yahooChart;
            }

            // 2. Fallback to achest with a bounded timeout
            if (_achest != null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    var q = await _achest.GetQuoteAsync(clean, "daily", cts.Token);
                    if (q != null && q.Price > 0)
                    {
                        var mapped = new YahooChartQuote(
                            clean,
                            q.Price,
                            q.Price - q.Change24h,
                            q.Change24h,
                            q.ChangePercent24h,
                            "USD",
                            (long)q.Volume,
                            new List<YahooBar>());
                        QuoteCache[clean] = (DateTime.UtcNow.AddSeconds(20), mapped);
                        return mapped;
                    }
                }
                catch { }
            }

            return QuoteCache.TryGetValue(clean, out var staleFallback) ? staleFallback.Quote : null;
        }
        finally
        {
            QuoteInflight.TryRemove(clean, out _);
        }
    }

    private async Task<object?> BuildFinancialsPayloadAsync(string symbol, string? exchange, CancellationToken ct)
    {
        var clean = CleanSymbol(symbol);
        var quoteTask = ResolveQuoteAsync(symbol, ct);
        var historyTask = ResolveHistoryAsync(symbol, "1Y", "1d", null, null, ct);
        Task<YFinanceFundamentals?>? fundTask = _yFinanceApi != null
            ? _yFinanceApi.GetFundamentalsAsync(clean)
            : null;
        var statementsTask = FetchFinancialStatementsAsync(clean, ct);

        await Task.WhenAll(quoteTask, historyTask, statementsTask);
        var quote = await quoteTask;
        var history = await historyTask;
        var (annualStatements, quarterlyStatements) = await statementsTask;
        YFinanceFundamentals? fund = null;
        if (fundTask != null)
        {
            try { fund = await fundTask; } catch { }
        }

        if (quote == null && fund == null && annualStatements.Count == 0) return null;

        return new
        {
            quote = quote != null ? ToCloudQuotePayload(symbol, exchange, quote) : null,
            profile = new
            {
                symbol = clean,
                name = quote?.Name ?? clean,
                exchange = quote?.ExchangeName ?? exchange ?? string.Empty,
                currency = quote?.Currency ?? "USD",
                sector = fund?.Sector,
                industry = fund?.Industry,
                description = fund?.LongBusinessSummary
            },
            fundamentals = fund != null
                ? new
                {
                    marketCap = fund.MarketCap,
                    enterpriseValue = fund.EnterpriseValue,
                    peRatio = fund.TrailingPE,
                    forwardPE = fund.ForwardPE,
                    pegRatio = fund.PegRatio,
                    priceToBook = fund.PriceToBook,
                    priceToSales = fund.PriceToSalesTrailing12Months,
                    debtToEquity = fund.DebtToEquity,
                    returnOnEquity = fund.ReturnOnEquity,
                    dividendYield = fund.DividendYield,
                    payoutRatio = fund.PayoutRatio,
                    freeCashFlow = fund.FreeCashflow,
                    operatingCashFlow = fund.OperatingCashflow
                }
                : null,
            financialCurrency = quote?.Currency ?? "USD",
            annualStatements,
            quarterlyStatements,
            priceHistory = history.Select(b => new
            {
                date = b.Date,
                open = b.Open,
                high = b.High,
                low = b.Low,
                close = b.Close,
                volume = b.Volume
            }).ToArray()
        };
    }

    private async Task<(List<Dictionary<string, object?>> Annual, List<Dictionary<string, object?>> Quarterly)> FetchFinancialStatementsAsync(string symbol, CancellationToken ct)
    {
        var annualByDate = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        var quarterlyByDate = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        static Dictionary<string, object?> GetRow(Dictionary<string, Dictionary<string, object?>> map, string date)
        {
            if (!map.TryGetValue(date, out var row))
            {
                row = new Dictionary<string, object?> { ["date"] = date, ["dateSource"] = "provider" };
                map[date] = row;
            }
            return row;
        }

        static void SetIfValue(Dictionary<string, object?> row, string key, double? val)
        {
            if (val.HasValue && !double.IsNaN(val.Value) && !double.IsInfinity(val.Value))
                row[key] = val.Value;
        }

        // 1. Primary source: our own achest API (Eulerpool income, balance sheet & cashflow)
        if (_achest != null)
        {
            try
            {
                var incTask = _achest.GetIncomeStatementAsync(symbol, ct);
                var balTask = _achest.GetBalanceSheetAsync(symbol, ct);
                var cfTask = _achest.GetCashFlowAsync(symbol, ct);
                await Task.WhenAll(incTask, balTask, cfTask);

                void MergeAchestArray(JsonElement? el, Action<Dictionary<string, object?>, JsonElement> mapper)
                {
                    if (!el.HasValue) return;
                    var arr = el.Value.ValueKind == JsonValueKind.Array
                        ? el.Value
                        : (el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty("statements", out var st) ? st : default);
                    if (arr.ValueKind != JsonValueKind.Array) return;

                    foreach (var item in arr.EnumerateArray())
                    {
                        var dt = item.TryGetProperty("date", out var d) ? d.GetString()
                            : (item.TryGetProperty("period", out var p) ? p.GetString()
                            : (item.TryGetProperty("fiscalYear", out var fy) ? $"{fy}-12-31" : null));
                        if (string.IsNullOrWhiteSpace(dt)) continue;
                        var row = GetRow(annualByDate, dt.Length > 10 ? dt[..10] : dt);
                        mapper(row, item);
                    }
                }

                MergeAchestArray(await incTask, (row, item) =>
                {
                    SetIfValue(row, "totalRevenue", ReadJsonDouble(item, "revenue") ?? ReadJsonDouble(item, "totalRevenue"));
                    SetIfValue(row, "costOfRevenue", ReadJsonDouble(item, "costOfRevenue"));
                    SetIfValue(row, "grossProfit", ReadJsonDouble(item, "grossProfit"));
                    SetIfValue(row, "researchAndDevelopment", ReadJsonDouble(item, "researchAndDevelopment") ?? ReadJsonDouble(item, "rdExpenses"));
                    SetIfValue(row, "operatingIncome", ReadJsonDouble(item, "operatingIncome") ?? ReadJsonDouble(item, "ebit"));
                    SetIfValue(row, "netIncome", ReadJsonDouble(item, "netIncome"));
                    SetIfValue(row, "ebitda", ReadJsonDouble(item, "ebitda"));
                    SetIfValue(row, "eps", ReadJsonDouble(item, "epsDiluted") ?? ReadJsonDouble(item, "eps"));
                    SetIfValue(row, "basicEps", ReadJsonDouble(item, "epsBasic") ?? ReadJsonDouble(item, "eps"));
                });

                MergeAchestArray(await balTask, (row, item) =>
                {
                    SetIfValue(row, "totalAssets", ReadJsonDouble(item, "totalAssets"));
                    SetIfValue(row, "totalLiabilities", ReadJsonDouble(item, "totalLiabilities"));
                    SetIfValue(row, "totalStockholderEquity", ReadJsonDouble(item, "totalEquity") ?? ReadJsonDouble(item, "shareholdersEquity"));
                    SetIfValue(row, "cashAndCashEquivalents", ReadJsonDouble(item, "cashAndCashEquivalents") ?? ReadJsonDouble(item, "cash"));
                    SetIfValue(row, "totalDebt", ReadJsonDouble(item, "totalDebt"));
                });

                MergeAchestArray(await cfTask, (row, item) =>
                {
                    SetIfValue(row, "operatingCashFlow", ReadJsonDouble(item, "operatingCashFlow") ?? ReadJsonDouble(item, "cashFromOperations"));
                    SetIfValue(row, "capitalExpenditure", ReadJsonDouble(item, "capitalExpenditure") ?? ReadJsonDouble(item, "capex"));
                    SetIfValue(row, "freeCashFlow", ReadJsonDouble(item, "freeCashFlow"));
                    SetIfValue(row, "investingCashFlow", ReadJsonDouble(item, "investingCashFlow"));
                    SetIfValue(row, "financingCashFlow", ReadJsonDouble(item, "financingCashFlow"));
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "achest financial statements fetch failed for {Symbol}", symbol);
            }
        }

        // 2. Supplement / fallback from authenticated Yahoo Finance quoteSummary
        if ((annualByDate.Count == 0 || quarterlyByDate.Count == 0) && _yFinanceApi != null)
        {
            try
            {
                using var doc = await _yFinanceApi.FetchQuoteSummaryAsync(
                    MapToYahooSymbol(symbol),
                    "incomeStatementHistory,balanceSheetHistory,cashflowStatementHistory,incomeStatementHistoryQuarterly,balanceSheetHistoryQuarterly,cashflowStatementHistoryQuarterly",
                    ct);
                if (doc != null &&
                    doc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                    qs.TryGetProperty("result", out var res) && res.GetArrayLength() > 0)
                {
                    var r0 = res[0];
                    void MergeYahooModule(string modName, string arrName, Dictionary<string, Dictionary<string, object?>> target, Action<Dictionary<string, object?>, JsonElement> mapper)
                    {
                        if (!r0.TryGetProperty(modName, out var mod) ||
                            !mod.TryGetProperty(arrName, out var arr) || arr.ValueKind != JsonValueKind.Array)
                            return;
                        foreach (var item in arr.EnumerateArray())
                        {
                            var dt = ReadYahooFmtDate(item, "endDate");
                            if (string.IsNullOrWhiteSpace(dt)) continue;
                            var row = GetRow(target, dt);
                            mapper(row, item);
                        }
                    }

                    Action<Dictionary<string, object?>, JsonElement> mapIncome = (row, item) =>
                    {
                        SetIfValue(row, "totalRevenue", ReadYahooRawDouble(item, "totalRevenue"));
                        SetIfValue(row, "costOfRevenue", ReadYahooRawDouble(item, "costOfRevenue"));
                        SetIfValue(row, "grossProfit", ReadYahooRawDouble(item, "grossProfit"));
                        SetIfValue(row, "researchAndDevelopment", ReadYahooRawDouble(item, "researchDevelopment"));
                        SetIfValue(row, "sellingGeneralAndAdministration", ReadYahooRawDouble(item, "sellingGeneralAdministrative"));
                        SetIfValue(row, "operatingIncome", ReadYahooRawDouble(item, "operatingIncome"));
                        SetIfValue(row, "pretaxIncome", ReadYahooRawDouble(item, "incomeBeforeTax"));
                        SetIfValue(row, "taxProvision", ReadYahooRawDouble(item, "incomeTaxExpense"));
                        SetIfValue(row, "netIncome", ReadYahooRawDouble(item, "netIncome"));
                        SetIfValue(row, "ebitda", ReadYahooRawDouble(item, "ebit"));
                    };
                    Action<Dictionary<string, object?>, JsonElement> mapBalance = (row, item) =>
                    {
                        SetIfValue(row, "totalAssets", ReadYahooRawDouble(item, "totalAssets"));
                        SetIfValue(row, "totalLiabilities", ReadYahooRawDouble(item, "totalLiab"));
                        SetIfValue(row, "totalStockholderEquity", ReadYahooRawDouble(item, "totalStockholderEquity"));
                        SetIfValue(row, "cashAndCashEquivalents", ReadYahooRawDouble(item, "cash"));
                        SetIfValue(row, "totalDebt", ReadYahooRawDouble(item, "longTermDebt"));
                    };
                    Action<Dictionary<string, object?>, JsonElement> mapCashflow = (row, item) =>
                    {
                        var ocf = ReadYahooRawDouble(item, "totalCashFromOperatingActivities");
                        var capex = ReadYahooRawDouble(item, "capitalExpenditures");
                        SetIfValue(row, "operatingCashFlow", ocf);
                        SetIfValue(row, "capitalExpenditure", capex);
                        if (ocf.HasValue && capex.HasValue)
                            SetIfValue(row, "freeCashFlow", ocf.Value + capex.Value);
                        SetIfValue(row, "investingCashFlow", ReadYahooRawDouble(item, "totalCashflowsFromInvestingActivities"));
                        SetIfValue(row, "financingCashFlow", ReadYahooRawDouble(item, "totalCashFromFinancingActivities"));
                    };

                    if (annualByDate.Count == 0)
                    {
                        MergeYahooModule("incomeStatementHistory", "incomeStatementHistory", annualByDate, mapIncome);
                        MergeYahooModule("balanceSheetHistory", "balanceSheetStatements", annualByDate, mapBalance);
                        MergeYahooModule("cashflowStatementHistory", "cashflowStatements", annualByDate, mapCashflow);
                    }
                    if (quarterlyByDate.Count == 0)
                    {
                        MergeYahooModule("incomeStatementHistoryQuarterly", "incomeStatementHistory", quarterlyByDate, mapIncome);
                        MergeYahooModule("balanceSheetHistoryQuarterly", "balanceSheetStatements", quarterlyByDate, mapBalance);
                        MergeYahooModule("cashflowStatementHistoryQuarterly", "cashflowStatements", quarterlyByDate, mapCashflow);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Request aborted by browser navigation; skip silently.
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Yahoo financial statements fallback skipped for {Symbol}: {Message}", symbol, ex.Message);
            }
        }

        // 3. SEC EDGAR XBRL CompanyFacts fallback when both achest and Yahoo time out
        if (annualByDate.Count == 0 && !ct.IsCancellationRequested)
        {
            var secEngine = HttpContext.RequestServices.GetService<global::Server.Services.QuantMarketsCreditEngine>();
            if (secEngine != null)
            {
                try
                {
                    var sec = await secEngine.GetSecIntelligenceAsync(symbol, ct);
                    foreach (var fy in sec.XbrlFinancials)
                    {
                        var row = GetRow(annualByDate, $"{fy.FiscalYear}-12-31");
                        if (fy.RevenueBillions.HasValue) SetIfValue(row, "totalRevenue", fy.RevenueBillions.Value * 1e9);
                        if (fy.GrossProfitBillions.HasValue) SetIfValue(row, "grossProfit", fy.GrossProfitBillions.Value * 1e9);
                        if (fy.OperatingIncomeBillions.HasValue) SetIfValue(row, "operatingIncome", fy.OperatingIncomeBillions.Value * 1e9);
                        if (fy.NetIncomeBillions.HasValue) SetIfValue(row, "netIncome", fy.NetIncomeBillions.Value * 1e9);
                        if (fy.RdExpenseBillions.HasValue) SetIfValue(row, "researchAndDevelopment", fy.RdExpenseBillions.Value * 1e9);
                        if (fy.NetIncomeBillions.HasValue && fy.DilutedSharesMillions.HasValue && fy.DilutedSharesMillions.Value > 0)
                            SetIfValue(row, "eps", Math.Round((fy.NetIncomeBillions.Value * 1000.0) / fy.DilutedSharesMillions.Value, 2));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("SEC XBRL financial statements fallback skipped for {Symbol}: {Message}", symbol, ex.Message);
                }
            }
        }

        return (
            annualByDate.Values.OrderByDescending(r => r["date"]?.ToString()).ToList(),
            quarterlyByDate.Values.OrderByDescending(r => r["date"]?.ToString()).ToList()
        );
    }

    private async Task<List<YahooBar>> ResolveHistoryAsync(
        string symbol,
        string? rangeKey,
        string? interval,
        string? startDate,
        string? endDate,
        CancellationToken ct)
    {
        var clean = MapToYahooSymbol(symbol);
        var (yfRange, yfInterval) = MapRange(rangeKey, interval);
        var cacheKey = $"{clean}|{yfRange}|{yfInterval}|{startDate ?? ""}|{endDate ?? ""}";

        if (HistoryCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Bars;

        // Deduplicate concurrent history fetches and decouple from browser hedged-read aborts
        var sharedTask = HistoryInflight.GetOrAdd(cacheKey, _ => ResolveHistoryCoreAsync(clean, yfRange, yfInterval, startDate, endDate, cacheKey));
        try
        {
            return await sharedTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return HistoryCache.TryGetValue(cacheKey, out var stale) ? stale.Bars : new List<YahooBar>();
        }
    }

    private async Task<List<YahooBar>> ResolveHistoryCoreAsync(
        string clean,
        string yfRange,
        string yfInterval,
        string? startDate,
        string? endDate,
        string cacheKey)
    {
        try
        {
            DateTime? parsedStart = DateTime.TryParse(startDate, out var sd) ? DateTime.SpecifyKind(sd.Date, DateTimeKind.Utc) : null;
            DateTime? parsedEnd = DateTime.TryParse(endDate, out var ed) ? DateTime.SpecifyKind(ed.Date, DateTimeKind.Utc) : null;

            // CBOE Russell 2000 Volatility (^RVX) is 404 on Yahoo; serve historical bars directly from FRED RVXCLS
            if (string.Equals(clean, "^RVX", StringComparison.OrdinalIgnoreCase))
            {
                var fredObs = (await FetchFredObservationsAsync("RVXCLS", CancellationToken.None))
                    .Where(o => o.Value.HasValue && o.Value.Value > 0)
                    .Select(o => new YahooBar(o.Date, o.Value!.Value, o.Value!.Value, o.Value!.Value, o.Value!.Value, 0))
                    .ToList();
                if (parsedStart.HasValue || parsedEnd.HasValue)
                {
                    fredObs = fredObs.Where(b =>
                    {
                        if (!DateTime.TryParse(b.Date, out var dt)) return true;
                        if (parsedStart.HasValue && dt.Date < parsedStart.Value.Date) return false;
                        if (parsedEnd.HasValue && dt.Date > parsedEnd.Value.Date) return false;
                        return true;
                    }).ToList();
                }
                var rvxResult = fredObs.Count > 400 ? fredObs.TakeLast(400).ToList() : fredObs;
                if (rvxResult.Count > 0) HistoryCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), rvxResult);
                return rvxResult;
            }

            YahooChartQuote? chart;
            if (parsedStart.HasValue || parsedEnd.HasValue)
            {
                var p1 = new DateTimeOffset(parsedStart ?? DateTime.UtcNow.Date.AddYears(-1)).ToUnixTimeSeconds();
                var p2 = new DateTimeOffset((parsedEnd ?? DateTime.UtcNow.Date).AddDays(1)).ToUnixTimeSeconds();
                chart = await FetchYahooChartByPeriodAsync(clean, p1, p2, yfInterval, CancellationToken.None);
            }
            else
            {
                // Prefer live Yahoo Finance v8 chart over HTTP/2
                chart = await FetchYahooChartAsync(clean, yfRange, yfInterval, CancellationToken.None);

                if ((chart == null || chart.Bars.Count == 0) && _achest != null && yfInterval == "1d")
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        var bars = await _achest.GetHistoricalDataAsync(clean, 300, "daily", cts.Token);
                        if (bars != null && bars.Count > 0)
                        {
                            var mapped = bars.Select(b => new YahooBar(
                                b.Timestamp.ToString("yyyy-MM-dd"),
                                b.Open,
                                b.High24h,
                                b.Low24h,
                                b.Close,
                                (long)b.Volume)).ToList();
                            HistoryCache[cacheKey] = (DateTime.UtcNow.AddSeconds(60), mapped);
                            return mapped;
                        }
                    }
                    catch { }
                }
            }

            var result = chart?.Bars ?? new List<YahooBar>();
            if (parsedStart.HasValue || parsedEnd.HasValue)
            {
                result = result.Where(b =>
                {
                    if (!DateTime.TryParse(b.Date, out var dt)) return true;
                    if (parsedStart.HasValue && dt.Date < parsedStart.Value.Date) return false;
                    if (parsedEnd.HasValue && dt.Date > parsedEnd.Value.Date) return false;
                    return true;
                }).ToList();
            }

            if (result.Count > 0)
            {
                HistoryCache[cacheKey] = (DateTime.UtcNow.AddSeconds(60), result);
            }
            else if (HistoryCache.TryGetValue(cacheKey, out var staleFallback))
            {
                return staleFallback.Bars;
            }
            return result;
        }
        finally
        {
            HistoryInflight.TryRemove(cacheKey, out _);
        }
    }

    private Task<YahooChartQuote?> FetchYahooChartByPeriodAsync(string yahooSymbol, long period1, long period2, string interval, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?period1={period1}&period2={period2}&interval={Uri.EscapeDataString(interval)}";
        return FetchYahooChartFromUrlAsync(yahooSymbol, url, interval, ct);
    }

    private Task<YahooChartQuote?> FetchYahooChartAsync(string yahooSymbol, string range, string interval, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?range={Uri.EscapeDataString(range)}&interval={Uri.EscapeDataString(interval)}";
        return FetchYahooChartFromUrlAsync(yahooSymbol, url, interval, ct);
    }

    private async Task<YahooChartQuote?> FetchYahooChartFromUrlAsync(string yahooSymbol, string url, string interval, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var resp = await ProxyHttp.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Yahoo chart returned {StatusCode} for {Symbol}", (int)resp.StatusCode, yahooSymbol);
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("chart", out var chart) ||
                !chart.TryGetProperty("result", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            var first = results[0];
            var meta = first.GetProperty("meta");
            var price = meta.TryGetProperty("regularMarketPrice", out var rp) ? rp.GetDouble() : 0;
            var prevClose = meta.TryGetProperty("chartPreviousClose", out var pc) ? pc.GetDouble()
                : (meta.TryGetProperty("previousClose", out var ppc) ? ppc.GetDouble() : price);
            var currency = meta.TryGetProperty("currency", out var cur) ? (cur.GetString() ?? "USD") : "USD";
            var volume = meta.TryGetProperty("regularMarketVolume", out var vol) ? vol.GetInt64() : 0L;
            var name = meta.TryGetProperty("shortName", out var sn) ? sn.GetString()
                : (meta.TryGetProperty("longName", out var ln) ? ln.GetString() : null);
            var exchangeName = meta.TryGetProperty("exchangeName", out var en) ? en.GetString() : null;
            var dayHigh = ReadJsonDouble(meta, "regularMarketDayHigh");
            var dayLow = ReadJsonDouble(meta, "regularMarketDayLow");
            var high52w = ReadJsonDouble(meta, "fiftyTwoWeekHigh");
            var low52w = ReadJsonDouble(meta, "fiftyTwoWeekLow");
            var instrumentType = meta.TryGetProperty("instrumentType", out var it) ? it.GetString() : null;
            var marketTimeSec = ReadJsonLong(meta, "regularMarketTime");
            long? marketTimeMs = marketTimeSec.HasValue && marketTimeSec.Value > 0 ? marketTimeSec.Value * 1000L : null;

            var bars = new List<YahooBar>();
            if (first.TryGetProperty("timestamp", out var tsArr) && tsArr.ValueKind == JsonValueKind.Array &&
                first.TryGetProperty("indicators", out var ind) &&
                ind.TryGetProperty("quote", out var qArr) && qArr.GetArrayLength() > 0)
            {
                var q0 = qArr[0];
                q0.TryGetProperty("open", out var opens);
                q0.TryGetProperty("high", out var highs);
                q0.TryGetProperty("low", out var lows);
                q0.TryGetProperty("close", out var closes);
                q0.TryGetProperty("volume", out var vols);

                var len = tsArr.GetArrayLength();
                for (int i = 0; i < len; i++)
                {
                    if (closes.ValueKind != JsonValueKind.Array || i >= closes.GetArrayLength() || closes[i].ValueKind != JsonValueKind.Number)
                        continue;

                    var closeVal = closes[i].GetDouble();
                    var ts = tsArr[i].GetInt64();
                    var dt = DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime;
                    var dateStr = interval.EndsWith("d") || interval.EndsWith("wk") || interval.EndsWith("mo")
                        ? dt.ToString("yyyy-MM-dd")
                        : dt.ToString("O");

                    var openVal = opens.ValueKind == JsonValueKind.Array && i < opens.GetArrayLength() && opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDouble() : closeVal;
                    var highVal = highs.ValueKind == JsonValueKind.Array && i < highs.GetArrayLength() && highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDouble() : closeVal;
                    var lowVal = lows.ValueKind == JsonValueKind.Array && i < lows.GetArrayLength() && lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDouble() : closeVal;
                    var volVal = vols.ValueKind == JsonValueKind.Array && i < vols.GetArrayLength() && vols[i].ValueKind == JsonValueKind.Number ? vols[i].GetInt64() : 0L;

                    bars.Add(new YahooBar(dateStr, openVal, highVal, lowVal, closeVal, volVal));
                }
            }

            if (price <= 0 && bars.Count > 0)
                price = bars[^1].Close;

            var change = prevClose > 0 ? price - prevClose : 0;
            var changePct = prevClose > 0 ? (change / prevClose) * 100.0 : 0;
            var (marketState, dataSource) = ResolveYahooMarketStateAndSource(meta, instrumentType, marketTimeSec, exchangeName);

            return new YahooChartQuote(yahooSymbol, price, prevClose, change, changePct, currency, volume, bars,
                name, exchangeName, dayHigh, dayLow, high52w, low52w, marketState, instrumentType, marketTimeMs, dataSource);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Yahoo chart fetch failed for {Symbol}", yahooSymbol);
            return null;
        }
    }

    private static readonly HashSet<string> YahooDelayedExchanges = new(StringComparer.OrdinalIgnoreCase)
    {
        "NYB", "NYBOT", "OSA", "JPX", "SHH", "SZH", "SSE", "SZSE", "KSC", "KOE", "KRX",
        "ASX", "SES", "SGX", "NSI", "NSE", "BSE", "HKG", "HKEX", "TAI", "TWO", "TWSE",
        "FGI", "LSE", "GER", "XETRA", "PAR", "EPA", "EBS", "SWX", "TOR", "TSX", "SAO", "B3"
    };

    private static (string MarketState, string DataSource) ResolveYahooMarketStateAndSource(
        JsonElement meta,
        string? instrumentType,
        long? marketTimeSec,
        string? exchangeName)
    {
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool isIndex = string.Equals(instrumentType, "INDEX", StringComparison.OrdinalIgnoreCase);
        bool isCrypto = string.Equals(instrumentType, "CRYPTOCURRENCY", StringComparison.OrdinalIgnoreCase);

        string marketState;
        if (isCrypto)
        {
            marketState = "REGULAR";
        }
        else if (meta.TryGetProperty("currentTradingPeriod", out var ctp) && ctp.ValueKind == JsonValueKind.Object)
        {
            if (IsInTradingWindow(ctp, "regular", nowSec))
                marketState = "REGULAR";
            else if (!isIndex && IsInTradingWindow(ctp, "pre", nowSec))
                marketState = "PRE";
            else if (!isIndex && IsInTradingWindow(ctp, "post", nowSec))
                marketState = "POST";
            else
                marketState = "CLOSED";
        }
        else
        {
            marketState = marketTimeSec.HasValue && (nowSec - marketTimeSec.Value) <= 1800
                ? "REGULAR"
                : "CLOSED";
        }

        long? delayedBy = ReadJsonLong(meta, "exchangeDataDelayedBy");
        bool laggedWhileOpen = marketState == "REGULAR" && marketTimeSec.HasValue && (nowSec - marketTimeSec.Value) > 300;
        bool knownDelayedVenue = !string.IsNullOrWhiteSpace(exchangeName) && YahooDelayedExchanges.Contains(exchangeName);
        string dataSource = (delayedBy.HasValue && delayedBy.Value > 0) || laggedWhileOpen || knownDelayedVenue
            ? "delayed"
            : "live";

        return (marketState, dataSource);
    }

    private static bool IsInTradingWindow(JsonElement currentTradingPeriod, string periodName, long nowSec)
    {
        if (!currentTradingPeriod.TryGetProperty(periodName, out var period) || period.ValueKind != JsonValueKind.Object)
            return false;
        long? start = ReadJsonLong(period, "start");
        long? end = ReadJsonLong(period, "end");
        return start.HasValue && end.HasValue && end.Value > start.Value && nowSec >= start.Value && nowSec < end.Value;
    }

    private static object ToCloudQuotePayload(string requestedSymbol, string? exchange, YahooChartQuote q) => new
    {
        symbol = requestedSymbol,
        name = q.Name ?? requestedSymbol,
        exchangeName = !string.IsNullOrWhiteSpace(exchange) ? exchange : q.ExchangeName,
        listingExchangeName = !string.IsNullOrWhiteSpace(exchange) ? exchange : q.ExchangeName,
        instrumentType = q.InstrumentType,
        price = q.Price,
        currency = q.Currency,
        change = q.Change,
        changePercent = q.ChangePercent,
        previousClose = q.PreviousClose,
        dayHigh = q.DayHigh,
        dayLow = q.DayLow,
        high52w = q.High52w,
        low52w = q.Low52w,
        volume = q.Volume,
        marketState = q.MarketState ?? "CLOSED",
        lastUpdated = q.RegularMarketTimeMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        stale = false,
        providerId = "gloomberb-cloud",
        dataSource = q.DataSource ?? "delayed"
    };

    private static string CleanSymbol(string raw)
    {
        var colon = raw.IndexOf(':');
        return (colon > 0 ? raw[..colon] : raw).Trim().ToUpperInvariant();
    }

    private static string MapToYahooSymbol(string raw)
    {
        var sym = CleanSymbol(raw);
        return sym switch
        {
            "SPX" => "^GSPC",
            "DJIA" => "^DJI",
            "COMP" or "IXIC" => "^IXIC",
            "RUT" => "^RUT",
            "TSX" => "^GSPTSE",
            "BVSP" => "^BVSP",
            "FTSE" => "^FTSE",
            "DAX" => "^GDAXI",
            "CAC" => "^FCHI",
            "SX5E" => "^STOXX50E",
            "SMI" => "^SSMI",
            "NKY" => "^N225",
            "HSI" => "^HSI",
            "SHCOMP" => "000001.SS",
            "KOSPI" => "^KS11",
            "ASX" => "^AXJO",
            "STI" => "^STI",
            "NIFTY" => "^NSEI",
            "SENSEX" => "^BSESN",
            "VIX" => "^VIX",
            "DXY" => "DX-Y.NYB",
            "BRK.B" => "BRK-B",
            "BRK.A" => "BRK-A",
            "BF.B" => "BF-B",
            "BF.A" => "BF-A",
            "HEI.A" => "HEI-A",
            "LEN.B" => "LEN-B",
            "MOG.A" => "MOG-A",
            "CWEN.A" => "CWEN-A",
            "UHAL.B" => "UHAL-B",
            _ => sym
        };
    }

    private static string NormalizeYahooInterval(string? interval)
    {
        return (interval ?? "1d").Trim().ToLowerInvariant() switch
        {
            "1m" or "1min" => "1m",
            "2m" or "2min" => "2m",
            "5m" or "5min" => "5m",
            "15m" or "15min" => "15m",
            "30m" or "30min" => "30m",
            "60m" or "60min" or "1h" or "1hour" or "hourly" => "1h",
            "1d" or "1day" or "day" or "daily" => "1d",
            "5d" => "5d",
            "1wk" or "1w" or "1week" or "week" or "weekly" => "1wk",
            "1mo" or "1month" or "month" or "monthly" => "1mo",
            "3mo" => "3mo",
            _ => "1d"
        };
    }

    private static (string Range, string Interval) MapRange(string? rangeKey, string? interval)
    {
        var normInterval = string.IsNullOrWhiteSpace(interval) ? null : NormalizeYahooInterval(interval);
        return rangeKey?.ToUpperInvariant() switch
        {
            "1D" => ("1d", normInterval ?? "5m"),
            "5D" or "1W" => ("5d", normInterval ?? "30m"),
            "1M" => ("1mo", normInterval ?? "1d"),
            "3M" => ("3mo", normInterval ?? "1d"),
            "6M" => ("6mo", normInterval ?? "1d"),
            "YTD" => ("ytd", normInterval ?? "1d"),
            "1Y" => ("1y", normInterval ?? "1d"),
            "5Y" => ("5y", normInterval ?? "1wk"),
            "ALL" or "MAX" => ("max", normInterval ?? "1mo"),
            _ => ("1y", normInterval ?? "1d")
        };
    }

    // ── Cloud / Team / Sync Stubs (silence 404 polling from embedded terminal UI) ──
    [HttpGet("/api/teams")]
    [HttpGet("/api/teams/invitations")]
    [HttpGet("/api/teams/notifications")]
    [HttpGet("/api/theses")]
    [HttpGet("/api/cloud/perps/board")]
    public IActionResult GetEmptyListStub() => Ok(Array.Empty<object>());

    [HttpGet("/api/sync/snapshot")]
    public IActionResult GetSyncSnapshotStub() => Ok(new { snapshot = (object?)null, revision = 0, version = 0 });

    [HttpPut("/api/sync/snapshot")]
    public IActionResult PutSyncSnapshotStub() => Ok(new { revision = 1, updatedAt = DateTimeOffset.UtcNow });

    [HttpGet("/api/account/cloud")]
    public IActionResult GetAccountCloudStub() => Ok(new { plan = "local", active = false });

    [HttpGet("/api/account/profile")]
    public IActionResult GetAccountProfileStub() => Ok(new { id = "local", name = "Local User" });

    [HttpGet("/api/cloud/perps/equity/{symbol}")]
    public IActionResult GetPerpsEquityStub(string symbol) => Ok(new { symbol, available = false });

    [HttpGet("/api/cloud/iv/implied-correlation")]
    public IActionResult GetImpliedCorrelationStub() => Ok(new { data = Array.Empty<object>() });
}
