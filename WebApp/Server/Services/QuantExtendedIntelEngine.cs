using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using QuantResearchAgent.Services;

namespace Server.Services;

// ── 1. Tech, AI, Cloud Status & Cyber Models ─────────────────────────────────

public sealed record ServiceStatusRow(string Name, string Group, string Indicator, string Description, string Url);
public sealed record CisaKevRow(string CveId, string Vendor, string Product, string Name, string DateAdded, string KnownRansomware);
public sealed record RansomwareVictimRow(string Victim, string Group, string Country, string Activity, string Discovered);
public sealed record GithubTrendingRow(string FullName, string Description, string Language, int Stars, string CreatedAt, string Url);
public sealed record EquityPulseRow(string Symbol, string Name, string Group, double Price, double Change1dPct, double Change5dPct, double Change21dPct);

public sealed class TechCyberBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int DegradedServicesCount { get; set; }
    public int CisaKevTotalCount { get; set; }
    public List<ServiceStatusRow> Services { get; set; } = new();
    public List<CisaKevRow> RecentKev { get; set; } = new();
    public List<RansomwareVictimRow> RansomwareVictims { get; set; } = new();
    public List<GithubTrendingRow> GithubTrending { get; set; } = new();
    public List<EquityPulseRow> TechCyberEquities { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── 2. Energy Atlas, Pipelines & Critical Minerals Models ────────────────────

public sealed record PipelineCorridorRow(
    string Name,
    string Region,
    string Type,
    double CapacityMbdOrBcm,
    string Unit,
    string BypassRole,
    string Status,
    double FromLat,
    double FromLon,
    double ToLat,
    double ToLon,
    string Tickers);

public sealed record FuelPriceRow(string SeriesId, string Name, string Unit, double? Latest, string Date, double? Change4W);

public sealed class EnergyMineralsBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double HormuzBypassCapacityMbd { get; set; }
    public List<PipelineCorridorRow> Pipelines { get; set; } = new();
    public List<FuelPriceRow> FuelPrices { get; set; } = new();
    public List<EquityPulseRow> CriticalMinerals { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── 3. Live Natural Hazards (USGS Quakes + NASA EONET) Models ────────────────

public sealed record HazardEventRow(
    string Id,
    string Kind, // EARTHQUAKE | WILDFIRE | STORM | VOLCANO | FLOOD | HAZARD
    string Title,
    string Severity, // CRITICAL | HIGH | MEDIUM | WATCH
    double Lat,
    double Lon,
    double? Magnitude,
    string TimeUtc,
    string Source,
    string Url);

public sealed class LiveHazardsBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int QuakeCount24h { get; set; }
    public int ActiveWildfiresCount { get; set; }
    public int ActiveStormsVolcanoesCount { get; set; }
    public double? MaxMagnitude24h { get; set; }
    public List<HazardEventRow> Events { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── 4. Market Breadth, WSB Scanner, China/GCC & Airlines Pulse ───────────────

public sealed record BreadthSpreadRow(string Pair, string Label, double Ratio, double Change5dPct, double Change21dPct, string Signal);
public sealed record WsbTickerMention(string Ticker, int Mentions, int TotalScore, string SamplePost, string Subreddit);

public sealed class AltPulseBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string BreadthRegime { get; set; } = "NEUTRAL";
    public List<BreadthSpreadRow> BreadthSpreads { get; set; } = new();
    public List<EquityPulseRow> NqLeaders { get; set; } = new();
    public List<WsbTickerMention> WsbTrending { get; set; } = new();
    public List<EquityPulseRow> ChinaGulfAirlines { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── 5. Progress, Breakthroughs, Conservation & Clean Energy Models ───────────

public sealed record ProgressStoryRow(string Title, string Source, string Category, string PublishedUtc, string Summary, string Url);
public sealed record GlobalProgressStat(string Indicator, string Label, double Value, string Year, string Unit);

public sealed class ProgressBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<GlobalProgressStat> WorldStats { get; set; } = new();
    public List<ProgressStoryRow> Stories { get; set; } = new();
    public List<EquityPulseRow> CleanEnergyEquities { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Extended Live Intelligence Engine: Cloud/AI Status & Cyber (CISA KEV, Ransomware.live, GitHub),
/// Energy Pipelines & Critical Minerals, USGS/NASA Natural Hazards, Market Breadth / WSB / China / GCC / Airlines,
/// and Science Breakthroughs / Conservation / Positive Progress.
/// </summary>
public sealed class QuantExtendedIntelEngine
{
    private readonly MarketDataService _marketData;
    private readonly ILogger<QuantExtendedIntelEngine> _logger;

    private static readonly HttpClient PublicHttp = CreateClient();

    private static (DateTime Expires, TechCyberBoard? Data) _techCache;
    private static (DateTime Expires, EnergyMineralsBoard? Data) _energyCache;
    private static (DateTime Expires, LiveHazardsBoard? Data) _hazardsCache;
    private static (DateTime Expires, AltPulseBoard? Data) _altCache;
    private static (DateTime Expires, ProgressBoard? Data) _progressCache;

    public QuantExtendedIntelEngine(MarketDataService marketData, ILogger<QuantExtendedIntelEngine> logger)
    {
        _marketData = marketData;
        _logger = logger;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(16) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FeenQR-Research/1.0 (research@feenqr.local)");
        return client;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 1. TECH, AI, CLOUD SERVICE STATUS & CYBERSECURITY
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<TechCyberBoard> GetTechCyberAsync(CancellationToken ct = default)
    {
        if (_techCache.Data != null && _techCache.Expires > DateTime.UtcNow)
            return _techCache.Data;

        var board = new TechCyberBoard();
        var warnings = new ConcurrentBag<string>();

        var statusTask = FetchServiceStatusesAsync(ct);
        var kevTask = FetchCisaKevAsync(warnings, ct);
        var ransomTask = FetchRansomwareVictimsAsync(warnings, ct);
        var ghTask = FetchGithubTrendingAsync(warnings, ct);
        var eqTask = FetchEquityPulseAsync(
        [
            ("NVDA", "NVIDIA", "AI Semis"),
            ("TSM", "TSMC", "AI Semis"),
            ("ASML", "ASML", "AI Semis"),
            ("AVGO", "Broadcom", "AI Semis"),
            ("MSFT", "Microsoft", "Cloud/AI"),
            ("CRWD", "CrowdStrike", "Cybersecurity"),
            ("PANW", "Palo Alto Networks", "Cybersecurity"),
            ("NET", "Cloudflare", "Cloud Infra"),
            ("PLTR", "Palantir", "AI Defense"),
        ], ct);

        await Task.WhenAll(statusTask, kevTask, ransomTask, ghTask, eqTask);

        board.Services = statusTask.Result;
        board.DegradedServicesCount = board.Services.Count(s => !s.Indicator.Equals("none", StringComparison.OrdinalIgnoreCase) && !s.Indicator.Equals("operational", StringComparison.OrdinalIgnoreCase));
        board.RecentKev = kevTask.Result.Items;
        board.CisaKevTotalCount = kevTask.Result.Total;
        board.RansomwareVictims = ransomTask.Result;
        board.GithubTrending = ghTask.Result;
        board.TechCyberEquities = eqTask.Result;
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        _techCache = (DateTime.UtcNow.AddMinutes(10), board);
        return board;
    }

    private async Task<List<ServiceStatusRow>> FetchServiceStatusesAsync(CancellationToken ct)
    {
        var endpoints = new (string Name, string Group, string ApiUrl, string PageUrl)[]
        {
            ("OpenAI", "AI Labs", "https://status.openai.com/api/v2/status.json", "https://status.openai.com"),
            ("Anthropic", "AI Labs", "https://status.anthropic.com/api/v2/status.json", "https://status.anthropic.com"),
            ("GitHub", "Dev/Cloud", "https://www.githubstatus.com/api/v2/status.json", "https://www.githubstatus.com"),
            ("Cloudflare", "Infra/CDN", "https://www.cloudflarestatus.com/api/v2/status.json", "https://www.cloudflarestatus.com"),
            ("Datadog", "Observability", "https://status.datadoghq.com/api/v2/status.json", "https://status.datadoghq.com"),
            ("Vercel", "Cloud/Edge", "https://www.vercel-status.com/api/v2/status.json", "https://www.vercel-status.com"),
            ("Stripe", "FinTech", "https://status.stripe.com/api/v2/status.json", "https://status.stripe.com"),
            ("Reddit", "Social", "https://www.redditstatus.com/api/v2/status.json", "https://www.redditstatus.com"),
            ("Atlassian", "Enterprise", "https://status.atlassian.com/api/v2/status.json", "https://status.atlassian.com"),
        };

        var results = new ConcurrentBag<(int Idx, ServiceStatusRow Row)>();
        var tasks = endpoints.Select(async (ep, idx) =>
        {
            try
            {
                using var resp = await PublicHttp.GetAsync(ep.ApiUrl, ct);
                if (!resp.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("status", out var st))
                {
                    var ind = GetJsonStr(st, "indicator");
                    var desc = GetJsonStr(st, "description");
                    results.Add((idx, new ServiceStatusRow(ep.Name, ep.Group, string.IsNullOrEmpty(ind) ? "none" : ind, string.IsNullOrEmpty(desc) ? "Operational" : desc, ep.PageUrl)));
                }
            }
            catch { /* skip unreachable statuspage */ }
        });
        await Task.WhenAll(tasks);
        return results.OrderBy(r => r.Idx).Select(r => r.Row).ToList();
    }

    private async Task<(int Total, List<CisaKevRow> Items)> FetchCisaKevAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            const string url = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warnings.Add($"CISA KEV HTTP {(int)resp.StatusCode}");
                return (0, new());
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("vulnerabilities", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (0, new());

            var all = new List<CisaKevRow>();
            foreach (var v in arr.EnumerateArray())
            {
                all.Add(new CisaKevRow(
                    GetJsonStr(v, "cveID"),
                    GetJsonStr(v, "vendorProject"),
                    GetJsonStr(v, "product"),
                    GetJsonStr(v, "vulnerabilityName"),
                    GetJsonStr(v, "dateAdded"),
                    GetJsonStr(v, "knownRansomwareCampaignUse")));
            }
            var recent = all.OrderByDescending(x => x.DateAdded).Take(18).ToList();
            return (all.Count, recent);
        }
        catch (Exception ex)
        {
            warnings.Add($"CISA KEV unavailable: {ex.Message}");
            return (0, new());
        }
    }

    private async Task<List<RansomwareVictimRow>> FetchRansomwareVictimsAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            using var resp = await PublicHttp.GetAsync("https://api.ransomware.live/v2/recentvictims", ct);
            if (!resp.IsSuccessStatusCode) return new();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new();

            var list = new List<RansomwareVictimRow>();
            foreach (var v in doc.RootElement.EnumerateArray().Take(18))
            {
                var victim = GetJsonStr(v, "victim");
                if (string.IsNullOrWhiteSpace(victim)) victim = GetJsonStr(v, "post_title");
                var group = GetJsonStr(v, "group");
                if (string.IsNullOrWhiteSpace(group)) group = GetJsonStr(v, "group_name");
                var country = GetJsonStr(v, "country");
                var act = GetJsonStr(v, "activity");
                var disc = GetJsonStr(v, "discovered");
                if (disc.Length >= 10) disc = disc[..10];
                if (!string.IsNullOrWhiteSpace(victim))
                    list.Add(new RansomwareVictimRow(victim, group, string.IsNullOrEmpty(country) ? "—" : country, string.IsNullOrEmpty(act) ? "—" : act, disc));
            }
            return list;
        }
        catch (Exception ex)
        {
            warnings.Add($"Ransomware.live skipped: {ex.Message}");
            return new();
        }
    }

    private async Task<List<GithubTrendingRow>> FetchGithubTrendingAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            var since = DateTime.UtcNow.AddDays(-14).ToString("yyyy-MM-dd");
            var url = $"https://api.github.com/search/repositories?q=created:%3E{since}+stars:%3E50&sort=stars&order=desc&per_page=12";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await PublicHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return new();

            var list = new List<GithubTrendingRow>();
            foreach (var r in items.EnumerateArray())
            {
                var desc = GetJsonStr(r, "description");
                if (desc.Length > 120) desc = desc[..120] + "…";
                var created = GetJsonStr(r, "created_at");
                if (created.Length >= 10) created = created[..10];
                list.Add(new GithubTrendingRow(
                    GetJsonStr(r, "full_name"),
                    desc,
                    string.IsNullOrEmpty(GetJsonStr(r, "language")) ? "—" : GetJsonStr(r, "language"),
                    (int)GetJsonDouble(r, "stargazers_count"),
                    created,
                    GetJsonStr(r, "html_url")));
            }
            return list;
        }
        catch (Exception ex)
        {
            warnings.Add($"GitHub trending skipped: {ex.Message}");
            return new();
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 2. ENERGY ATLAS: PIPELINES, HORMUZ BYPASS, FUEL PRICES & CRITICAL MINERALS
    // ══════════════════════════════════════════════════════════════════════════

    private static readonly PipelineCorridorRow[] StrategicPipelines =
    [
        new("East-West (Petroline)", "Saudi Arabia", "Crude Oil", 5.0, "mb/d", "Primary Hormuz Bypass → Red Sea (Yanbu)", "OPERATIONAL", 26.0, 49.6, 24.08, 38.06, "BZ=F, KSA, FRO"),
        new("Habshan–Fujairah (ADCOP)", "UAE", "Crude Oil", 1.8, "mb/d", "Direct Hormuz Bypass → Gulf of Oman", "OPERATIONAL", 23.9, 53.6, 25.13, 56.34, "BZ=F, UAE, STNG"),
        new("SUMED Pipeline", "Egypt", "Crude Oil", 2.5, "mb/d", "Suez Canal Crude Bypass (Ain Sokhna → Med)", "OPERATIONAL", 29.6, 32.3, 31.1, 29.8, "BZ=F, FRO, STNG"),
        new("Baku–Tbilisi–Ceyhan (BTC)", "Caucasus / Med", "Crude Oil", 1.2, "mb/d", "Caspian Oil Bypass of Bosporus Strait", "OPERATIONAL", 40.4, 49.9, 36.85, 35.9, "BZ=F, BP, XLE"),
        new("Kirkuk–Ceyhan (ITP)", "Iraq / Turkey", "Crude Oil", 1.4, "mb/d", "Northern Iraq Export Corridor", "CONSTRAINED", 35.47, 44.39, 36.85, 35.9, "BZ=F, CL=F"),
        new("Trans Mountain (TMX)", "Canada", "Crude Oil", 0.89, "mb/d", "Alberta Heavy Crude → Pacific Coast", "OPERATIONAL", 53.54, -113.49, 49.28, -123.12, "CNQ, SU, CVE"),
        new("Power of Siberia", "Russia / China", "Natural Gas", 38.0, "bcm/y", "Siberian Gas Pivot to China", "OPERATIONAL", 62.0, 129.7, 50.25, 127.5, "NG=F, FXI"),
        new("TurkStream", "Black Sea / Europe", "Natural Gas", 31.5, "bcm/y", "Southeastern Europe Gas Corridor", "OPERATIONAL", 44.9, 37.3, 41.6, 28.1, "NG=F, EWG"),
    ];

    public async Task<EnergyMineralsBoard> GetEnergyMineralsAsync(CancellationToken ct = default)
    {
        if (_energyCache.Data != null && _energyCache.Expires > DateTime.UtcNow)
            return _energyCache.Data;

        var board = new EnergyMineralsBoard
        {
            Pipelines = StrategicPipelines.ToList(),
            HormuzBypassCapacityMbd = 6.8, // Petroline 5.0 + ADCOP 1.8
        };

        var fuelSpecs = new (string Id, string Name, string Unit)[]
        {
            ("GASREGW", "US Retail Regular Gasoline", "$/gal"),
            ("GASDESW", "US Retail Diesel Fuel", "$/gal"),
            ("DCOILWTICO", "WTI Spot Crude (Cushing)", "$/bbl"),
            ("DCOILBRENTEU", "Brent Spot Crude (Europe)", "$/bbl"),
            ("DHHNGSP", "Henry Hub Natural Gas Spot", "$/MMBtu"),
        };

        var fuelTasks = fuelSpecs.Select(async f =>
        {
            var pts = await FetchFredSeriesAsync(f.Id, ct);
            var last = pts.LastOrDefault();
            var prev4 = pts.Count >= 5 ? pts[^5] : pts.FirstOrDefault();
            double? delta = (last != null && prev4 != null && prev4.Value > 0)
                ? Math.Round(((last.Value / prev4.Value) - 1.0) * 100.0, 2)
                : null;
            return new FuelPriceRow(f.Id, f.Name, f.Unit, last != null ? Math.Round(last.Value, 2) : null, last?.Date ?? "—", delta);
        });

        var mineralsTask = FetchEquityPulseAsync(
        [
            ("HG=F", "Copper Futures", "Base Metals"),
            ("FCX", "Freeport-McMoRan", "Copper/Gold"),
            ("SCCO", "Southern Copper", "Copper"),
            ("LIT", "Global X Lithium & Battery", "Critical Minerals"),
            ("ALB", "Albemarle", "Lithium"),
            ("URA", "Global X Uranium ETF", "Uranium"),
            ("CCJ", "Cameco", "Uranium"),
            ("REMX", "VanEck Rare Earth / Strategic", "Rare Earths"),
            ("MP", "MP Materials", "Rare Earths"),
            ("BHP", "BHP Group", "Diversified Mining"),
            ("RIO", "Rio Tinto", "Iron Ore / Aluminum"),
            ("VALE", "Vale S.A.", "Iron Ore / Nickel"),
            ("NEM", "Newmont", "Gold Mining"),
        ], ct);

        var fuels = await Task.WhenAll(fuelTasks);
        board.FuelPrices = fuels.ToList();
        board.CriticalMinerals = await mineralsTask;
        board.UpdatedAt = DateTime.UtcNow;

        _energyCache = (DateTime.UtcNow.AddHours(2), board);
        return board;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 3. LIVE NATURAL HAZARDS (USGS M4.5+ EARTHQUAKES + NASA EONET)
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<LiveHazardsBoard> GetLiveHazardsAsync(CancellationToken ct = default)
    {
        if (_hazardsCache.Data != null && _hazardsCache.Expires > DateTime.UtcNow)
            return _hazardsCache.Data;

        var board = new LiveHazardsBoard();
        var warnings = new ConcurrentBag<string>();

        var usgsTask = FetchUsgsQuakesAsync(warnings, ct);
        var eonetTask = FetchNasaEonetAsync(warnings, ct);
        await Task.WhenAll(usgsTask, eonetTask);

        var quakes = usgsTask.Result;
        var eonet = eonetTask.Result;
        var combined = quakes.Concat(eonet).OrderByDescending(e => e.TimeUtc).ToList();

        board.Events = combined;
        board.QuakeCount24h = quakes.Count;
        board.MaxMagnitude24h = quakes.Where(q => q.Magnitude.HasValue).Select(q => q.Magnitude!.Value).DefaultIfEmpty().Max();
        if (quakes.Count == 0) board.MaxMagnitude24h = null;
        board.ActiveWildfiresCount = eonet.Count(e => e.Kind == "WILDFIRE");
        board.ActiveStormsVolcanoesCount = eonet.Count(e => e.Kind is "STORM" or "VOLCANO");
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        if (combined.Count > 0)
            _hazardsCache = (DateTime.UtcNow.AddMinutes(15), board);

        return board;
    }

    private async Task<List<HazardEventRow>> FetchUsgsQuakesAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var list = new List<HazardEventRow>();
        try
        {
            const string url = "https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/4.5_day.geojson";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("features", out var feats) || feats.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var f in feats.EnumerateArray().Take(30))
            {
                if (!f.TryGetProperty("properties", out var p) || !f.TryGetProperty("geometry", out var g)) continue;
                if (!g.TryGetProperty("coordinates", out var coords) || coords.GetArrayLength() < 2) continue;
                double lon = coords[0].GetDouble();
                double lat = coords[1].GetDouble();
                double mag = GetJsonDouble(p, "mag");
                var place = GetJsonStr(p, "place");
                long timeMs = p.TryGetProperty("time", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt64() : 0;
                var timeStr = timeMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(timeMs).UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'") : "";
                string sev = mag >= 6.5 ? "CRITICAL" : mag >= 5.5 ? "HIGH" : "MEDIUM";
                list.Add(new HazardEventRow(
                    GetJsonStr(f, "id"),
                    "EARTHQUAKE",
                    $"M{mag:0.1} — {place}",
                    sev, lat, lon, Math.Round(mag, 1), timeStr, "USGS", GetJsonStr(p, "url")));
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"USGS Earthquakes skipped: {ex.Message}");
        }
        return list;
    }

    private async Task<List<HazardEventRow>> FetchNasaEonetAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var list = new List<HazardEventRow>();
        try
        {
            const string url = "https://eonet.gsfc.nasa.gov/api/v3/events?status=open&limit=35";
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var ev in events.EnumerateArray())
            {
                if (!ev.TryGetProperty("geometry", out var geom) || geom.ValueKind != JsonValueKind.Array || geom.GetArrayLength() == 0)
                    continue;
                var latestGeo = geom[geom.GetArrayLength() - 1];
                if (!latestGeo.TryGetProperty("coordinates", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() < 2)
                    continue;
                if (c[0].ValueKind != JsonValueKind.Number || c[1].ValueKind != JsonValueKind.Number) continue;

                double lon = c[0].GetDouble();
                double lat = c[1].GetDouble();
                var title = GetJsonStr(ev, "title");
                var dateStr = GetJsonStr(latestGeo, "date");
                if (dateStr.Length >= 16) dateStr = dateStr[..16].Replace('T', ' ') + " UTC";

                string catId = "";
                if (ev.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array && cats.GetArrayLength() > 0)
                    catId = GetJsonStr(cats[0], "id").ToLowerInvariant();

                string kind = catId switch
                {
                    "wildfires" => "WILDFIRE",
                    "severestorms" => "STORM",
                    "volcanoes" => "VOLCANO",
                    "floods" => "FLOOD",
                    _ => "HAZARD",
                };
                string sev = kind is "STORM" or "VOLCANO" ? "HIGH" : "MEDIUM";
                string link = ev.TryGetProperty("sources", out var srcs) && srcs.ValueKind == JsonValueKind.Array && srcs.GetArrayLength() > 0
                    ? GetJsonStr(srcs[0], "url") : "";

                list.Add(new HazardEventRow(
                    GetJsonStr(ev, "id"), kind, title, sev, lat, lon, null, dateStr, "NASA EONET", link));
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"NASA EONET skipped: {ex.Message}");
        }
        return list;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 4. MARKET BREADTH, NQ PULSE, WSB REDDIT SCANNER, CHINA/GCC & AIRLINES
    // ══════════════════════════════════════════════════════════════════════════

    private static readonly HashSet<string> RedditStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "THE","AND","FOR","ARE","BUT","NOT","YOU","ALL","CAN","HER","WAS","ONE","OUR","OUT","DAY","GET","HAS","HIM","HIS","HOW",
        "ITS","MAY","NEW","NOW","OLD","SEE","TWO","WAY","WHO","BOY","DID","PUT","SAY","SHE","TOO","USE","USD","USA","CEO","CFO",
        "GDP","CPI","FED","SEC","IPO","ETF","WSB","YOLO","DD","PSA","IMO","LMAO","LOL","WTF","FOMO","ATH","EOD","AH","PM","AM",
        "EPS","PE","IV","DTE","ITM","OTM","ATM","CALL","CALLS","PUTS","BUY","SELL","HOLD","LONG","SHORT","BULL","BEAR","MOON",
        "RED","GREEN","CASH","DEBT","RATE","YIELD","BOND","STOCK","MARKET","TRADE","NEWS","EDIT","POST","TLDR","FREE","REAL",
        "HIGH","LOW","NEXT","LAST","THIS","THAT","WITH","FROM","WILL","JUST","WHAT","WHEN","LIKE","MORE","BEEN","HAVE","THEY",
        "YOUR","THAN","INTO","OVER","SOME","ONLY","VERY","MAKE","TIME","YEAR","WEEK","GOOD","BEST","LOOK","BACK","DOWN","EVEN"
    };

    public async Task<AltPulseBoard> GetAltPulseAsync(CancellationToken ct = default)
    {
        if (_altCache.Data != null && _altCache.Expires > DateTime.UtcNow)
            return _altCache.Data;

        var board = new AltPulseBoard();
        var warnings = new ConcurrentBag<string>();

        var breadthTask = ComputeBreadthSpreadsAsync(ct);
        var nqTask = FetchEquityPulseAsync(
        [
            ("QQQ", "Nasdaq 100 ETF", "Index"),
            ("NVDA", "NVIDIA", "Mag 7"),
            ("AAPL", "Apple", "Mag 7"),
            ("MSFT", "Microsoft", "Mag 7"),
            ("AMZN", "Amazon", "Mag 7"),
            ("META", "Meta Platforms", "Mag 7"),
            ("GOOGL", "Alphabet", "Mag 7"),
            ("TSLA", "Tesla", "Mag 7"),
        ], ct);
        var wsbTask = FetchRedditWsbTrendingAsync(warnings, ct);
        var geoEqTask = FetchEquityPulseAsync(
        [
            ("FXI", "China Large-Cap", "China Activity"),
            ("KWEB", "China Internet", "China Activity"),
            ("ASHR", "CSI 300 A-Shares", "China Activity"),
            ("BDRY", "Breakwave Dry Bulk Shipping", "China Logistics"),
            ("KSA", "Saudi Arabia (Tadawul)", "Gulf / GCC"),
            ("UAE", "United Arab Emirates", "Gulf / GCC"),
            ("QAT", "Qatar Equities", "Gulf / GCC"),
            ("JETS", "US Global Jets ETF", "Airlines"),
            ("DAL", "Delta Air Lines", "Airlines"),
            ("UAL", "United Airlines", "Airlines"),
            ("RYAAY", "Ryanair Holdings", "Airlines"),
        ], ct);

        await Task.WhenAll(breadthTask, nqTask, wsbTask, geoEqTask);

        board.BreadthSpreads = breadthTask.Result;
        board.NqLeaders = nqTask.Result;
        board.WsbTrending = wsbTask.Result;
        board.ChinaGulfAirlines = geoEqTask.Result;

        int riskOnSignals = board.BreadthSpreads.Count(b => b.Change21dPct > 0.5);
        int riskOffSignals = board.BreadthSpreads.Count(b => b.Change21dPct < -0.5);
        board.BreadthRegime = (riskOnSignals, riskOffSignals) switch
        {
            ( >= 3, <= 1) => "BROAD RISK-ON PARTICIPATION",
            ( <= 1, >= 3) => "NARROW / DEFENSIVE BREADTH",
            _ => "ROTATIONAL / MIXED BREADTH",
        };
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        _altCache = (DateTime.UtcNow.AddMinutes(10), board);
        return board;
    }

    private async Task<List<BreadthSpreadRow>> ComputeBreadthSpreadsAsync(CancellationToken ct)
    {
        var pairs = new (string Num, string Den, string Label)[]
        {
            ("RSP", "SPY", "Equal-Weight vs Cap-Weight S&P"),
            ("IWM", "SPY", "Small Caps vs Large Caps"),
            ("SMH", "QQQ", "Semiconductors vs Nasdaq 100"),
            ("SPHB", "SPLV", "High Beta vs Low Volatility"),
            ("HYG", "TLT", "High Yield Credit vs Treasuries"),
        };

        var syms = pairs.SelectMany(p => new[] { p.Num, p.Den }).Distinct().ToList();
        var seriesMap = new ConcurrentDictionary<string, List<double>>();

        await Task.WhenAll(syms.Select(async s =>
        {
            try
            {
                var bars = await _marketData.GetHistoricalDataAsync(s, 40);
                if (bars != null && bars.Count >= 22)
                    seriesMap[s] = bars.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(v => v > 0).ToList();
            }
            catch { /* skip */ }
        }));

        var list = new List<BreadthSpreadRow>();
        foreach (var (num, den, label) in pairs)
        {
            if (!seriesMap.TryGetValue(num, out var a) || !seriesMap.TryGetValue(den, out var b)) continue;
            int n = Math.Min(a.Count, b.Count);
            if (n < 22) continue;

            double rNow = a[^1] / b[^1];
            double r5 = a[^6] / b[^6];
            double r21 = a[^22] / b[^22];
            double chg5 = ((rNow / r5) - 1.0) * 100.0;
            double chg21 = ((rNow / r21) - 1.0) * 100.0;

            string sig = chg21 >= 1.5 ? "RISK-ON EXPANDING" : chg21 <= -1.5 ? "RISK-OFF / NARROWING" : "NEUTRAL";
            list.Add(new BreadthSpreadRow($"{num}/{den}", label, Math.Round(rNow, 3), Math.Round(chg5, 2), Math.Round(chg21, 2), sig));
        }
        return list;
    }

    private async Task<List<WsbTickerMention>> FetchRedditWsbTrendingAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var subs = new[] { "wallstreetbets", "stocks" };
        var counts = new Dictionary<string, (int Mentions, int Score, string Sample, string Sub)>(StringComparer.OrdinalIgnoreCase);

        foreach (var sub in subs)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.reddit.com/r/{sub}/hot.json?limit=35");
                req.Headers.UserAgent.ParseAdd("FeenQR-Quant/1.0 (by /u/feenqr_research)");
                using var resp = await PublicHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    warnings.Add($"Reddit r/{sub} HTTP {(int)resp.StatusCode}");
                    continue;
                }
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("children", out var children))
                    continue;

                foreach (var child in children.EnumerateArray())
                {
                    if (!child.TryGetProperty("data", out var post)) continue;
                    var title = GetJsonStr(post, "title");
                    var body = GetJsonStr(post, "selftext");
                    int score = (int)GetJsonDouble(post, "score");
                    var text = $"{title} {(body.Length > 400 ? body[..400] : body)}";

                    var matches = Regex.Matches(text, @"(?:\$([A-Z]{2,5})\b|\b([A-Z]{2,5})\b)");
                    var seenInPost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Match m in matches)
                    {
                        var tk = !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
                        if (string.IsNullOrEmpty(tk) || RedditStopWords.Contains(tk)) continue;
                        // Require $ prefix OR length 3-5 uppercase to cut noise
                        bool hadDollar = !string.IsNullOrEmpty(m.Groups[1].Value);
                        if (!hadDollar && tk.Length < 3) continue;
                        if (!seenInPost.Add(tk)) continue;

                        if (counts.TryGetValue(tk, out var cur))
                            counts[tk] = (cur.Mentions + 1, cur.Score + Math.Max(1, score), cur.Sample, cur.Sub);
                        else
                            counts[tk] = (1, Math.Max(1, score), title.Length > 90 ? title[..90] + "…" : title, $"r/{sub}");
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Reddit r/{sub} skipped: {ex.Message}");
            }
        }

        return counts
            .Where(kv => kv.Value.Mentions >= 2 || kv.Value.Score >= 250)
            .OrderByDescending(kv => kv.Value.Mentions * 200 + kv.Value.Score)
            .Take(16)
            .Select(kv => new WsbTickerMention(kv.Key.ToUpperInvariant(), kv.Value.Mentions, kv.Value.Score, kv.Value.Sample, kv.Value.Sub))
            .ToList();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 5. HUMAN PROGRESS, BREAKTHROUGHS, CONSERVATION & CLEAN ENERGY
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<ProgressBoard> GetProgressGoodNewsAsync(CancellationToken ct = default)
    {
        if (_progressCache.Data != null && _progressCache.Expires > DateTime.UtcNow)
            return _progressCache.Data;

        var board = new ProgressBoard();
        var warnings = new ConcurrentBag<string>();

        var feeds = new (string Source, string Category, string Url)[]
        {
            ("Good News Network", "Good News", "https://www.goodnewsnetwork.org/feed/"),
            ("Positive.News", "Good News", "https://www.positive.news/feed/"),
            ("Reasons to be Cheerful", "Solutions", "https://reasonstobecheerful.world/feed/"),
            ("Mongabay", "Conservation", "https://news.mongabay.com/feed/"),
            ("Nature News", "Breakthroughs", "https://www.nature.com/nature.rss"),
            ("ScienceDaily", "Breakthroughs", "https://www.sciencedaily.com/rss/top/science.xml"),
            ("Singularity Hub", "Tech Progress", "https://singularityhub.com/feed/"),
        };

        var storiesBag = new ConcurrentBag<(DateTime Dt, ProgressStoryRow Row)>();
        var feedTasks = feeds.Select(async f =>
        {
            try
            {
                using var resp = await PublicHttp.GetAsync(f.Url, ct);
                if (!resp.IsSuccessStatusCode) return;
                var xml = await resp.Content.ReadAsStringAsync(ct);
                var doc = XDocument.Parse(xml);
                foreach (var el in doc.Descendants().Where(e => e.Name.LocalName is "item" or "entry").Take(6))
                {
                    var title = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName == "title")?.Value ?? "");
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    var linkEl = el.Elements().FirstOrDefault(x => x.Name.LocalName == "link");
                    var url = linkEl?.Attribute("href")?.Value?.Trim() ?? linkEl?.Value?.Trim() ?? "";
                    var desc = CleanHtml(el.Elements().FirstOrDefault(x => x.Name.LocalName is "description" or "summary")?.Value ?? "");
                    var pubRaw = el.Elements().FirstOrDefault(x => x.Name.LocalName is "pubDate" or "updated" or "published")?.Value ?? "";
                    var dt = DateTimeOffset.TryParse(pubRaw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dto)
                        ? dto.UtcDateTime : DateTime.UtcNow;
                    storiesBag.Add((dt, new ProgressStoryRow(title, f.Source, f.Category, dt.ToString("yyyy-MM-dd HH:mm 'UTC'"), desc.Length > 180 ? desc[..180] + "…" : desc, url)));
                }
            }
            catch { /* skip slow feed */ }
        });

        var wbTask = FetchWorldBankProgressStatsAsync(ct);
        var eqTask = FetchEquityPulseAsync(
        [
            ("ICLN", "iShares Global Clean Energy", "Clean Energy"),
            ("TAN", "Invesco Solar ETF", "Solar"),
            ("FAN", "First Trust Wind Energy", "Wind"),
            ("FSLR", "First Solar", "Solar Mfg"),
            ("NEE", "NextEra Energy", "Renewables Utility"),
            ("ENPH", "Enphase Energy", "Solar Tech"),
        ], ct);

        await Task.WhenAll(Task.WhenAll(feedTasks), wbTask, eqTask);

        board.Stories = storiesBag.OrderByDescending(x => x.Dt).Select(x => x.Row).Take(32).ToList();
        board.WorldStats = wbTask.Result;
        board.CleanEnergyEquities = eqTask.Result;
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        if (board.Stories.Count > 0 || board.WorldStats.Count > 0)
            _progressCache = (DateTime.UtcNow.AddMinutes(30), board);

        return board;
    }

    private async Task<List<GlobalProgressStat>> FetchWorldBankProgressStatsAsync(CancellationToken ct)
    {
        var specs = new (string Code, string Label, string Unit)[]
        {
            ("EG.FEC.RNEW.ZS", "Global Renewable Energy Share", "%"),
            ("SP.DYN.LE00.IN", "Global Life Expectancy", "yrs"),
            ("IT.NET.USER.ZS", "Global Internet Access", "%"),
            ("EG.ELC.ACCS.ZS", "Global Electricity Access", "%"),
        };

        var stats = new ConcurrentBag<(int Idx, GlobalProgressStat Stat)>();
        await Task.WhenAll(specs.Select(async (s, idx) =>
        {
            try
            {
                var url = $"https://api.worldbank.org/v2/country/WLD/indicator/{s.Code}?format=json&mrv=5";
                using var resp = await PublicHttp.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return;
                foreach (var row in doc.RootElement[1].EnumerateArray())
                {
                    if (row.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.Number)
                    {
                        stats.Add((idx, new GlobalProgressStat(s.Code, s.Label, Math.Round(vEl.GetDouble(), 1), GetJsonStr(row, "date"), s.Unit)));
                        break;
                    }
                }
            }
            catch { /* skip */ }
        }));
        return stats.OrderBy(x => x.Idx).Select(x => x.Stat).ToList();
    }

    // ── Shared Helpers ────────────────────────────────────────────────────────

    private async Task<List<EquityPulseRow>> FetchEquityPulseAsync((string Sym, string Name, string Group)[] specs, CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(6);
        var bag = new ConcurrentBag<(int Idx, EquityPulseRow Row)>();

        await Task.WhenAll(specs.Select(async (s, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var raw = await _marketData.GetHistoricalDataAsync(s.Sym, 40);
                if (raw == null || raw.Count < 22) return;
                var px = raw.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(v => v > 0).ToList();
                if (px.Count < 22) return;

                double last = px[^1];
                double chg1 = ((last / px[^2]) - 1.0) * 100.0;
                double chg5 = ((last / px[^6]) - 1.0) * 100.0;
                double chg21 = ((last / px[^22]) - 1.0) * 100.0;
                bag.Add((idx, new EquityPulseRow(s.Sym, s.Name, s.Group, Math.Round(last, 2), Math.Round(chg1, 2), Math.Round(chg5, 2), Math.Round(chg21, 2))));
            }
            catch { /* skip */ }
            finally { sem.Release(); }
        }));

        return bag.OrderBy(x => x.Idx).Select(x => x.Row).ToList();
    }

    private static async Task<List<FredSpreadPoint>> FetchFredSeriesAsync(string seriesId, CancellationToken ct)
    {
        var url = $"https://fred.stlouisfed.org/graph/fredgraph.csv?id={Uri.EscapeDataString(seriesId)}";
        string? csv = null;
        try
        {
            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = "curl",
                ArgumentList = { "-fsSL", "--max-time", "12", "-A", "FeenQR/1.0", url },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            proc.Start();
            csv = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0) csv = null;
        }
        catch { csv = null; }

        var pts = new List<FredSpreadPoint>();
        if (!string.IsNullOrWhiteSpace(csv))
        {
            foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    pts.Add(new FredSpreadPoint(parts[0], val));
            }
        }
        return pts;
    }

    private static string CleanHtml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return Regex.Replace(Regex.Replace(WebUtility.HtmlDecode(raw), "<[^>]+>", " "), @"\s+", " ").Trim();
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
}
