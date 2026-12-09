using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using QuantResearchAgent.Services;
using QuantResearchAgent.Services.News;

namespace Server.Services;

// ── RSS Intelligence Wire & Keyword Monitors ─────────────────────────────────

public sealed class KeywordMonitorRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public List<string> Keywords { get; set; } = new();
    public string Severity { get; set; } = "HIGH"; // HIGH | MEDIUM | WATCH
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record IntelWireItem(
    string Id,
    string Title,
    string Source,
    string Category,
    string PublishedUtc,
    string Url,
    string Summary,
    List<string> MatchedMonitors,
    string Priority);

public sealed record KeywordSpikeRow(string Keyword, int Mentions, string Category);

public sealed record MonitorHitSummary(string Id, string Name, List<string> Keywords, string Severity, int HitCount);

public sealed class IntelWireResult
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int TotalItems { get; set; }
    public int FeedsSucceeded { get; set; }
    public int FeedsTotal { get; set; }
    public List<KeywordSpikeRow> VelocitySpikes { get; set; } = new();
    public List<MonitorHitSummary> Monitors { get; set; } = new();
    public List<IntelWireItem> Items { get; set; } = new();
    public List<NewsStoryCluster> Clusters { get; set; } = new();
    public List<NewsCorrelationSignal> Signals { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── Country Instability & Sovereign Risk Index (CII) ─────────────────────────

public sealed record CountryRiskRow(
    string CountryCode,
    string CountryName,
    string Region,
    string ProxyEtf,
    double CompositeScore,
    string Tier,
    double GdeltScore,
    int GdeltArticleCount24h,
    double? GdeltAvgTone,
    double MarketVolScore,
    double? EtfAnnVolPct,
    double? EtfChange21dPct,
    double? BisCreditToGdpPct,
    int OfacEntityCount,
    string TopDriverHeadline);

public sealed class CountryRiskBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int CriticalCount { get; set; }
    public int ElevatedCount { get; set; }
    public string HighestRiskCountry { get; set; } = "—";
    public List<CountryRiskRow> Countries { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── OFAC Sanctions Screener ──────────────────────────────────────────────────

public sealed record OfacEntityRow(
    string EntNum,
    string Name,
    string SdnType,
    string Program,
    string Title,
    string VesselType,
    string Remarks);

public sealed record OfacProgramStat(string Program, int Count);

public sealed class OfacSearchResult
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int TotalIndexedEntities { get; set; }
    public int MatchCount { get; set; }
    public string Query { get; set; } = string.Empty;
    public List<OfacProgramStat> TopPrograms { get; set; } = new();
    public List<OfacEntityRow> Matches { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── Polymarket Prediction Odds ───────────────────────────────────────────────

public sealed record PolymarketMarketRow(
    string Id,
    string Question,
    string Category,
    double YesProbabilityPct,
    double NoProbabilityPct,
    double Volume24hUsd,
    double TotalVolumeUsd,
    double LiquidityUsd,
    string EndDate,
    string Url);

public sealed class PolymarketBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int TotalMarkets { get; set; }
    public double TotalVolume24hMillions { get; set; }
    public List<PolymarketMarketRow> Markets { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── All-Country Global Macro Map & On-Demand Country Intelligence Dossier ────

public sealed record GlobalCountrySummaryRow(
    string Iso2,
    string Iso3,
    string CountryName,
    string Region,
    string ProxyEtf,
    string FxPair,
    string CurrencyCode,
    double? GdpUsdBillions,
    double? GdpGrowthPct,
    double? InflationPct,
    double? UnemploymentPct,
    double? DebtToGdpPct,
    double? CurrentAccountPct,
    double? PopulationMillions,
    string? MacroYear,
    int OfacEntityCount,
    double CompositeRiskScore,
    string RiskTier);

public sealed class GlobalMacroMapBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int TotalCountries { get; set; }
    public Dictionary<string, GlobalCountrySummaryRow> Countries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Warnings { get; set; } = new();
}

public sealed record CountryHeadlineItem(
    string Title,
    string Source,
    string Url,
    string SeenDate,
    double? Tone);

public sealed class CountryDossierResult
{
    public string Iso2 { get; set; } = string.Empty;
    public string Iso3 { get; set; } = string.Empty;
    public string CountryName { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double CompositeRiskScore { get; set; }
    public string RiskTier { get; set; } = "WATCH";

    // Macro fundamentals (World Bank / BIS)
    public double? GdpUsdBillions { get; set; }
    public double? GdpGrowthPct { get; set; }
    public double? InflationPct { get; set; }
    public double? UnemploymentPct { get; set; }
    public double? DebtToGdpPct { get; set; }
    public double? CurrentAccountPct { get; set; }
    public double? PopulationMillions { get; set; }
    public double? BisCreditToGdpPct { get; set; }
    public string? MacroYear { get; set; }

    // Markets & FX
    public string ProxyEtf { get; set; } = string.Empty;
    public double? EtfLastPrice { get; set; }
    public double? EtfChange21dPct { get; set; }
    public double? EtfAnnVolPct { get; set; }
    public string FxPair { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public double? FxSpot { get; set; }
    public double? FxChange21dPct { get; set; }

    // Geopolitics & Sanctions
    public int GdeltArticleCount24h { get; set; }
    public double? GdeltAvgTone { get; set; }
    public int OfacEntityCount { get; set; }
    public List<OfacProgramStat> OfacTopPrograms { get; set; } = new();
    public List<CountryHeadlineItem> Headlines { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Live Global Intelligence Aggregator: Multi-Category RSS Wire with Keyword Velocity
/// & Persisted Monitors, GDELT + BIS + Market Vol + OFAC Country Instability Index (CII),
/// US Treasury OFAC SDN Entity Screener, and Polymarket Macro/Geopolitical Odds.
/// </summary>
public sealed class QuantGlobalIntelEngine
{
    private readonly MarketDataService _marketData;
    private readonly QuantResearchStore _store;
    private readonly ILogger<QuantGlobalIntelEngine> _logger;
    private readonly NewsIntelligencePipeline _newsPipeline;

    private static readonly HttpClient PublicHttp = CreateClient();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly string _monitorsFile;
    private readonly SemaphoreSlim _monitorLock = new(1, 1);
    private List<KeywordMonitorRule> _monitors = new();

    private static (DateTime Expires, List<IntelWireItem> Items, int OkFeeds, int TotalFeeds, List<string> Warnings) _wireCache;
    private static (DateTime Expires, List<OfacEntityRow> Entities, List<OfacProgramStat> Programs, List<string> Warnings) _ofacCache;
    private static (DateTime Expires, CountryRiskBoard? Data) _ciiCache;
    private static (DateTime Expires, PolymarketBoard? Data) _polyCache;
    private static (DateTime Expires, GlobalMacroMapBoard? Data) _globalMacroCache;
    private static readonly ConcurrentDictionary<string, (DateTime Expires, CountryDossierResult Data)> _countryDossierCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CountryMarketSpec(string Etf, string FxPair, string Currency, string OfacKeyword);

    private static readonly Dictionary<string, CountryMarketSpec> CountryMarkets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["US"] = new("SPY", "DX-Y.NYB", "USD", "UNITED STATES"),
        ["CA"] = new("EWC", "CAD=X", "CAD", "CANADA"),
        ["MX"] = new("EWW", "MXN=X", "MXN", "MEXICO"),
        ["BR"] = new("EWZ", "BRL=X", "BRL", "BRAZIL"),
        ["AR"] = new("ARGT", "ARS=X", "ARS", "ARGENTINA"),
        ["CL"] = new("ECH", "CLP=X", "CLP", "CHILE"),
        ["CO"] = new("GXG", "COP=X", "COP", "COLOMBIA"),
        ["PE"] = new("EPU", "PEN=X", "PEN", "PERU"),
        ["VE"] = new("", "VES=X", "VES", "VENEZUELA"),
        ["CU"] = new("", "", "CUP", "CUBA"),
        ["GB"] = new("EWU", "GBPUSD=X", "GBP", "UNITED KINGDOM"),
        ["IE"] = new("EIRL", "EURUSD=X", "EUR", "IRELAND"),
        ["FR"] = new("EWQ", "EURUSD=X", "EUR", "FRANCE"),
        ["DE"] = new("EWG", "EURUSD=X", "EUR", "GERMANY"),
        ["NL"] = new("EWN", "EURUSD=X", "EUR", "NETHERLANDS"),
        ["BE"] = new("EWK", "EURUSD=X", "EUR", "BELGIUM"),
        ["CH"] = new("EWL", "CHF=X", "CHF", "SWITZERLAND"),
        ["AT"] = new("EWO", "EURUSD=X", "EUR", "AUSTRIA"),
        ["IT"] = new("EWI", "EURUSD=X", "EUR", "ITALY"),
        ["ES"] = new("EWP", "EURUSD=X", "EUR", "SPAIN"),
        ["PT"] = new("PGAL", "EURUSD=X", "EUR", "PORTUGAL"),
        ["SE"] = new("EWD", "SEK=X", "SEK", "SWEDEN"),
        ["NO"] = new("ENOR", "NOK=X", "NOK", "NORWAY"),
        ["DK"] = new("EDEN", "DKK=X", "DKK", "DENMARK"),
        ["FI"] = new("EFNL", "EURUSD=X", "EUR", "FINLAND"),
        ["PL"] = new("EPOL", "PLN=X", "PLN", "POLAND"),
        ["CZ"] = new("", "CZK=X", "CZK", "CZECH"),
        ["HU"] = new("", "HUF=X", "HUF", "HUNGARY"),
        ["GR"] = new("GREK", "EURUSD=X", "EUR", "GREECE"),
        ["RO"] = new("", "RON=X", "RON", "ROMANIA"),
        ["UA"] = new("", "UAH=X", "UAH", "UKRAINE"),
        ["BY"] = new("", "", "BYN", "BELARUS"),
        ["RU"] = new("USO", "RUB=X", "RUB", "RUSSIA"),
        ["TR"] = new("TUR", "TRY=X", "TRY", "TURKEY"),
        ["IL"] = new("EIS", "ILS=X", "ILS", "ISRAEL"),
        ["SA"] = new("KSA", "SAR=X", "SAR", "SAUDI"),
        ["AE"] = new("UAE", "AED=X", "AED", "EMIRATES"),
        ["QA"] = new("QAT", "QAR=X", "QAR", "QATAR"),
        ["KW"] = new("KWT", "KWD=X", "KWD", "KUWAIT"),
        ["IR"] = new("BNO", "", "IRR", "IRAN"),
        ["IQ"] = new("", "IQD=X", "IQD", "IRAQ"),
        ["SY"] = new("", "", "SYP", "SYRIA"),
        ["LB"] = new("", "", "LBP", "LEBANON"),
        ["EG"] = new("EGPT", "EGP=X", "EGP", "EGYPT"),
        ["MA"] = new("", "MAD=X", "MAD", "MOROCCO"),
        ["ZA"] = new("EZA", "ZAR=X", "ZAR", "SOUTH AFRICA"),
        ["NG"] = new("NGE", "NGN=X", "NGN", "NIGERIA"),
        ["KE"] = new("", "KES=X", "KES", "KENYA"),
        ["GH"] = new("", "GHS=X", "GHS", "GHANA"),
        ["ET"] = new("", "ETB=X", "ETB", "ETHIOPIA"),
        ["TZ"] = new("", "TZS=X", "TZS", "TANZANIA"),
        ["UG"] = new("", "UGX=X", "UGX", "UGANDA"),
        ["CN"] = new("FXI", "CNY=X", "CNY", "CHINA"),
        ["HK"] = new("EWH", "HKD=X", "HKD", "HONG KONG"),
        ["TW"] = new("EWT", "TWD=X", "TWD", "TAIWAN"),
        ["JP"] = new("EWJ", "JPY=X", "JPY", "JAPAN"),
        ["KR"] = new("EWY", "KRW=X", "KRW", "KOREA"),
        ["KP"] = new("", "", "KPW", "NORTH KOREA"),
        ["IN"] = new("INDA", "INR=X", "INR", "INDIA"),
        ["PK"] = new("PAK", "PKR=X", "PKR", "PAKISTAN"),
        ["BD"] = new("", "BDT=X", "BDT", "BANGLADESH"),
        ["LK"] = new("", "LKR=X", "LKR", "SRI LANKA"),
        ["ID"] = new("EIDO", "IDR=X", "IDR", "INDONESIA"),
        ["TH"] = new("THD", "THB=X", "THB", "THAILAND"),
        ["MY"] = new("EWM", "MYR=X", "MYR", "MALAYSIA"),
        ["SG"] = new("EWS", "SGD=X", "SGD", "SINGAPORE"),
        ["PH"] = new("EPHE", "PHP=X", "PHP", "PHILIPPINES"),
        ["VN"] = new("VNM", "VND=X", "VND", "VIETNAM"),
        ["MM"] = new("", "", "MMK", "BURMA"),
        ["KZ"] = new("", "KZT=X", "KZT", "KAZAKHSTAN"),
        ["AU"] = new("EWA", "AUDUSD=X", "AUD", "AUSTRALIA"),
        ["NZ"] = new("ENZL", "NZDUSD=X", "NZD", "NEW ZEALAND"),
    };

    private sealed record RssFeedSpec(string Source, string Category, string Url);

    private static readonly RssFeedSpec[] CuratedFeeds =
    [
        // Markets & Macro
        new("CNBC Markets", "Markets", "https://search.cnbc.com/rs/search/combinedcms/view.xml?partnerId=wrss01&id=15839069"),
        new("CNBC Economy", "Markets", "https://search.cnbc.com/rs/search/combinedcms/view.xml?partnerId=wrss01&id=20910258"),
        new("MarketWatch Top", "Markets", "https://feeds.content.dowjones.io/public/rss/mw_topstories"),
        new("Yahoo Finance", "Markets", "https://finance.yahoo.com/news/rssindex"),
        new("Seeking Alpha News", "Markets", "https://seekingalpha.com/market_currents.xml"),

        // Central Banks & Regulatory
        new("Federal Reserve", "Central Banks", "https://www.federalreserve.gov/feeds/press_all.xml"),
        new("ECB Press", "Central Banks", "https://www.ecb.europa.eu/rss/press.html"),
        new("Bank of England", "Central Banks", "https://www.bankofengland.co.uk/rss/news"),
        new("BIS Press & Speeches", "Central Banks", "https://www.bis.org/doclist/all_pressrels.rss"),
        new("SEC Press Releases", "Regulatory", "https://www.sec.gov/news/pressreleases.rss"),
        new("CFTC Press Releases", "Regulatory", "https://www.cftc.gov/RSS/RSSGP/rssgp.xml"),

        // Geopolitics & Global Risk
        new("BBC World", "Geopolitics", "https://feeds.bbci.co.uk/news/world/rss.xml"),
        new("Al Jazeera", "Geopolitics", "https://www.aljazeera.com/xml/rss/all.xml"),
        new("UN News Global", "Geopolitics", "https://news.un.org/feed/subscribe/en/news/all/rss.xml"),
        new("Foreign Affairs", "Geopolitics", "https://www.foreignaffairs.com/rss.xml"),
        new("Foreign Policy", "Geopolitics", "https://foreignpolicy.com/feed/"),

        // Think Tanks & Strategic Policy
        new("CSIS", "Think Tanks", "https://www.csis.org/analysis/feed"),
        new("Atlantic Council", "Think Tanks", "https://www.atlanticcouncil.org/feed/"),
        new("Brookings", "Think Tanks", "https://www.brookings.edu/feed/"),
        new("Carnegie Endowment", "Think Tanks", "https://carnegieendowment.org/rss/solr/?fa=App&lang=en"),
        new("RAND Corporation", "Think Tanks", "https://www.rand.org/news.xml"),
        new("CFR Analysis", "Think Tanks", "https://www.cfr.org/rss.xml"),
        new("Chatham House", "Think Tanks", "https://www.chathamhouse.org/rss/all"),
        new("RUSI", "Think Tanks", "https://www.rusi.org/rss.xml"),
        new("Stimson Center", "Think Tanks", "https://www.stimson.org/feed/"),
        new("Lowy Institute", "Think Tanks", "https://www.lowyinstitute.org/the-interpreter/rss.xml"),
        new("Middle East Institute", "Think Tanks", "https://www.mei.edu/rss.xml"),

        // Defense, OSINT & Investigations
        new("Bellingcat", "Defense & OSINT", "https://www.bellingcat.com/feed/"),
        new("Breaking Defense", "Defense & OSINT", "https://breakingdefense.com/feed/"),
        new("Defense One", "Defense & OSINT", "https://www.defenseone.com/rss/all/"),
        new("Defense News", "Defense & OSINT", "https://www.defensenews.com/arc/outboundfeeds/rss/?outputType=xml"),
        new("USNI News", "Defense & OSINT", "https://news.usni.org/feed"),
        new("The War Zone", "Defense & OSINT", "https://www.twz.com/feed"),
        new("OCCRP", "Defense & OSINT", "https://www.occrp.org/en/rss.xml"),
        new("Bulletin of Atomic Scientists", "Defense & OSINT", "https://thebulletin.org/feed/"),
        new("Arms Control Assn", "Defense & OSINT", "https://www.armscontrol.org/rss.xml"),

        // Energy, Maritime & Commodities
        new("OilPrice Energy", "Energy", "https://oilprice.com/rss/main"),
        new("EIA Today in Energy", "Energy", "https://www.eia.gov/rss/todayinenergy.xml"),
        new("gCaptain Maritime", "Energy", "https://gcaptain.com/feed/"),
        new("FAO News", "Energy", "https://www.fao.org/feeds/fao-newsroom-rss"),

        // Tech, AI & Cybersecurity
        new("Krebs on Security", "Tech & Cyber", "https://krebsonsecurity.com/feed/"),
        new("TechCrunch", "Tech & Cyber", "https://techcrunch.com/feed/"),
        new("Ars Technica", "Tech & Cyber", "https://feeds.arstechnica.com/arstechnica/index"),
        new("Hacker News", "Tech & Cyber", "https://hnrss.org/frontpage"),
        new("Singularity Hub", "Tech & Cyber", "https://singularityhub.com/feed/"),

        // Science, Conservation & Human Progress
        new("Nature News", "Science & Progress", "https://www.nature.com/nature.rss"),
        new("ScienceDaily", "Science & Progress", "https://www.sciencedaily.com/rss/top/science.xml"),
        new("Mongabay Conservation", "Science & Progress", "https://news.mongabay.com/feed/"),
        new("Good News Network", "Science & Progress", "https://www.goodnewsnetwork.org/feed/"),
        new("Positive.News", "Science & Progress", "https://www.positive.news/feed/"),
        new("Reasons to be Cheerful", "Science & Progress", "https://reasonstobecheerful.world/feed/"),
    ];

    private static readonly string[] TrackedVelocityTopics =
    [
        "tariff", "tariffs", "fed", "fomc", "inflation", "recession", "iran", "hormuz", "red sea",
        "taiwan", "china", "ukraine", "russia", "sanctions", "oil", "opec", "gold", "treasury",
        "yields", "nvidia", "semiconductor", "ai", "bitcoin", "bank", "default", "ceasefire", "ecb", "boj"
    ];

    public QuantGlobalIntelEngine(
        MarketDataService marketData,
        QuantResearchStore store,
        ILogger<QuantGlobalIntelEngine> logger,
        NewsIntelligencePipeline? newsPipeline = null)
    {
        _marketData = marketData;
        _store = store;
        _logger = logger;
        _newsPipeline = newsPipeline ?? new NewsIntelligencePipeline();

        _monitorsFile = Path.Combine(_store.StoreDirectory, "monitors.json");
        _monitors = LoadMonitorsSync();
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(14) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FeenQR-Research/1.0 (research@feenqr.local)");
        return client;
    }

    // ── Persisted Keyword Monitors ───────────────────────────────────────────

    private List<KeywordMonitorRule> LoadMonitorsSync()
    {
        try
        {
            if (File.Exists(_monitorsFile))
            {
                var loaded = JsonSerializer.Deserialize<List<KeywordMonitorRule>>(File.ReadAllText(_monitorsFile), JsonOpts);
                if (loaded != null && loaded.Count > 0) return loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load keyword monitors");
        }

        var defaults = new List<KeywordMonitorRule>
        {
            new() { Id = "mon-fed", Name = "Central Bank & Rates", Keywords = ["fomc", "rate cut", "rate hike", "powell", "lagarde", "boj", "quantitative tightening"], Severity = "HIGH" },
            new() { Id = "mon-trade", Name = "Tariffs & Trade War", Keywords = ["tariff", "export control", "trade war", "customs duty", "embargo", "sanction"], Severity = "HIGH" },
            new() { Id = "mon-choke", Name = "Energy & Chokepoints", Keywords = ["hormuz", "suez", "red sea", "bab el-mandeb", "panama canal", "opec", "tanker", "lng"], Severity = "HIGH" },
            new() { Id = "mon-semi", Name = "AI & Semiconductors", Keywords = ["semiconductor", "tsmc", "nvidia", "asml", "chip ban", "data center", "openai", "anthropic"], Severity = "MEDIUM" },
            new() { Id = "mon-credit", Name = "Credit & Sovereign Stress", Keywords = ["default", "downgrade", "bank run", "liquidity crunch", "bailout", "insolvency", "spread"], Severity = "HIGH" },
        };
        SaveMonitorsSync(defaults);
        return defaults;
    }

    private void SaveMonitorsSync(List<KeywordMonitorRule> list)
    {
        try
        {
            var tmp = _monitorsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
            File.Move(tmp, _monitorsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save keyword monitors");
        }
    }

    public List<KeywordMonitorRule> ListMonitors()
    {
        _monitorLock.Wait();
        try { return _monitors.ToList(); }
        finally { _monitorLock.Release(); }
    }

    public KeywordMonitorRule AddMonitor(string name, IEnumerable<string> keywords, string severity = "HIGH")
    {
        var cleanKeywords = keywords
            .SelectMany(k => k.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(k => k.ToLowerInvariant())
            .Where(k => k.Length >= 2)
            .Distinct()
            .ToList();

        var rule = new KeywordMonitorRule
        {
            Id = "mon-" + Guid.NewGuid().ToString("N")[..8],
            Name = string.IsNullOrWhiteSpace(name) ? "Custom Alert" : name.Trim(),
            Keywords = cleanKeywords,
            Severity = severity.ToUpperInvariant() is "HIGH" or "MEDIUM" or "WATCH" ? severity.ToUpperInvariant() : "MEDIUM",
            CreatedAt = DateTime.UtcNow,
        };

        _monitorLock.Wait();
        try
        {
            _monitors.Add(rule);
            SaveMonitorsSync(_monitors);
        }
        finally { _monitorLock.Release(); }
        return rule;
    }

    public bool DeleteMonitor(string id)
    {
        _monitorLock.Wait();
        try
        {
            int removed = _monitors.RemoveAll(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) SaveMonitorsSync(_monitors);
            return removed > 0;
        }
        finally { _monitorLock.Release(); }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 1. MULTI-CATEGORY RSS INTELLIGENCE WIRE + VELOCITY SPIKES
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<IntelWireResult> GetIntelWireAsync(string? category = null, string? query = null, int limit = 80, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 10, 200);
        List<IntelWireItem> rawItems;
        int okFeeds, totalFeeds;
        List<string> warnings;

        if (_wireCache.Items != null && _wireCache.Expires > DateTime.UtcNow)
        {
            rawItems = _wireCache.Items;
            okFeeds = _wireCache.OkFeeds;
            totalFeeds = _wireCache.TotalFeeds;
            warnings = _wireCache.Warnings;
        }
        else
        {
            (rawItems, okFeeds, totalFeeds, warnings) = await FetchAllRssFeedsAsync(ct);
            if (rawItems.Count > 0)
                _wireCache = (DateTime.UtcNow.AddMinutes(5), rawItems, okFeeds, totalFeeds, warnings);
        }

        var monitors = ListMonitors();
        var hitCounts = monitors.ToDictionary(m => m.Id, _ => 0);

        // Annotate items against live monitors
        var annotated = new List<IntelWireItem>(rawItems.Count);
        foreach (var item in rawItems)
        {
            var blob = $"{item.Title} {item.Summary}".ToLowerInvariant();
            var matched = new List<string>();
            string priority = "NORMAL";
            foreach (var mon in monitors)
            {
                if (mon.Keywords.Any(kw => blob.Contains(kw, StringComparison.OrdinalIgnoreCase)))
                {
                    matched.Add(mon.Name);
                    hitCounts[mon.Id]++;
                    if (mon.Severity == "HIGH") priority = "HIGH";
                    else if (mon.Severity == "MEDIUM" && priority == "NORMAL") priority = "MEDIUM";
                }
            }
            annotated.Add(item with { MatchedMonitors = matched, Priority = priority });
        }

        // Compute topic velocity spikes across all fetched headlines
        var spikes = new List<KeywordSpikeRow>();
        foreach (var topic in TrackedVelocityTopics)
        {
            var matching = annotated.Where(i =>
                i.Title.Contains(topic, StringComparison.OrdinalIgnoreCase) ||
                i.Summary.Contains(topic, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count >= 3)
            {
                var topCat = matching.GroupBy(m => m.Category).OrderByDescending(g => g.Count()).First().Key;
                spikes.Add(new KeywordSpikeRow(topic.ToUpperInvariant(), matching.Count, topCat));
            }
        }
        spikes = spikes.OrderByDescending(s => s.Mentions).Take(10).ToList();

        // Filter
        var filtered = annotated.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            if (category.Equals("ALERTS", StringComparison.OrdinalIgnoreCase))
                filtered = filtered.Where(i => i.MatchedMonitors.Count > 0);
            else
                filtered = filtered.Where(i => i.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            filtered = filtered.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Source.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var outItems = filtered.Take(limit).ToList();
        var nowUtc = DateTimeOffset.UtcNow;
        var nlpInputs = annotated.Select(i =>
        {
            var pub = DateTimeOffset.TryParseExact(
                i.PublishedUtc,
                "yyyy-MM-dd HH:mm 'UTC'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var dto)
                ? dto
                : nowUtc;
            return new NewsArticleInput(i.Id, i.Title, i.Source, i.Category, pub, i.Summary);
        }).ToList();

        var clusters = _newsPipeline.ClusterArticles(nlpInputs, nowUtc).Take(30).ToList();
        var signals = _newsPipeline.DetectSignals(nlpInputs, nowUtc);

        return new IntelWireResult
        {
            UpdatedAt = DateTime.UtcNow,
            TotalItems = outItems.Count,
            FeedsSucceeded = okFeeds,
            FeedsTotal = totalFeeds,
            VelocitySpikes = spikes,
            Monitors = monitors.Select(m => new MonitorHitSummary(m.Id, m.Name, m.Keywords, m.Severity, hitCounts.GetValueOrDefault(m.Id))).ToList(),
            Items = outItems,
            Clusters = clusters,
            Signals = signals,
            Warnings = warnings,
        };
    }

    private async Task<(List<IntelWireItem> Items, int OkFeeds, int TotalFeeds, List<string> Warnings)> FetchAllRssFeedsAsync(CancellationToken ct)
    {
        var items = new ConcurrentBag<(DateTime SortDt, IntelWireItem Item)>();
        var warnings = new ConcurrentBag<string>();
        int ok = 0;

        using var sem = new SemaphoreSlim(14);
        var tasks = CuratedFeeds.Select(async feed =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                feedCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var resp = await PublicHttp.GetAsync(feed.Url, feedCts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    warnings.Add($"{feed.Source} HTTP {(int)resp.StatusCode}");
                    return;
                }
                var xml = await resp.Content.ReadAsStringAsync(feedCts.Token);
                var parsed = ParseFeedXml(xml, feed);
                if (parsed.Count > 0) Interlocked.Increment(ref ok);
                foreach (var p in parsed) items.Add(p);
            }
            catch (Exception ex)
            {
                warnings.Add($"{feed.Source}: {ex.Message}");
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);

        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<IntelWireItem>();
        foreach (var (_, item) in items.OrderByDescending(x => x.SortDt))
        {
            var norm = Regex.Replace(item.Title.ToLowerInvariant(), @"[^a-z0-9]+", "");
            if (norm.Length < 10) continue;
            if (seenTitles.Add(norm[..Math.Min(norm.Length, 48)]))
                deduped.Add(item);
        }

        return (deduped.Take(220).ToList(), ok, CuratedFeeds.Length, warnings.Take(6).ToList());
    }

    private static List<(DateTime SortDt, IntelWireItem Item)> ParseFeedXml(string xml, RssFeedSpec feed)
    {
        var list = new List<(DateTime, IntelWireItem)>();
        try
        {
            var doc = XDocument.Parse(xml);
            // RSS 2.0 <item>
            var rssItems = doc.Descendants().Where(e => e.Name.LocalName == "item").Take(14).ToList();
            if (rssItems.Count > 0)
            {
                foreach (var el in rssItems)
                {
                    var title = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName == "title")?.Value ?? "");
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    var link = el.Elements().FirstOrDefault(x => x.Name.LocalName == "link")?.Value?.Trim() ?? "";
                    var desc = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName == "description")?.Value ?? "");
                    var pubRaw = el.Elements().FirstOrDefault(x => x.Name.LocalName == "pubDate" || x.Name.LocalName == "date")?.Value ?? "";
                    var dt = ParseFeedDate(pubRaw);
                    list.Add((dt, new IntelWireItem(
                        Guid.NewGuid().ToString("N")[..10], title, feed.Source, feed.Category,
                        dt.ToString("yyyy-MM-dd HH:mm 'UTC'"), link,
                        desc.Length > 200 ? desc[..200] + "…" : desc,
                        new List<string>(), "NORMAL")));
                }
                return list;
            }

            // Atom <entry>
            var atomEntries = doc.Descendants().Where(e => e.Name.LocalName == "entry").Take(14).ToList();
            foreach (var el in atomEntries)
            {
                var title = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName == "title")?.Value ?? "");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var linkEl = el.Elements().FirstOrDefault(x => x.Name.LocalName == "link");
                var link = linkEl?.Attribute("href")?.Value?.Trim() ?? linkEl?.Value?.Trim() ?? "";
                var desc = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName == "summary" || x.Name.LocalName == "content")?.Value ?? "");
                var pubRaw = el.Elements().FirstOrDefault(x => x.Name.LocalName == "updated" || x.Name.LocalName == "published")?.Value ?? "";
                var dt = ParseFeedDate(pubRaw);
                list.Add((dt, new IntelWireItem(
                    Guid.NewGuid().ToString("N")[..10], title, feed.Source, feed.Category,
                    dt.ToString("yyyy-MM-dd HH:mm 'UTC'"), link,
                    desc.Length > 200 ? desc[..200] + "…" : desc,
                    new List<string>(), "NORMAL")));
            }
        }
        catch { /* skip malformed feed */ }
        return list;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 2. COUNTRY INSTABILITY & SOVEREIGN RISK INDEX (GDELT + BIS + VOL + OFAC)
    // ══════════════════════════════════════════════════════════════════════════

    private sealed record CountrySpec(string Code, string Name, string Region, string GdeltQuery, string ProxyEtf, string OfacKeyword);

    private static readonly CountrySpec[] TrackedCountries =
    [
        new("US", "United States", "Americas", "\"United States\" economy OR tariff OR federal", "SPY", "UNITED STATES"),
        new("CN", "China", "Asia", "China economy OR military OR taiwan OR sanctions", "FXI", "CHINA"),
        new("DE", "Germany", "Europe", "Germany economy OR energy OR bundesbank", "EWG", "GERMANY"),
        new("GB", "United Kingdom", "Europe", "\"United Kingdom\" OR Britain economy OR gilt", "EWU", "UNITED KINGDOM"),
        new("JP", "Japan", "Asia", "Japan yen OR boj OR economy", "EWJ", "JAPAN"),
        new("TW", "Taiwan", "Asia", "Taiwan strait OR semiconductor OR china", "EWT", "TAIWAN"),
        new("IN", "India", "Asia", "India economy OR trade OR border", "INDA", "INDIA"),
        new("KR", "South Korea", "Asia", "\"South Korea\" economy OR north korea OR exports", "EWY", "KOREA"),
        new("BR", "Brazil", "Americas", "Brazil economy OR central bank OR fiscal", "EWZ", "BRAZIL"),
        new("MX", "Mexico", "Americas", "Mexico tariff OR peso OR trade", "EWW", "MEXICO"),
        new("SA", "Saudi Arabia", "MENA", "\"Saudi Arabia\" oil OR opec OR middle east", "KSA", "SAUDI"),
        new("IL", "Israel", "MENA", "Israel conflict OR iran OR security", "EIS", "ISRAEL"),
        new("TR", "Turkey", "EMEA", "Turkey lira OR inflation OR central bank", "TUR", "TURKEY"),
        new("ZA", "South Africa", "EMEA", "\"South Africa\" economy OR rand OR power", "EZA", "SOUTH AFRICA"),
        new("RU", "Russia", "EMEA", "Russia sanctions OR ukraine OR oil", "USO", "RUSSIA"),
        new("IR", "Iran", "MENA", "Iran hormuz OR sanctions OR nuclear OR oil", "BNO", "IRAN"),
    ];

    public async Task<CountryRiskBoard> GetCountryRiskAsync(CancellationToken ct = default)
    {
        if (_ciiCache.Data != null && _ciiCache.Expires > DateTime.UtcNow)
            return _ciiCache.Data;

        var warnings = new ConcurrentBag<string>();
        var ofac = await EnsureOfacLoadedAsync(ct);

        using var sem = new SemaphoreSlim(5);
        var rows = new ConcurrentBag<CountryRiskRow>();

        var tasks = TrackedCountries.Select(async c =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var gdeltTask = FetchGdeltCountryPulseAsync(c.GdeltQuery, ct);
                var volTask = FetchCountryEtfRiskAsync(c.ProxyEtf, ct);
                var bisTask = FetchBisCreditToGdpAsync(c.Code, ct);
                await Task.WhenAll(gdeltTask, volTask, bisTask);

                var (artCount, avgTone, topHeadline) = gdeltTask.Result;
                var (annVol, chg21d) = volTask.Result;
                double? bisCredit = bisTask.Result;

                int ofacHits = ofac.Entities.Count(e =>
                    e.Program.Contains(c.OfacKeyword, StringComparison.OrdinalIgnoreCase) ||
                    e.Remarks.Contains(c.OfacKeyword, StringComparison.OrdinalIgnoreCase));

                // Score components (0–100, transparent deterministic weights)
                double gdeltVolNorm = Math.Clamp((artCount / 250.0) * 60.0, 0, 60);
                double gdeltTonePenalty = avgTone.HasValue ? Math.Clamp((-avgTone.Value) * 6.5, 0, 40) : 15.0;
                double gdeltScore = Math.Clamp(gdeltVolNorm + gdeltTonePenalty, 5, 100);

                double volScore = annVol.HasValue
                    ? Math.Clamp(((annVol.Value - 10.0) / 35.0) * 75.0 + Math.Max(0, -(chg21d ?? 0) * 2.5), 5, 100)
                    : 30.0;

                double ofacScore = ofacHits switch
                {
                    >= 500 => 95,
                    >= 100 => 75,
                    >= 25 => 50,
                    >= 5 => 25,
                    _ => 5,
                };

                double bisPenalty = bisCredit.HasValue ? Math.Clamp((bisCredit.Value - 140.0) * 0.45, 0, 30) : 0;

                double composite = Math.Round(Math.Clamp(
                    gdeltScore * 0.42 + volScore * 0.30 + ofacScore * 0.20 + bisPenalty * 0.80 * 0.10,
                    5, 99), 1);

                string tier = composite switch
                {
                    >= 68 => "CRITICAL",
                    >= 52 => "ELEVATED",
                    >= 36 => "WATCH",
                    _ => "STABLE",
                };

                rows.Add(new CountryRiskRow(
                    c.Code, c.Name, c.Region, c.ProxyEtf, composite, tier,
                    Math.Round(gdeltScore, 1), artCount, avgTone.HasValue ? Math.Round(avgTone.Value, 2) : null,
                    Math.Round(volScore, 1), annVol.HasValue ? Math.Round(annVol.Value, 1) : null,
                    chg21d.HasValue ? Math.Round(chg21d.Value, 2) : null,
                    bisCredit.HasValue ? Math.Round(bisCredit.Value, 1) : null,
                    ofacHits, topHeadline));
            }
            catch (Exception ex)
            {
                warnings.Add($"CII partial skip for {c.Code}: {ex.Message}");
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);

        var sorted = rows.OrderByDescending(r => r.CompositeScore).ToList();
        var board = new CountryRiskBoard
        {
            UpdatedAt = DateTime.UtcNow,
            Countries = sorted,
            CriticalCount = sorted.Count(r => r.Tier == "CRITICAL"),
            ElevatedCount = sorted.Count(r => r.Tier == "ELEVATED"),
            HighestRiskCountry = sorted.FirstOrDefault() is { } top ? $"{top.CountryName} ({top.CompositeScore:0.0})" : "—",
            Warnings = warnings.Take(6).ToList(),
        };

        if (sorted.Count > 0)
            _ciiCache = (DateTime.UtcNow.AddMinutes(30), board);

        return board;
    }

    private async Task<(int Count, double? AvgTone, string TopHeadline)> FetchGdeltCountryPulseAsync(string query, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.gdeltproject.org/api/v2/doc/doc?query={Uri.EscapeDataString(query)}&mode=ArtList&maxrecords=35&timespan=24h&format=json";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return (0, null, "");
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) return (0, null, "");

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("articles", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (0, null, "");

            int count = arr.GetArrayLength();
            var tones = new List<double>();
            string topHeadline = "";

            foreach (var art in arr.EnumerateArray())
            {
                if (string.IsNullOrEmpty(topHeadline) && art.TryGetProperty("title", out var tEl))
                    topHeadline = tEl.GetString()?.Trim() ?? "";
                if (art.TryGetProperty("tone", out var toneEl))
                {
                    if (toneEl.ValueKind == JsonValueKind.Number)
                        tones.Add(toneEl.GetDouble());
                    else if (toneEl.ValueKind == JsonValueKind.String &&
                             double.TryParse(toneEl.GetString()?.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var tv))
                        tones.Add(tv);
                }
            }

            // GDELT ArtList caps at maxrecords=35; scale up slightly if saturated
            int estCount = count >= 35 ? 180 : count * 4;
            double? avgTone = tones.Count > 0 ? tones.Average() : null;
            return (estCount, avgTone, topHeadline);
        }
        catch
        {
            return (0, null, "");
        }
    }

    private async Task<(double? AnnVolPct, double? Change21dPct)> FetchCountryEtfRiskAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var bars = await _marketData.GetHistoricalDataAsync(symbol, 50);
            if (bars == null || bars.Count < 22) return (null, null);
            var closes = bars.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
            if (closes.Count < 22) return (null, null);

            var rets = new List<double>();
            for (int i = closes.Count - 21; i < closes.Count; i++)
                rets.Add((closes[i] / closes[i - 1]) - 1.0);
            double mean = rets.Average();
            double vol = Math.Sqrt(rets.Average(r => (r - mean) * (r - mean))) * Math.Sqrt(252.0) * 100.0;
            double chg21 = ((closes[^1] / closes[^22]) - 1.0) * 100.0;
            return (vol, chg21);
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<double?> FetchBisCreditToGdpAsync(string countryCode, CancellationToken ct)
    {
        try
        {
            // BIS Total Credit to Private Non-Financial Sector (% of GDP)
            var url = $"https://stats.bis.org/api/v1/data/WS_TC/Q.{countryCode}.P.A.M.770.A?lastNObservations=1&format=csv";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var csv = await resp.Content.ReadAsStringAsync(ct);
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length < 2) return null;
            var headers = SplitCsvLine(lines[0]);
            var cols = SplitCsvLine(lines[^1]);
            int valCol = Array.FindIndex(headers, h => h.Equals("OBS_VALUE", StringComparison.OrdinalIgnoreCase));
            if (valCol >= 0 && cols.Length > valCol &&
                double.TryParse(cols[valCol].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                return v;
            return null;
        }
        catch
        {
            return null;
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 3. OFAC SANCTIONS & ENTITY SCREENER (US TREASURY LIVE SDN CSV)
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<OfacSearchResult> SearchOfacAsync(string? query = null, string? type = null, int limit = 80, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 10, 200);
        var (entities, programs, warnings) = await EnsureOfacLoadedAsync(ct);

        var filtered = entities.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(type) && !type.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(e => e.SdnType.Equals(type, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            filtered = filtered.Where(e =>
                terms.All(t =>
                    e.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    e.Program.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    e.Remarks.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    e.Title.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }

        var matchedList = filtered.ToList();
        return new OfacSearchResult
        {
            UpdatedAt = DateTime.UtcNow,
            TotalIndexedEntities = entities.Count,
            MatchCount = matchedList.Count,
            Query = query ?? "",
            TopPrograms = programs,
            Matches = matchedList.Take(limit).ToList(),
            Warnings = warnings,
        };
    }

    private async Task<(List<OfacEntityRow> Entities, List<OfacProgramStat> Programs, List<string> Warnings)> EnsureOfacLoadedAsync(CancellationToken ct)
    {
        if (_ofacCache.Entities != null && _ofacCache.Expires > DateTime.UtcNow)
            return (_ofacCache.Entities, _ofacCache.Programs, _ofacCache.Warnings);

        var warnings = new List<string>();
        var list = new List<OfacEntityRow>();
        var urls = new[]
        {
            "https://www.treasury.gov/ofac/downloads/sdn.csv",
            "https://sanctionslistservice.ofac.treas.gov/api/PublicationPreview/exports/SDN.CSV",
        };

        string? csv = null;
        foreach (var url in urls)
        {
            try
            {
                using var resp = await PublicHttp.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                {
                    csv = await resp.Content.ReadAsStringAsync(ct);
                    if (!string.IsNullOrWhiteSpace(csv)) break;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"OFAC endpoint warning: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(csv))
        {
            // SDN.CSV columns: 0=ent_num, 1=SDN_Name, 2=SDN_Type, 3=Program, 4=Title, 5=Call_Sign, 6=Vess_type, ..., 11=Remarks
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in lines)
            {
                var cols = SplitCsvLine(raw);
                if (cols.Length < 4) continue;
                var ent = CleanOfacField(cols[0]);
                var name = CleanOfacField(cols[1]);
                if (string.IsNullOrEmpty(name)) continue;
                var sdnType = CleanOfacField(cols[2]);
                if (string.IsNullOrEmpty(sdnType)) sdnType = "entity";
                var prog = CleanOfacField(cols[3]);
                var title = cols.Length > 4 ? CleanOfacField(cols[4]) : "";
                var vessel = cols.Length > 6 ? CleanOfacField(cols[6]) : "";
                var remarks = cols.Length > 11 ? CleanOfacField(cols[11]) : "";
                list.Add(new OfacEntityRow(ent, name, sdnType, prog, title, vessel, remarks));
            }
        }
        else
        {
            warnings.Add("Unable to download US Treasury OFAC SDN list");
        }

        var topPrograms = list
            .SelectMany(e => e.Program.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .GroupBy(p => p)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => new OfacProgramStat(g.Key, g.Count()))
            .ToList();

        if (list.Count > 0)
            _ofacCache = (DateTime.UtcNow.AddHours(12), list, topPrograms, warnings);

        return (list, topPrograms, warnings);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 4. POLYMARKET PREDICTION MARKETS & MACRO EVENT ODDS
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<PolymarketBoard> GetPolymarketOddsAsync(string? category = null, int limit = 40, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 10, 80);
        PolymarketBoard full;

        if (_polyCache.Data != null && _polyCache.Expires > DateTime.UtcNow)
        {
            full = _polyCache.Data;
        }
        else
        {
            full = await FetchPolymarketLiveAsync(ct);
            if (full.Markets.Count > 0)
                _polyCache = (DateTime.UtcNow.AddMinutes(5), full);
        }

        var filtered = full.Markets.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(m => m.Category.Equals(category, StringComparison.OrdinalIgnoreCase));

        var list = filtered.Take(limit).ToList();
        return new PolymarketBoard
        {
            UpdatedAt = full.UpdatedAt,
            TotalMarkets = list.Count,
            TotalVolume24hMillions = Math.Round(list.Sum(m => m.Volume24hUsd) / 1_000_000.0, 2),
            Markets = list,
            Warnings = full.Warnings,
        };
    }

    private async Task<PolymarketBoard> FetchPolymarketLiveAsync(CancellationToken ct)
    {
        var board = new PolymarketBoard();
        const string url = "https://gamma-api.polymarket.com/markets?active=true&closed=false&order=volume24hr&ascending=false&limit=80";

        try
        {
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                board.Warnings.Add($"Polymarket Gamma API HTTP {(int)resp.StatusCode}");
                return board;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return board;

            foreach (var m in doc.RootElement.EnumerateArray())
            {
                var q = GetJsonStr(m, "question");
                if (string.IsNullOrWhiteSpace(q)) continue;

                double vol24 = GetJsonDouble(m, "volume24hr");
                double volTotal = GetJsonDouble(m, "volumeNum");
                double liq = GetJsonDouble(m, "liquidityNum");
                if (vol24 <= 0 && liq < 5000) continue;

                double yesPct = ParsePolymarketYesPct(m);
                if (yesPct <= 0 || yesPct >= 100) continue; // skip settled / illiquid extremes

                var slug = GetJsonStr(m, "slug");
                var endDate = GetJsonStr(m, "endDate");
                if (endDate.Length >= 10) endDate = endDate[..10];

                var cat = ClassifyPolymarketQuestion(q);
                board.Markets.Add(new PolymarketMarketRow(
                    GetJsonStr(m, "id"),
                    q,
                    cat,
                    Math.Round(yesPct, 1),
                    Math.Round(100.0 - yesPct, 1),
                    Math.Round(vol24, 0),
                    Math.Round(volTotal, 0),
                    Math.Round(liq, 0),
                    endDate,
                    string.IsNullOrEmpty(slug) ? "https://polymarket.com" : $"https://polymarket.com/event/{slug}"));
            }

            board.Markets = board.Markets.OrderByDescending(m => m.Volume24hUsd).ToList();
            board.TotalMarkets = board.Markets.Count;
            board.TotalVolume24hMillions = Math.Round(board.Markets.Sum(m => m.Volume24hUsd) / 1_000_000.0, 2);
            board.UpdatedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            board.Warnings.Add($"Polymarket fetch failed: {ex.Message}");
        }

        return board;
    }

    private static double ParsePolymarketYesPct(JsonElement m)
    {
        if (!m.TryGetProperty("outcomePrices", out var op)) return 0;
        try
        {
            if (op.ValueKind == JsonValueKind.String)
            {
                var raw = op.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    using var arrDoc = JsonDocument.Parse(raw);
                    if (arrDoc.RootElement.ValueKind == JsonValueKind.Array && arrDoc.RootElement.GetArrayLength() > 0)
                    {
                        var first = arrDoc.RootElement[0].GetString() ?? arrDoc.RootElement[0].ToString();
                        if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                            return p * 100.0;
                    }
                }
            }
            else if (op.ValueKind == JsonValueKind.Array && op.GetArrayLength() > 0)
            {
                var first = op[0].ToString();
                if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                    return p * 100.0;
            }
        }
        catch { /* ignore malformed */ }
        return 0;
    }

    private static string ClassifyPolymarketQuestion(string q)
    {
        var l = q.ToLowerInvariant();
        if (l.Contains("fed") || l.Contains("fomc") || l.Contains("rate") || l.Contains("recession") || l.Contains("cpi") || l.Contains("inflation") || l.Contains("gdp"))
            return "Macro & Fed";
        if (l.Contains("tariff") || l.Contains("election") || l.Contains("senate") || l.Contains("president") || l.Contains("trump") || l.Contains("congress") || l.Contains("supreme court"))
            return "Policy & Elections";
        if (l.Contains("iran") || l.Contains("israel") || l.Contains("russia") || l.Contains("ukraine") || l.Contains("china") || l.Contains("taiwan") || l.Contains("ceasefire") || l.Contains("war") || l.Contains("nato"))
            return "Geopolitics";
        if (l.Contains("bitcoin") || l.Contains("btc") || l.Contains("eth") || l.Contains("solana") || l.Contains("crypto"))
            return "Crypto";
        if (l.Contains("ai") || l.Contains("openai") || l.Contains("nvidia") || l.Contains("apple") || l.Contains("tesla") || l.Contains("s&p") || l.Contains("nasdaq") || l.Contains("gold") || l.Contains("oil"))
            return "Markets & Tech";
        return "Other Events";
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 5. ALL-COUNTRY GLOBAL MACRO MAP & ON-DEMAND COUNTRY INTELLIGENCE DOSSIER
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<GlobalMacroMapBoard> GetGlobalMacroMapAsync(CancellationToken ct = default)
    {
        if (_globalMacroCache.Data != null && _globalMacroCache.Expires > DateTime.UtcNow)
            return _globalMacroCache.Data;

        var warnings = new List<string>();
        var metaTask = FetchWorldBankCountryMetaAsync(ct);
        var gdpTask = FetchWorldBankAllIndicatorAsync("NY.GDP.MKTP.CD", ct);
        var gdpGrTask = FetchWorldBankAllIndicatorAsync("NY.GDP.MKTP.KD.ZG", ct);
        var inflTask = FetchWorldBankAllIndicatorAsync("FP.CPI.TOTL.ZG", ct);
        var unempTask = FetchWorldBankAllIndicatorAsync("SL.UEM.TOTL.ZS", ct);
        var debtTask = FetchWorldBankAllIndicatorAsync("GC.DOD.TOTL.GD.ZS", ct);
        var cabTask = FetchWorldBankAllIndicatorAsync("BN.CAB.XOKA.GD.ZS", ct);
        var popTask = FetchWorldBankAllIndicatorAsync("SP.POP.TOTL", ct);
        var ofacTask = EnsureOfacLoadedAsync(ct);

        await Task.WhenAll(metaTask, gdpTask, gdpGrTask, inflTask, unempTask, debtTask, cabTask, popTask, ofacTask);

        var meta = metaTask.Result;
        var gdpMap = gdpTask.Result;
        var gdpGrMap = gdpGrTask.Result;
        var inflMap = inflTask.Result;
        var unempMap = unempTask.Result;
        var debtMap = debtTask.Result;
        var cabMap = cabTask.Result;
        var popMap = popTask.Result;
        var ofac = ofacTask.Result;

        if (meta.Count == 0)
            warnings.Add("World Bank country metadata unreachable; falling back to mapped jurisdictions.");

        // Map cached CII scores if already computed
        var ciiByCode = new Dictionary<string, CountryRiskRow>(StringComparer.OrdinalIgnoreCase);
        if (_ciiCache.Data != null)
        {
            foreach (var r in _ciiCache.Data.Countries)
                ciiByCode[r.CountryCode] = r;
        }

        // Union all ISO-2 codes from World Bank + CountryMarkets
        var allCodes = new HashSet<string>(meta.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in CountryMarkets.Keys) allCodes.Add(k);
        foreach (var k in gdpMap.Keys) allCodes.Add(k);

        var countries = new Dictionary<string, GlobalCountrySummaryRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var iso2 in allCodes)
        {
            if (iso2.Length != 2) continue;
            meta.TryGetValue(iso2, out var m);
            CountryMarkets.TryGetValue(iso2, out var mkt);

            string name = !string.IsNullOrWhiteSpace(m.Name) ? m.Name : iso2;
            string iso3 = !string.IsNullOrWhiteSpace(m.Iso3) ? m.Iso3 : iso2;
            string region = !string.IsNullOrWhiteSpace(m.Region) ? m.Region : "Global";

            double? gdpB = gdpMap.TryGetValue(iso2, out var gVal) ? Math.Round(gVal.Value / 1e9, 2) : null;
            double? gdpGr = gdpGrMap.TryGetValue(iso2, out var grVal) ? Math.Round(grVal.Value, 2) : null;
            double? infl = inflMap.TryGetValue(iso2, out var iVal) ? Math.Round(iVal.Value, 2) : null;
            double? unemp = unempMap.TryGetValue(iso2, out var uVal) ? Math.Round(uVal.Value, 2) : null;
            double? debt = debtMap.TryGetValue(iso2, out var dVal) ? Math.Round(dVal.Value, 1) : null;
            double? cab = cabMap.TryGetValue(iso2, out var cVal) ? Math.Round(cVal.Value, 2) : null;
            double? popM = popMap.TryGetValue(iso2, out var pVal) ? Math.Round(pVal.Value / 1e6, 2) : null;
            string? year = grVal.Year ?? iVal.Year ?? gVal.Year ?? uVal.Year;

            string ofacKey = mkt?.OfacKeyword ?? name.ToUpperInvariant();
            int ofacHits = ofacKey.Length >= 4
                ? ofac.Entities.Count(e =>
                    e.Program.Contains(ofacKey, StringComparison.OrdinalIgnoreCase) ||
                    e.Remarks.Contains(ofacKey, StringComparison.OrdinalIgnoreCase))
                : 0;

            double riskScore;
            string riskTier;
            if (ciiByCode.TryGetValue(iso2, out var ciiRow))
            {
                riskScore = ciiRow.CompositeScore;
                riskTier = ciiRow.Tier;
            }
            else
            {
                riskScore = ComputeMacroCompositeRisk(gdpGr, infl, unemp, debt, cab, ofacHits);
                riskTier = ClassifyRiskTier(riskScore);
            }

            countries[iso2] = new GlobalCountrySummaryRow(
                Iso2: iso2,
                Iso3: iso3,
                CountryName: name,
                Region: region,
                ProxyEtf: mkt?.Etf ?? "",
                FxPair: mkt?.FxPair ?? "",
                CurrencyCode: mkt?.Currency ?? "",
                GdpUsdBillions: gdpB,
                GdpGrowthPct: gdpGr,
                InflationPct: infl,
                UnemploymentPct: unemp,
                DebtToGdpPct: debt,
                CurrentAccountPct: cab,
                PopulationMillions: popM,
                MacroYear: year,
                OfacEntityCount: ofacHits,
                CompositeRiskScore: riskScore,
                RiskTier: riskTier);
        }

        var board = new GlobalMacroMapBoard
        {
            UpdatedAt = DateTime.UtcNow,
            TotalCountries = countries.Count,
            Countries = countries,
            Warnings = warnings,
        };

        if (countries.Count > 20)
            _globalMacroCache = (DateTime.UtcNow.AddHours(6), board);

        return board;
    }

    public async Task<CountryDossierResult> GetCountryDossierAsync(string iso2, string? fallbackName = null, CancellationToken ct = default)
    {
        var code = (iso2 ?? "US").Trim().ToUpperInvariant();
        if (code.Length > 3) code = code[..2];

        if (_countryDossierCache.TryGetValue(code, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Data;

        var warnings = new List<string>();
        var macroBoard = await GetGlobalMacroMapAsync(ct);
        macroBoard.Countries.TryGetValue(code, out var baseRow);
        CountryMarkets.TryGetValue(code, out var mkt);

        string countryName = !string.IsNullOrWhiteSpace(baseRow?.CountryName) && baseRow.CountryName != code
            ? baseRow.CountryName
            : (!string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : code);

        string gdeltQuery = $"\"{countryName}\" (economy OR market OR inflation OR \"central bank\" OR trade OR sanctions OR conflict)";
        string etfSym = mkt?.Etf ?? baseRow?.ProxyEtf ?? "";
        string fxSym = mkt?.FxPair ?? baseRow?.FxPair ?? "";

        var gdeltTask = FetchGdeltCountryDossierAsync(gdeltQuery, ct);
        var etfTask = !string.IsNullOrWhiteSpace(etfSym)
            ? FetchInstrumentSnapshotAsync(etfSym, ct)
            : Task.FromResult<(double? Last, double? Chg21d, double? AnnVol)>((null, null, null));
        var fxTask = !string.IsNullOrWhiteSpace(fxSym)
            ? FetchInstrumentSnapshotAsync(fxSym, ct)
            : Task.FromResult<(double? Last, double? Chg21d, double? AnnVol)>((null, null, null));
        var bisTask = FetchBisCreditToGdpAsync(code, ct);
        var ofacTask = EnsureOfacLoadedAsync(ct);

        await Task.WhenAll(gdeltTask, etfTask, fxTask, bisTask, ofacTask);

        var (artCount, avgTone, headlines) = gdeltTask.Result;
        var (etfLast, etfChg21, etfVol) = etfTask.Result;
        var (fxSpot, fxChg21, _) = fxTask.Result;
        double? bisCredit = bisTask.Result;
        var ofac = ofacTask.Result;

        string ofacKey = mkt?.OfacKeyword ?? countryName.ToUpperInvariant();
        var ofacMatches = ofacKey.Length >= 4
            ? ofac.Entities.Where(e =>
                e.Program.Contains(ofacKey, StringComparison.OrdinalIgnoreCase) ||
                e.Remarks.Contains(ofacKey, StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<OfacEntityRow>();

        var topPrograms = ofacMatches
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Program) ? "OTHER" : e.Program)
            .Select(g => new OfacProgramStat(g.Key, g.Count()))
            .OrderByDescending(p => p.Count)
            .Take(4)
            .ToList();

        double macroRisk = ComputeMacroCompositeRisk(
            baseRow?.GdpGrowthPct,
            baseRow?.InflationPct,
            baseRow?.UnemploymentPct,
            baseRow?.DebtToGdpPct,
            baseRow?.CurrentAccountPct,
            ofacMatches.Count);

        double gdeltVolNorm = Math.Clamp((artCount / 220.0) * 60.0, 0, 60);
        double gdeltTonePenalty = avgTone.HasValue ? Math.Clamp((-avgTone.Value) * 6.5, 0, 40) : 12.0;
        double gdeltScore = Math.Clamp(gdeltVolNorm + gdeltTonePenalty, 5, 100);
        double marketVolScore = etfVol.HasValue
            ? Math.Clamp(((etfVol.Value - 10.0) / 35.0) * 75.0 + Math.Max(0, -(etfChg21 ?? 0) * 2.5), 5, 100)
            : macroRisk;

        double composite = Math.Round(Math.Clamp(
            macroRisk * 0.45 + gdeltScore * 0.35 + marketVolScore * 0.20,
            5, 99), 1);

        var dossier = new CountryDossierResult
        {
            Iso2 = code,
            Iso3 = baseRow?.Iso3 ?? code,
            CountryName = countryName,
            Region = baseRow?.Region ?? "Global",
            UpdatedAt = DateTime.UtcNow,
            CompositeRiskScore = composite,
            RiskTier = ClassifyRiskTier(composite),

            GdpUsdBillions = baseRow?.GdpUsdBillions,
            GdpGrowthPct = baseRow?.GdpGrowthPct,
            InflationPct = baseRow?.InflationPct,
            UnemploymentPct = baseRow?.UnemploymentPct,
            DebtToGdpPct = baseRow?.DebtToGdpPct,
            CurrentAccountPct = baseRow?.CurrentAccountPct,
            PopulationMillions = baseRow?.PopulationMillions,
            BisCreditToGdpPct = bisCredit.HasValue ? Math.Round(bisCredit.Value, 1) : null,
            MacroYear = baseRow?.MacroYear,

            ProxyEtf = etfSym,
            EtfLastPrice = etfLast.HasValue ? Math.Round(etfLast.Value, 2) : null,
            EtfChange21dPct = etfChg21.HasValue ? Math.Round(etfChg21.Value, 2) : null,
            EtfAnnVolPct = etfVol.HasValue ? Math.Round(etfVol.Value, 1) : null,
            FxPair = fxSym,
            CurrencyCode = mkt?.Currency ?? baseRow?.CurrencyCode ?? "",
            FxSpot = fxSpot.HasValue ? Math.Round(fxSpot.Value, 4) : null,
            FxChange21dPct = fxChg21.HasValue ? Math.Round(fxChg21.Value, 2) : null,

            GdeltArticleCount24h = artCount,
            GdeltAvgTone = avgTone.HasValue ? Math.Round(avgTone.Value, 2) : null,
            OfacEntityCount = ofacMatches.Count,
            OfacTopPrograms = topPrograms,
            Headlines = headlines,
            Warnings = warnings,
        };

        _countryDossierCache[code] = (DateTime.UtcNow.AddMinutes(20), dossier);
        return dossier;
    }

    private static double ComputeMacroCompositeRisk(
        double? gdpGrowth, double? inflation, double? unemployment, double? debtToGdp, double? currentAccount, int ofacHits)
    {
        double inflStress = inflation.HasValue
            ? Math.Clamp(Math.Max(0, Math.Abs(inflation.Value - 2.2) * 3.0), 0, 55)
            : 16.0;
        double growthStress = gdpGrowth.HasValue
            ? Math.Clamp((2.5 - gdpGrowth.Value) * 6.5, 0, 35)
            : 12.0;
        double unempStress = unemployment.HasValue
            ? Math.Clamp((unemployment.Value - 4.0) * 1.8, 0, 25)
            : 8.0;
        double debtStress = debtToGdp.HasValue
            ? Math.Clamp((debtToGdp.Value - 55.0) * 0.28, 0, 22)
            : 6.0;
        double cabStress = currentAccount.HasValue && currentAccount.Value < -3.0
            ? Math.Clamp((-currentAccount.Value - 3.0) * 2.5, 0, 18)
            : 0.0;
        double ofacStress = ofacHits switch
        {
            >= 500 => 42,
            >= 100 => 30,
            >= 25 => 20,
            >= 5 => 10,
            _ => 0,
        };
        return Math.Round(Math.Clamp(12.0 + inflStress * 0.55 + growthStress * 0.50 + unempStress * 0.35 + debtStress * 0.40 + cabStress * 0.35 + ofacStress, 8, 97), 1);
    }

    private static string ClassifyRiskTier(double score) => score switch
    {
        >= 68 => "CRITICAL",
        >= 52 => "ELEVATED",
        >= 36 => "WATCH",
        _ => "STABLE",
    };

    private async Task<Dictionary<string, (string Iso3, string Name, string Region)>> FetchWorldBankCountryMetaAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var resp = await PublicHttp.GetAsync("https://api.worldbank.org/v2/country?format=json&per_page=320", ct);
            if (!resp.IsSuccessStatusCode) return map;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return map;

            foreach (var el in doc.RootElement[1].EnumerateArray())
            {
                string regionId = el.TryGetProperty("region", out var regEl) ? GetJsonStr(regEl, "id") : "";
                if (string.Equals(regionId, "NA", StringComparison.OrdinalIgnoreCase)) continue; // skip World Bank aggregate regions
                string iso2 = GetJsonStr(el, "iso2Code").Trim().ToUpperInvariant();
                string iso3 = GetJsonStr(el, "id").Trim().ToUpperInvariant();
                string name = GetJsonStr(el, "name").Trim();
                string regionName = el.TryGetProperty("region", out var rnEl) ? GetJsonStr(rnEl, "value") : "Global";
                if (iso2.Length == 2 && !string.IsNullOrWhiteSpace(name))
                    map[iso2] = (iso3, name, regionName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "World Bank country metadata fetch failed");
        }
        return map;
    }

    private async Task<Dictionary<string, (double Value, string? Year)>> FetchWorldBankAllIndicatorAsync(string indicator, CancellationToken ct)
    {
        var map = new Dictionary<string, (double, string?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var url = $"https://api.worldbank.org/v2/country/all/indicator/{indicator}?format=json&mrnev=1&per_page=350";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return map;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return map;

            foreach (var el in doc.RootElement[1].EnumerateArray())
            {
                if (!el.TryGetProperty("value", out var vEl) || vEl.ValueKind != JsonValueKind.Number) continue;
                string iso2 = el.TryGetProperty("country", out var cEl) ? GetJsonStr(cEl, "id").Trim().ToUpperInvariant() : "";
                if (iso2.Length != 2) continue;
                string? yr = GetJsonStr(el, "date");
                map[iso2] = (vEl.GetDouble(), string.IsNullOrWhiteSpace(yr) ? null : yr);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "World Bank indicator {Indicator} bulk fetch failed", indicator);
        }
        return map;
    }

    private async Task<(int Count, double? AvgTone, List<CountryHeadlineItem> Headlines)> FetchGdeltCountryDossierAsync(string query, CancellationToken ct)
    {
        var headlines = new List<CountryHeadlineItem>();
        try
        {
            var url = $"https://api.gdeltproject.org/api/v2/doc/doc?query={Uri.EscapeDataString(query)}&mode=ArtList&maxrecords=35&timespan=24h&format=json";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return (0, null, headlines);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) return (0, null, headlines);

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("articles", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (0, null, headlines);

            int count = arr.GetArrayLength();
            var tones = new List<double>();
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var art in arr.EnumerateArray())
            {
                string title = GetJsonStr(art, "title").Trim();
                string domain = GetJsonStr(art, "domain").Trim();
                string link = GetJsonStr(art, "url").Trim();
                string seenDate = GetJsonStr(art, "seendate").Trim();
                double? toneVal = null;

                if (art.TryGetProperty("tone", out var toneEl))
                {
                    if (toneEl.ValueKind == JsonValueKind.Number)
                        toneVal = toneEl.GetDouble();
                    else if (toneEl.ValueKind == JsonValueKind.String &&
                             double.TryParse(toneEl.GetString()?.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var tv))
                        toneVal = tv;
                }
                if (toneVal.HasValue) tones.Add(toneVal.Value);

                if (!string.IsNullOrWhiteSpace(title) && seenTitles.Add(title) && headlines.Count < 6)
                {
                    headlines.Add(new CountryHeadlineItem(
                        title,
                        string.IsNullOrWhiteSpace(domain) ? "GDELT" : domain,
                        link,
                        seenDate.Length >= 8 ? $"{seenDate[..4]}-{seenDate[4..6]}-{seenDate[6..8]}" : "",
                        toneVal.HasValue ? Math.Round(toneVal.Value, 1) : null));
                }
            }

            int estCount = count >= 35 ? 180 : count * 4;
            double? avgTone = tones.Count > 0 ? tones.Average() : null;
            return (estCount, avgTone, headlines);
        }
        catch
        {
            return (0, null, headlines);
        }
    }

    private async Task<(double? Last, double? Change21dPct, double? AnnVolPct)> FetchInstrumentSnapshotAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var bars = await _marketData.GetHistoricalDataAsync(symbol, 50);
            if (bars == null || bars.Count < 2) return (null, null, null);
            var closes = bars.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
            if (closes.Count < 2) return (null, null, null);
            double last = closes[^1];
            if (closes.Count < 22)
            {
                double chg = ((last / closes[0]) - 1.0) * 100.0;
                return (last, chg, null);
            }
            var rets = new List<double>();
            for (int i = closes.Count - 21; i < closes.Count; i++)
                rets.Add((closes[i] / closes[i - 1]) - 1.0);
            double mean = rets.Average();
            double vol = Math.Sqrt(rets.Average(r => (r - mean) * (r - mean))) * Math.Sqrt(252.0) * 100.0;
            double chg21 = ((closes[^1] / closes[^22]) - 1.0) * 100.0;
            return (last, chg21, vol);
        }
        catch
        {
            return (null, null, null);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string CleanHtml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var decoded = WebUtility.HtmlDecode(raw);
        var stripped = Regex.Replace(decoded, "<[^>]+>", " ");
        return Regex.Replace(stripped, @"\s+", " ").Trim();
    }

    private static DateTime ParseFeedDate(string raw)
    {
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dto))
            return dto.UtcDateTime;
        return DateTime.UtcNow;
    }

    private static string CleanOfacField(string s)
    {
        var t = s.Trim().Trim('"').Trim();
        return t == "-0-" ? "" : t;
    }

    private static string GetJsonStr(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.ToString();
    }

    private static double GetJsonDouble(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static string[] SplitCsvLine(string line)
    {
        var list = new List<string>();
        bool inQuotes = false;
        var cur = new System.Text.StringBuilder();
        foreach (char ch in line)
        {
            if (ch == '"') inQuotes = !inQuotes;
            else if (ch == ',' && !inQuotes) { list.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(ch);
        }
        list.Add(cur.ToString());
        return list.ToArray();
    }
}
