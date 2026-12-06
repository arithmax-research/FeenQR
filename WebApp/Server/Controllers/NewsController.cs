using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class NewsController : ControllerBase
{
    private readonly YFinanceNewsService? _yFinanceNews;
    private readonly FinvizNewsService? _finvizNews;
    private readonly PolygonService? _polygonService;
    private readonly ILogger<NewsController> _logger;

    public NewsController(
        ILogger<NewsController> logger,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _yFinanceNews = serviceProvider.GetService<YFinanceNewsService>();
        _finvizNews = serviceProvider.GetService<FinvizNewsService>();
        _polygonService = serviceProvider.GetService<PolygonService>();
    }

    [HttpGet]
    public async Task<IActionResult> GetNews(
        [FromQuery] string? tickers = null,
        [FromQuery] string? symbol = null,
        [FromQuery] string? feed = null,
        [FromQuery] int limit = 30)
    {
        try
        {
            var rawTicker = !string.IsNullOrWhiteSpace(tickers) ? tickers : symbol;
            var cleanTicker = NormalizeTicker(rawTicker);
            var articles = await FetchArticlesAsync(cleanTicker, query: null, limit: Math.Clamp(limit, 1, 100));

            return Ok(new
            {
                items = articles,
                nextCursor = (string?)null,
                access = "realtime"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching news");
            return Ok(new
            {
                items = Array.Empty<object>(),
                nextCursor = (string?)null,
                access = "realtime"
            });
        }
    }

    [HttpGet("search")]
    public async Task<IActionResult> SearchNews(
        [FromQuery] string? query = null,
        [FromQuery] string? tickers = null,
        [FromQuery] string? ticker = null,
        [FromQuery] int limit = 30)
    {
        try
        {
            var rawTicker = !string.IsNullOrWhiteSpace(tickers) ? tickers : ticker;
            var cleanTicker = NormalizeTicker(rawTicker);
            var articles = await FetchArticlesAsync(cleanTicker, query, Math.Clamp(limit, 1, 100));

            return Ok(new
            {
                items = articles,
                nextCursor = (string?)null,
                access = "realtime",
                match = "all"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching news");
            return Ok(new
            {
                items = Array.Empty<object>(),
                nextCursor = (string?)null,
                access = "realtime",
                match = "all"
            });
        }
    }

    private async Task<List<object>> FetchArticlesAsync(string? ticker, string? query, int limit)
    {
        var results = new List<(DateTime PublishedUtc, object Payload, string DedupeKey)>();

        if (_yFinanceNews != null)
        {
            try
            {
                var yfItems = !string.IsNullOrWhiteSpace(query)
                    ? await _yFinanceNews.SearchNewsAsync(query, limit)
                    : !string.IsNullOrWhiteSpace(ticker)
                        ? await _yFinanceNews.GetNewsAsync(ticker, limit)
                        : await _yFinanceNews.GetMarketNewsAsync(limit);

                foreach (var item in yfItems)
                {
                    if (string.IsNullOrWhiteSpace(item.Title)) continue;
                    var published = item.ProviderPublishTime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(item.ProviderPublishTime).UtcDateTime
                        : DateTime.UtcNow;
                    var id = string.IsNullOrWhiteSpace(item.Id) ? HashId(item.Title + item.Link) : item.Id;
                    var iso = published.ToString("O");
                    var pub = string.IsNullOrWhiteSpace(item.Publisher) ? "Yahoo Finance" : item.Publisher;

                    results.Add((published, MapPayload(
                        id: id,
                        headline: item.Title,
                        summary: string.IsNullOrWhiteSpace(item.Summary) ? item.Title : item.Summary,
                        url: string.IsNullOrWhiteSpace(item.Link) ? "https://finance.yahoo.com" : item.Link,
                        publisher: pub,
                        sourceKey: "yfinance",
                        publishedIso: iso,
                        ticker: ticker
                    ), item.Title.Trim().ToLowerInvariant()));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "YFinanceNewsService failed");
            }
        }

        if (_finvizNews != null)
        {
            try
            {
                var fvItems = !string.IsNullOrWhiteSpace(query)
                    ? await _finvizNews.SearchNewsAsync(query, limit)
                    : !string.IsNullOrWhiteSpace(ticker)
                        ? await _finvizNews.GetNewsAsync(ticker, limit)
                        : await _finvizNews.GetMarketNewsAsync(limit);

                foreach (var item in fvItems)
                {
                    if (string.IsNullOrWhiteSpace(item.Title)) continue;
                    var published = item.PublishedDate == default ? DateTime.UtcNow : item.PublishedDate.ToUniversalTime();
                    var id = HashId("fv:" + item.Title + item.Link);
                    var iso = published.ToString("O");
                    var pub = string.IsNullOrWhiteSpace(item.Publisher) ? "Finviz" : item.Publisher;

                    results.Add((published, MapPayload(
                        id: id,
                        headline: item.Title,
                        summary: string.IsNullOrWhiteSpace(item.Summary) ? item.Title : item.Summary,
                        url: string.IsNullOrWhiteSpace(item.Link) ? "https://finviz.com" : item.Link,
                        publisher: pub,
                        sourceKey: "finviz",
                        publishedIso: iso,
                        ticker: ticker
                    ), item.Title.Trim().ToLowerInvariant()));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "FinvizNewsService failed");
            }
        }

        if (_polygonService != null && !string.IsNullOrWhiteSpace(ticker))
        {
            try
            {
                var polyItems = await _polygonService.GetNewsAsync(ticker, limit);
                if (polyItems != null)
                {
                    foreach (var item in polyItems)
                    {
                        if (string.IsNullOrWhiteSpace(item.Title)) continue;
                        var published = item.PublishedUtc.ToUniversalTime();
                        var iso = published.ToString("O");
                        var pub = item.Publisher?.Name ?? "Polygon";

                        results.Add((published, MapPayload(
                            id: HashId("poly:" + item.Title + item.ArticleUrl),
                            headline: item.Title,
                            summary: string.IsNullOrWhiteSpace(item.Description) ? item.Title : item.Description,
                            url: item.ArticleUrl ?? "#",
                            publisher: pub,
                            sourceKey: "polygon",
                            publishedIso: iso,
                            ticker: ticker
                        ), item.Title.Trim().ToLowerInvariant()));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Polygon news failed");
            }
        }

        return results
            .GroupBy(r => r.DedupeKey)
            .Select(g => g.First())
            .OrderByDescending(r => r.PublishedUtc)
            .Take(limit)
            .Select(r => r.Payload)
            .ToList();
    }

    private static object MapPayload(
        string id,
        string headline,
        string summary,
        string url,
        string publisher,
        string sourceKey,
        string publishedIso,
        string? ticker)
    {
        var tickerLinks = string.IsNullOrWhiteSpace(ticker)
            ? Array.Empty<object>()
            : new object[]
            {
                new
                {
                    symbol = ticker,
                    exchange = (string?)null,
                    canonicalTicker = ticker,
                    marketCap = (double?)null
                }
            };

        return new
        {
            id,
            headline,
            summary,
            topic = string.IsNullOrWhiteSpace(ticker) ? "markets" : "equities",
            topics = new[] { string.IsNullOrWhiteSpace(ticker) ? "markets" : "equities" },
            category = string.IsNullOrWhiteSpace(ticker) ? "Markets" : "Equities",
            sentiment = "neutral",
            sectors = Array.Empty<string>(),
            scope = string.IsNullOrWhiteSpace(ticker) ? "global" : "company",
            firstPublishedAt = publishedIso,
            lastPublishedAt = publishedIso,
            firstSeenAt = publishedIso,
            lastSeenAt = publishedIso,
            primaryUrl = url,
            primarySource = sourceKey,
            primaryPublisher = publisher,
            publishers = new[] { publisher },
            variantCount = 1,
            sourceCount = 1,
            sources = new[] { sourceKey },
            entities = Array.Empty<object>(),
            tickerLinks,
            items = new[]
            {
                new
                {
                    id = id + ":1",
                    sourceKey,
                    sourceName = publisher,
                    title = headline,
                    summary,
                    url,
                    publishedAt = publishedIso,
                    hasArticleText = false
                }
            }
        };
    }

    private static string? NormalizeTicker(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var first = raw.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(first)) return null;
        var colon = first.IndexOf(':');
        var sym = colon > 0 ? first[..colon] : first;
        return sym.Trim().ToUpperInvariant();
    }

    private static string HashId(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes[..8]).ToLowerInvariant();
    }
}
