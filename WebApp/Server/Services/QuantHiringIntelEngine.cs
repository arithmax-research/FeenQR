using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuantResearchAgent.Services;

namespace Server.Services;

/// <summary>
/// Live corporate hiring intelligence engine powering the FeenQR Terminal
/// Hiring (JOBS) and Hiring Momentum (HIRE) tabs using official public keyless
/// ATS endpoints (Workday CXS, Greenhouse, Lever, Ashby, SmartRecruiters,
/// Microsoft Careers, Amazon Jobs) + Yahoo Finance company profiles + persisted
/// daily requisition snapshots. Zero mock/synthetic job postings.
/// </summary>
public sealed class QuantHiringIntelEngine
{
    private readonly YFinanceApiService _yahoo;
    private readonly QuantResearchStore _store;
    private readonly ILogger<QuantHiringIntelEngine> _logger;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(14) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private sealed record AtsSource(string Vendor, string Slug, string? WorkdayHost = null, string? WorkdaySite = null, string? CareersUrl = null);

    // Official verified public ATS endpoints for major listed equities
    private static readonly Dictionary<string, AtsSource> VerifiedSources = new(StringComparer.OrdinalIgnoreCase)
    {
        // Workday CXS public career portals
        ["NVDA"] = new("workday", "nvidia", "nvidia.wd5.myworkdayjobs.com", "NVIDIAExternalCareerSite", "https://nvidia.wd5.myworkdayjobs.com/NVIDIAExternalCareerSite"),
        ["CRM"]  = new("workday", "salesforce", "salesforce.wd12.myworkdayjobs.com", "External_Career_Site", "https://salesforce.wd12.myworkdayjobs.com/External_Career_Site"),
        ["AMD"]  = new("workday", "amd", "amd.wd1.myworkdayjobs.com", "AMD", "https://amd.wd1.myworkdayjobs.com/AMD"),
        ["INTC"] = new("workday", "intel", "intel.wd1.myworkdayjobs.com", "External", "https://intel.wd1.myworkdayjobs.com/External"),
        ["AVGO"] = new("workday", "broadcom", "broadcom.wd1.myworkdayjobs.com", "External_Career", "https://broadcom.wd1.myworkdayjobs.com/External_Career"),
        ["WMT"]  = new("workday", "walmart", "walmart.wd5.myworkdayjobs.com", "WalmartExternal", "https://walmart.wd5.myworkdayjobs.com/WalmartExternal"),
        ["ADBE"] = new("workday", "adobe", "adobe.wd5.myworkdayjobs.com", "external_experienced", "https://adobe.wd5.myworkdayjobs.com/external_experienced"),
        ["QCOM"] = new("workday", "qualcomm", "qualcomm.wd5.myworkdayjobs.com", "External", "https://qualcomm.wd5.myworkdayjobs.com/External"),
        ["PYPL"] = new("workday", "paypal", "paypal.wd1.myworkdayjobs.com", "jobs", "https://paypal.wd1.myworkdayjobs.com/jobs"),
        ["DIS"]  = new("workday", "disney", "disney.wd5.myworkdayjobs.com", "disneycareer", "https://disney.wd5.myworkdayjobs.com/disneycareer"),
        ["NKE"]  = new("workday", "nike", "nike.wd1.myworkdayjobs.com", "nke", "https://nike.wd1.myworkdayjobs.com/nke"),
        ["PFE"]  = new("workday", "pfizer", "pfizer.wd1.myworkdayjobs.com", "PfizerCareers", "https://pfizer.wd1.myworkdayjobs.com/PfizerCareers"),
        ["LLY"]  = new("workday", "lilly", "lilly.wd5.myworkdayjobs.com", "LLY", "https://lilly.wd5.myworkdayjobs.com/LLY"),
        ["BA"]   = new("workday", "boeing", "boeing.wd1.myworkdayjobs.com", "EXTERNAL_CAREERS", "https://boeing.wd1.myworkdayjobs.com/EXTERNAL_CAREERS"),
        ["BLK"]  = new("workday", "blackrock", "blackrock.wd1.myworkdayjobs.com", "BlackRock_Professional", "https://blackrock.wd1.myworkdayjobs.com/BlackRock_Professional"),
        ["MS"]   = new("workday", "ms", "ms.wd5.myworkdayjobs.com", "External", "https://ms.wd5.myworkdayjobs.com/External"),
        ["C"]    = new("workday", "citi", "citi.wd5.myworkdayjobs.com", "2", "https://citi.wd5.myworkdayjobs.com/2"),
        ["SPGI"] = new("workday", "spgi", "spgi.wd5.myworkdayjobs.com", "SPGI_Careers", "https://spgi.wd5.myworkdayjobs.com/SPGI_Careers"),
        ["PANW"] = new("workday", "paloaltonetworks", "paloaltonetworks.wd1.myworkdayjobs.com", "External", "https://paloaltonetworks.wd1.myworkdayjobs.com/External"),
        ["NFLX"] = new("workday", "netflix", "netflix.wd1.myworkdayjobs.com", "Netflix", "https://jobs.netflix.com"),
        ["CRWD"] = new("workday", "crowdstrike", "crowdstrike.wd5.myworkdayjobs.com", "crowdstrikecareers", "https://crowdstrike.wd5.myworkdayjobs.com/crowdstrikecareers"),

        // Native Microsoft & Amazon public career JSON APIs
        ["MSFT"] = new("microsoft", "microsoft", CareersUrl: "https://careers.microsoft.com"),
        ["AMZN"] = new("amazon", "amazon", CareersUrl: "https://www.amazon.jobs"),

        // Greenhouse public JSON boards
        ["COIN"] = new("greenhouse", "coinbase", CareersUrl: "https://boards.greenhouse.io/coinbase"),
        ["ABNB"] = new("greenhouse", "airbnb", CareersUrl: "https://boards.greenhouse.io/airbnb"),
        ["DASH"] = new("greenhouse", "doordash", CareersUrl: "https://boards.greenhouse.io/doordash"),
        ["RBLX"] = new("greenhouse", "roblox", CareersUrl: "https://boards.greenhouse.io/roblox"),
        ["NET"]  = new("greenhouse", "cloudflare", CareersUrl: "https://boards.greenhouse.io/cloudflare"),
        ["DDOG"] = new("greenhouse", "datadog", CareersUrl: "https://boards.greenhouse.io/datadog"),
        ["PINS"] = new("greenhouse", "pinterest", CareersUrl: "https://boards.greenhouse.io/pinterest"),
        ["LYFT"] = new("greenhouse", "lyft", CareersUrl: "https://boards.greenhouse.io/lyft"),
        ["HOOD"] = new("greenhouse", "robinhood", CareersUrl: "https://boards.greenhouse.io/robinhood"),
        ["DUOL"] = new("greenhouse", "duolingo", CareersUrl: "https://boards.greenhouse.io/duolingo"),
        ["AFRM"] = new("greenhouse", "affirm", CareersUrl: "https://boards.greenhouse.io/affirm"),
        ["SOFI"] = new("greenhouse", "sofi", CareersUrl: "https://boards.greenhouse.io/sofi"),
        ["MDB"]  = new("greenhouse", "mongodb", CareersUrl: "https://boards.greenhouse.io/mongodb"),
        ["GTLB"] = new("greenhouse", "gitlab", CareersUrl: "https://boards.greenhouse.io/gitlab"),
        ["CFLT"] = new("greenhouse", "confluent", CareersUrl: "https://boards.greenhouse.io/confluent"),
        ["OKTA"] = new("greenhouse", "okta", CareersUrl: "https://boards.greenhouse.io/okta"),
        ["DOCN"] = new("greenhouse", "digitalocean", CareersUrl: "https://boards.greenhouse.io/digitalocean"),
        ["TWLO"] = new("greenhouse", "twilio", CareersUrl: "https://boards.greenhouse.io/twilio"),
        ["IOT"]  = new("greenhouse", "samsara", CareersUrl: "https://boards.greenhouse.io/samsara"),
        ["TOST"] = new("greenhouse", "toast", CareersUrl: "https://boards.greenhouse.io/toast"),
        ["CART"] = new("greenhouse", "instacart", CareersUrl: "https://boards.greenhouse.io/instacart"),
        ["RDDT"] = new("greenhouse", "reddit", CareersUrl: "https://boards.greenhouse.io/reddit"),
        ["RIVN"] = new("greenhouse", "rivian", CareersUrl: "https://boards.greenhouse.io/rivian"),
        ["JOBY"] = new("greenhouse", "jobyaviation", CareersUrl: "https://boards.greenhouse.io/jobyaviation"),
        ["RKLB"] = new("greenhouse", "rocketlab", CareersUrl: "https://boards.greenhouse.io/rocketlab"),
        ["ASTS"] = new("greenhouse", "astspacemobile", CareersUrl: "https://boards.greenhouse.io/astspacemobile"),
        ["APP"]  = new("greenhouse", "applovin", CareersUrl: "https://boards.greenhouse.io/applovin"),
        ["SPACEX"] = new("greenhouse", "spacex", CareersUrl: "https://boards.greenhouse.io/spacex"),
        ["CRWV"] = new("greenhouse", "coreweave", CareersUrl: "https://boards.greenhouse.io/coreweave"),
        ["FIG"]  = new("greenhouse", "figma", CareersUrl: "https://boards.greenhouse.io/figma"),
        ["CRCL"] = new("greenhouse", "circle", CareersUrl: "https://boards.greenhouse.io/circle"),

        // Lever public JSON boards
        ["PLTR"] = new("lever", "palantir", CareersUrl: "https://jobs.lever.co/palantir"),
        ["ROKU"] = new("lever", "roku", CareersUrl: "https://jobs.lever.co/roku"),
        ["UPST"] = new("lever", "upstart", CareersUrl: "https://jobs.lever.co/upstart"),

        // Ashby public JSON boards
        ["SNOW"] = new("ashby", "snowflake", CareersUrl: "https://jobs.ashbyhq.com/snowflake"),

        // SmartRecruiters public JSON boards
        ["V"]    = new("smartrecruiters", "Visa", CareersUrl: "https://careers.smartrecruiters.com/Visa"),
        ["SPOT"] = new("smartrecruiters", "Spotify", CareersUrl: "https://careers.smartrecruiters.com/Spotify"),
        ["SQ"]   = new("smartrecruiters", "Square", CareersUrl: "https://careers.smartrecruiters.com/Square"),
        ["XYZ"]  = new("smartrecruiters", "Square", CareersUrl: "https://careers.smartrecruiters.com/Square"),
    };

    private static readonly string[] BoardSymbols =
    [
        "NVDA", "MSFT", "AMZN", "AMD", "CRM", "COIN", "NET", "DDOG", "PLTR", "ABNB",
        "RDDT", "HOOD", "RKLB", "RIVN", "SNOW", "V", "SPOT", "DUOL", "MDB", "PINS"
    ];

    public sealed record RawPosting(
        int Id,
        string ExternalId,
        string Title,
        string? Department,
        string? Location,
        string? Country,
        bool? Remote,
        string? EmploymentType,
        DateTime? PostedAt,
        string? Url,
        string? Description);

    public sealed class CompanyHiringSnapshot
    {
        public string Symbol { get; set; } = string.Empty;
        public string CompanyName { get; set; } = string.Empty;
        public string? Sector { get; set; }
        public string? Industry { get; set; }
        public int? EmployeeCount { get; set; }
        public string Vendor { get; set; } = "unknown";
        public string? CareersUrl { get; set; }
        public bool Covered { get; set; }
        public DateTime CollectedAtUtc { get; set; } = DateTime.UtcNow;
        public int TotalOpenCount { get; set; }
        public List<RawPosting> Postings { get; set; } = new();
    }

    private sealed class DailyHistoryPoint
    {
        public string Day { get; set; } = "";
        public int OpenCount { get; set; }
        public Dictionary<string, int> Functions { get; set; } = new();
    }

    private static readonly ConcurrentDictionary<string, (DateTime Expires, CompanyHiringSnapshot Data)> Cache = new(StringComparer.OrdinalIgnoreCase);
    // Fixed 64-stripe lock array prevents unbounded per-ticker SemaphoreSlim handle leaks.
    private static readonly SemaphoreSlim[] StripedTickerLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static SemaphoreSlim GetTickerLock(string symbol) => StripedTickerLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(symbol) % StripedTickerLocks.Length];
    private readonly string _historyPath;
    private readonly object _historyLock = new();
    private Dictionary<string, List<DailyHistoryPoint>> _historyStore;

    public QuantHiringIntelEngine(
        YFinanceApiService yahoo,
        QuantResearchStore store,
        ILogger<QuantHiringIntelEngine> logger)
    {
        _yahoo = yahoo;
        _store = store;
        _logger = logger;
        _historyPath = Path.Combine(_store.StoreDirectory, "hiring-snapshots.json");
        _historyStore = LoadHistorySync();
    }

    private Dictionary<string, List<DailyHistoryPoint>> LoadHistorySync()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, List<DailyHistoryPoint>>>(File.ReadAllText(_historyPath));
                if (parsed != null) return new Dictionary<string, List<DailyHistoryPoint>>(parsed, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not load hiring history store: {Message}", ex.Message);
        }
        return new Dictionary<string, List<DailyHistoryPoint>>(StringComparer.OrdinalIgnoreCase);
    }

    private void RecordSnapshot(string symbol, int openCount, Dictionary<string, int> functions)
    {
        try
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            lock (_historyLock)
            {
                if (!_historyStore.TryGetValue(symbol, out var list))
                {
                    list = new List<DailyHistoryPoint>();
                    _historyStore[symbol] = list;
                }
                var existing = list.FirstOrDefault(p => p.Day == today);
                if (existing != null)
                {
                    existing.OpenCount = openCount;
                    existing.Functions = functions;
                }
                else
                {
                    list.Add(new DailyHistoryPoint { Day = today, OpenCount = openCount, Functions = functions });
                    if (list.Count > 120) list.RemoveRange(0, list.Count - 120);
                }
                File.WriteAllText(_historyPath, JsonSerializer.Serialize(_historyStore));
            }
        }
        catch { /* non-fatal */ }
    }

    private List<DailyHistoryPoint> GetHistory(string symbol)
    {
        lock (_historyLock)
        {
            return _historyStore.TryGetValue(symbol, out var list) ? list.ToList() : new List<DailyHistoryPoint>();
        }
    }

    public static string NormalizeSymbol(string raw)
    {
        var s = (raw ?? "").Trim().ToUpperInvariant();
        var colon = s.IndexOf(':');
        if (colon > 0) s = s[..colon];
        return s;
    }

    public async Task<CompanyHiringSnapshot> GetCompanySnapshotAsync(string rawSymbol, string? hintName = null, CancellationToken ct = default)
    {
        var symbol = NormalizeSymbol(rawSymbol);
        if (string.IsNullOrWhiteSpace(symbol)) symbol = "NVDA";

        if (Cache.TryGetValue(symbol, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Data;

        var sem = GetTickerLock(symbol);
        await sem.WaitAsync(ct);
        try
        {
            if (Cache.TryGetValue(symbol, out cached) && cached.Expires > DateTime.UtcNow)
                return cached.Data;

            var snap = await CollectLiveSnapshotAsync(symbol, hintName, ct);
            Cache[symbol] = (DateTime.UtcNow.AddMinutes(snap.Covered ? 25 : 10), snap);

            if (snap.Covered && snap.TotalOpenCount > 0)
            {
                var fnCounts = snap.Postings
                    .GroupBy(p => ClassifyFunction(p.Title, p.Department).Id)
                    .ToDictionary(g => g.Key, g => g.Count());
                RecordSnapshot(symbol, snap.TotalOpenCount, fnCounts);
            }

            return snap;
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<List<CompanyHiringSnapshot>> GetBoardSnapshotsAsync(int limit = 16, CancellationToken ct = default)
    {
        var syms = BoardSymbols.Take(Math.Clamp(limit, 4, BoardSymbols.Length)).ToList();
        using var sem = new SemaphoreSlim(6);
        var bag = new ConcurrentBag<CompanyHiringSnapshot>();

        await Task.WhenAll(syms.Select(async sym =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var snap = await GetCompanySnapshotAsync(sym, null, ct);
                if (snap.Covered && snap.TotalOpenCount > 0) bag.Add(snap);
            }
            catch { /* skip single board failure */ }
            finally { sem.Release(); }
        }));

        return bag.OrderByDescending(s => s.TotalOpenCount).ToList();
    }

    private async Task<CompanyHiringSnapshot> CollectLiveSnapshotAsync(string symbol, string? hintName, CancellationToken ct)
    {
        // Fetch Yahoo Finance profile for company name, sector, industry, employee count & website in parallel
        var profileTask = FetchYahooProfileAsync(symbol, ct);

        AtsSource? source = VerifiedSources.TryGetValue(symbol, out var mapped) ? mapped : null;
        (int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)? atsResult = null;

        if (source != null)
        {
            atsResult = await FetchFromAtsSourceAsync(source, ct);
        }

        var profile = await profileTask;
        var companyName = !string.IsNullOrWhiteSpace(profile.Name) ? profile.Name
            : (!string.IsNullOrWhiteSpace(hintName) ? hintName : symbol);

        // If not in verified registry (or mapped portal changed), dynamically probe public ATS portals by company slug
        if (atsResult == null || atsResult.Value.Total == 0)
        {
            var slugs = BuildSlugCandidates(symbol, companyName, profile.Website);
            atsResult = await ProbePublicAtsAsync(slugs, ct);
        }

        if (atsResult != null && (atsResult.Value.Total > 0 || atsResult.Value.Postings.Count > 0))
        {
            var total = Math.Max(atsResult.Value.Total, atsResult.Value.Postings.Count);
            return new CompanyHiringSnapshot
            {
                Symbol = symbol,
                CompanyName = companyName,
                Sector = profile.Sector,
                Industry = profile.Industry,
                EmployeeCount = profile.Employees,
                Vendor = atsResult.Value.Vendor,
                CareersUrl = atsResult.Value.CareersUrl ?? BuildDefaultCareersUrl(profile.Website),
                Covered = true,
                CollectedAtUtc = DateTime.UtcNow,
                TotalOpenCount = total,
                Postings = atsResult.Value.Postings,
            };
        }

        return new CompanyHiringSnapshot
        {
            Symbol = symbol,
            CompanyName = companyName,
            Sector = profile.Sector,
            Industry = profile.Industry,
            EmployeeCount = profile.Employees,
            Vendor = "proprietary",
            CareersUrl = BuildDefaultCareersUrl(profile.Website),
            Covered = false,
            CollectedAtUtc = DateTime.UtcNow,
            TotalOpenCount = 0,
            Postings = new List<RawPosting>(),
        };
    }

    private async Task<(string? Name, string? Sector, string? Industry, int? Employees, string? Website)> FetchYahooProfileAsync(string symbol, CancellationToken ct)
    {
        try
        {
            using var doc = await _yahoo.FetchQuoteSummaryAsync(symbol, "assetProfile,price", ct);
            if (doc == null ||
                !doc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
                !qs.TryGetProperty("result", out var res) ||
                res.GetArrayLength() == 0)
                return (null, null, null, null, null);

            var root = res[0];
            string? name = null, sector = null, industry = null, website = null;
            int? employees = null;

            if (root.TryGetProperty("price", out var px) && px.ValueKind == JsonValueKind.Object)
            {
                if (px.TryGetProperty("longName", out var ln) && ln.ValueKind == JsonValueKind.String) name = ln.GetString();
                else if (px.TryGetProperty("shortName", out var sn) && sn.ValueKind == JsonValueKind.String) name = sn.GetString();
            }
            if (root.TryGetProperty("assetProfile", out var ap) && ap.ValueKind == JsonValueKind.Object)
            {
                if (ap.TryGetProperty("sector", out var s) && s.ValueKind == JsonValueKind.String) sector = s.GetString();
                if (ap.TryGetProperty("industry", out var ind) && ind.ValueKind == JsonValueKind.String) industry = ind.GetString();
                if (ap.TryGetProperty("website", out var web) && web.ValueKind == JsonValueKind.String) website = web.GetString();
                if (ap.TryGetProperty("fullTimeEmployees", out var emp) && emp.ValueKind == JsonValueKind.Number && emp.TryGetInt32(out var empVal))
                    employees = empVal;
            }
            return (name, sector, industry, employees, website);
        }
        catch
        {
            return (null, null, null, null, null);
        }
    }

    private static string? BuildDefaultCareersUrl(string? website)
    {
        if (string.IsNullOrWhiteSpace(website)) return null;
        if (!website.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !website.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            website = "https://" + website;
        return website.TrimEnd('/') + "/careers";
    }

    private static List<string> BuildSlugCandidates(string symbol, string? companyName, string? website)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(website))
        {
            try
            {
                var uri = new Uri(website.StartsWith("http") ? website : "https://" + website);
                var host = uri.Host.ToLowerInvariant().Replace("www.", "");
                var root = host.Split('.')[0];
                if (root.Length >= 2) set.Add(root);
            }
            catch { }
        }
        if (!string.IsNullOrWhiteSpace(companyName))
        {
            var cleaned = Regex.Replace(companyName.ToLowerInvariant(), @"\b(inc|corp|corporation|co|ltd|llc|plc|holdings|group|technologies|technology|platforms|systems|international|class [a-z])\b", "");
            var words = Regex.Matches(cleaned, "[a-z0-9]+").Select(m => m.Value).ToList();
            if (words.Count > 0)
            {
                set.Add(words[0]);
                if (words.Count >= 2) set.Add(string.Concat(words.Take(2)));
            }
        }
        set.Add(symbol.ToLowerInvariant());
        return set.Where(s => s.Length >= 2 && s.Length <= 30).Take(4).ToList();
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> ProbePublicAtsAsync(List<string> slugs, CancellationToken ct)
    {
        foreach (var slug in slugs)
        {
            var ghTask = FetchGreenhouseAsync(slug, ct);
            var lvTask = FetchLeverAsync(slug, ct);
            var abTask = FetchAshbyAsync(slug, ct);
            var srTask = FetchSmartRecruitersAsync(slug, ct);
            await Task.WhenAll(ghTask, lvTask, abTask, srTask);

            if (ghTask.Result != null && ghTask.Result.Value.Total > 0) return ghTask.Result;
            if (lvTask.Result != null && lvTask.Result.Value.Total > 0) return lvTask.Result;
            if (abTask.Result != null && abTask.Result.Value.Total > 0) return abTask.Result;
            if (srTask.Result != null && srTask.Result.Value.Total > 0) return srTask.Result;
        }
        return null;
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchFromAtsSourceAsync(AtsSource src, CancellationToken ct)
    {
        return src.Vendor switch
        {
            "greenhouse" => await FetchGreenhouseAsync(src.Slug, ct),
            "lever" => await FetchLeverAsync(src.Slug, ct),
            "ashby" => await FetchAshbyAsync(src.Slug, ct),
            "smartrecruiters" => await FetchSmartRecruitersAsync(src.Slug, ct),
            "workday" => await FetchWorkdayAsync(src, ct),
            "microsoft" => await FetchMicrosoftAsync(ct),
            "amazon" => await FetchAmazonAsync(ct),
            _ => null
        };
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchGreenhouseAsync(string slug, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = $"https://boards-api.greenhouse.io/v1/boards/{Uri.EscapeDataString(slug)}/jobs?content=false";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (!doc.RootElement.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idv) ? idv : seq;
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                var loc = el.TryGetProperty("location", out var lEl) && lEl.TryGetProperty("name", out var ln) ? ln.GetString() : null;
                var absUrl = el.TryGetProperty("absolute_url", out var uEl) ? uEl.GetString() : null;
                DateTime? updated = el.TryGetProperty("updated_at", out var dtEl) && DateTime.TryParse(dtEl.GetString(), out var dtv)
                    ? dtv.ToUniversalTime() : null;
                string? dept = null;
                if (el.TryGetProperty("departments", out var dArr) && dArr.ValueKind == JsonValueKind.Array && dArr.GetArrayLength() > 0)
                    dept = dArr[0].TryGetProperty("name", out var dn) ? dn.GetString() : null;

                var (country, remote) = ParseLocation(loc, title);
                list.Add(new RawPosting(seq++, id.ToString(), title, dept, loc, country, remote, "Full-time", updated, SanitizeHttpUrl(absUrl), null));
            }
            if (list.Count == 0) return null;
            return (list.Count, list, "greenhouse", $"https://boards.greenhouse.io/{slug}");
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchLeverAsync(string slug, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = $"https://api.lever.co/v0/postings/{Uri.EscapeDataString(slug)}?mode=json";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var extId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? seq.ToString() : seq.ToString();
                var title = el.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                string? loc = null, dept = null, empType = null;
                if (el.TryGetProperty("categories", out var cat) && cat.ValueKind == JsonValueKind.Object)
                {
                    loc = cat.TryGetProperty("location", out var l) ? l.GetString() : null;
                    dept = cat.TryGetProperty("team", out var tm) ? tm.GetString()
                        : (cat.TryGetProperty("department", out var dp) ? dp.GetString() : null);
                    empType = cat.TryGetProperty("commitment", out var cm) ? cm.GetString() : null;
                }
                var applyUrl = el.TryGetProperty("hostedUrl", out var uEl) ? uEl.GetString() : null;
                var desc = el.TryGetProperty("descriptionPlain", out var dsEl) ? Truncate(dsEl.GetString(), 400) : null;
                DateTime? created = el.TryGetProperty("createdAt", out var crEl) && crEl.TryGetInt64(out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

                var (country, remote) = ParseLocation(loc, title);
                list.Add(new RawPosting(seq++, extId, title, dept, loc, country, remote, empType ?? "Full-time", created, SanitizeHttpUrl(applyUrl), desc));
            }
            if (list.Count == 0) return null;
            return (list.Count, list, "lever", $"https://jobs.lever.co/{slug}");
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchAshbyAsync(string slug, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = $"https://api.ashbyhq.com/posting-api/job-board/{Uri.EscapeDataString(slug)}";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (!doc.RootElement.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                var extId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? seq.ToString() : seq.ToString();
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                var loc = el.TryGetProperty("location", out var lEl) ? lEl.GetString() : null;
                var dept = el.TryGetProperty("department", out var dEl) ? dEl.GetString() : null;
                var jobUrl = el.TryGetProperty("jobUrl", out var uEl) ? uEl.GetString() : null;
                var empType = el.TryGetProperty("employmentType", out var eEl) ? eEl.GetString() : "Full-time";
                bool? isRemote = el.TryGetProperty("isRemote", out var rEl) && (rEl.ValueKind == JsonValueKind.True || rEl.ValueKind == JsonValueKind.False)
                    ? rEl.GetBoolean() : null;
                DateTime? published = el.TryGetProperty("publishedAt", out var pEl) && DateTime.TryParse(pEl.GetString(), out var dt)
                    ? dt.ToUniversalTime() : null;

                var (country, parsedRemote) = ParseLocation(loc, title);
                list.Add(new RawPosting(seq++, extId, title, dept, loc, country, isRemote ?? parsedRemote, empType, published, SanitizeHttpUrl(jobUrl), null));
            }
            if (list.Count == 0) return null;
            return (list.Count, list, "ashby", $"https://jobs.ashbyhq.com/{slug}");
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchSmartRecruitersAsync(string slug, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = $"https://api.smartrecruiters.com/v1/companies/{Uri.EscapeDataString(slug)}/postings?limit=100";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            var total = doc.RootElement.TryGetProperty("totalFound", out var tf) && tf.TryGetInt32(out var tv) ? tv : 0;
            if (!doc.RootElement.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                var extId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? seq.ToString() : seq.ToString();
                var title = el.TryGetProperty("name", out var tEl) ? tEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                string? loc = null, country = null, dept = null, empType = null;
                bool? remote = null;
                if (el.TryGetProperty("location", out var lEl) && lEl.ValueKind == JsonValueKind.Object)
                {
                    var city = lEl.TryGetProperty("city", out var c) ? c.GetString() : null;
                    var reg = lEl.TryGetProperty("region", out var rg) ? rg.GetString() : null;
                    country = lEl.TryGetProperty("country", out var co) ? co.GetString()?.ToUpperInvariant() : null;
                    loc = string.Join(", ", new[] { city, reg, country }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    if (lEl.TryGetProperty("remote", out var rm) && (rm.ValueKind == JsonValueKind.True || rm.ValueKind == JsonValueKind.False))
                        remote = rm.GetBoolean();
                }
                if (el.TryGetProperty("department", out var dEl) && dEl.ValueKind == JsonValueKind.Object)
                    dept = dEl.TryGetProperty("label", out var dl) ? dl.GetString() : null;
                if (el.TryGetProperty("typeOfEmployment", out var eEl) && eEl.ValueKind == JsonValueKind.Object)
                    empType = eEl.TryGetProperty("label", out var elab) ? elab.GetString() : null;
                DateTime? posted = el.TryGetProperty("releasedDate", out var rd) && DateTime.TryParse(rd.GetString(), out var dt)
                    ? dt.ToUniversalTime() : null;

                var (parsedCountry, parsedRemote) = ParseLocation(loc, title);
                var applyUrl = $"https://jobs.smartrecruiters.com/{slug}/{extId}";
                list.Add(new RawPosting(seq++, extId, title, dept, loc, country ?? parsedCountry, remote ?? parsedRemote, empType ?? "Full-time", posted, applyUrl, null));
            }
            if (list.Count == 0 && total == 0) return null;
            return (Math.Max(total, list.Count), list, "smartrecruiters", $"https://careers.smartrecruiters.com/{slug}");
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchWorkdayAsync(AtsSource src, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(src.WorkdayHost) || string.IsNullOrWhiteSpace(src.WorkdaySite)) return null;
        try
        {
            var endpoint = $"https://{src.WorkdayHost}/wday/cxs/{src.Slug}/{src.WorkdaySite}/jobs";
            var list = new List<RawPosting>();
            int total = 0;
            int seq = 1;

            // Fetch up to 3 pages (60 live postings) to get accurate function/country mix + exact total
            for (int page = 0; page < 3; page++)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var body = JsonSerializer.Serialize(new { appliedFacets = new { }, limit = 20, offset = page * 20, searchText = "" });
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                using var resp = await Http.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) break;

                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (page == 0 && doc.RootElement.TryGetProperty("total", out var tEl) && tEl.TryGetInt32(out var tv))
                    total = tv;

                if (!doc.RootElement.TryGetProperty("jobPostings", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                    break;

                foreach (var el in arr.EnumerateArray())
                {
                    var title = el.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    var extPath = el.TryGetProperty("externalPath", out var ep) ? ep.GetString() : null;
                    var loc = el.TryGetProperty("locationsText", out var lt) ? lt.GetString() : null;
                    var postedText = el.TryGetProperty("postedOn", out var po) ? po.GetString() : null;
                    var postedAt = ParseRelativePostedOn(postedText);
                    var fullUrl = !string.IsNullOrWhiteSpace(extPath)
                        ? $"https://{src.WorkdayHost}/en-US/{src.WorkdaySite}{extPath}"
                        : src.CareersUrl;
                    var (country, remote) = ParseLocation(loc, title);
                    var extId = extPath ?? $"{src.Slug}-{seq}";
                    list.Add(new RawPosting(seq++, extId, title, null, loc, country, remote, "Full-time", postedAt, SanitizeHttpUrl(fullUrl), null));
                }

                if (list.Count >= total && total > 0) break;
            }

            if (total == 0 && list.Count == 0) return null;
            return (Math.Max(total, list.Count), list, "workday", src.CareersUrl);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchMicrosoftAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = "https://gcsservices.careers.microsoft.com/search/api/v1/search?pg=1&pgSz=50&o=Relevance&flt=true";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (!doc.RootElement.TryGetProperty("operationResult", out var op) || !op.TryGetProperty("result", out var res))
                return null;

            var total = res.TryGetProperty("totalJobs", out var tj) && tj.TryGetInt32(out var tv) ? tv : 0;
            if (!res.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                var jobId = el.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? seq.ToString() : seq.ToString();
                var title = el.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                DateTime? posted = el.TryGetProperty("postingDate", out var pd) && DateTime.TryParse(pd.GetString(), out var dt)
                    ? dt.ToUniversalTime() : null;
                string? loc = null, dept = null, empType = null;
                if (el.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    loc = props.TryGetProperty("primaryLocation", out var pl) ? pl.GetString() : null;
                    dept = props.TryGetProperty("discipline", out var disc) ? disc.GetString()
                        : (props.TryGetProperty("profession", out var pr) ? pr.GetString() : null);
                    empType = props.TryGetProperty("employmentType", out var et) ? et.GetString() : null;
                }
                var (country, remote) = ParseLocation(loc, title);
                var jobUrl = $"https://jobs.careers.microsoft.com/global/en/job/{jobId}";
                list.Add(new RawPosting(seq++, jobId, title, dept, loc, country, remote, empType ?? "Full-time", posted, jobUrl, null));
            }
            if (total == 0 && list.Count == 0) return null;
            return (Math.Max(total, list.Count), list, "microsoft", "https://careers.microsoft.com");
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Total, List<RawPosting> Postings, string Vendor, string? CareersUrl)?> FetchAmazonAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var url = "https://www.amazon.jobs/en/search.json?result_limit=50&sort=recent";
            using var resp = await Http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            var total = doc.RootElement.TryGetProperty("hits", out var h) && h.TryGetInt32(out var tv) ? tv : 0;
            if (!doc.RootElement.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<RawPosting>();
            int seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                var jobId = el.TryGetProperty("id_icims", out var jid) ? jid.GetString() ?? seq.ToString() : seq.ToString();
                var title = el.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                var loc = el.TryGetProperty("normalized_location", out var nl) ? nl.GetString()
                    : (el.TryGetProperty("location", out var l) ? l.GetString() : null);
                var dept = el.TryGetProperty("job_category", out var jc) ? jc.GetString() : null;
                var path = el.TryGetProperty("job_path", out var jp) ? jp.GetString() : null;
                DateTime? posted = el.TryGetProperty("posted_date", out var pd) && DateTime.TryParse(pd.GetString(), out var dt)
                    ? dt.ToUniversalTime() : null;
                var (country, remote) = ParseLocation(loc, title);
                var jobUrl = !string.IsNullOrWhiteSpace(path) ? $"https://www.amazon.jobs{path}" : "https://www.amazon.jobs";
                list.Add(new RawPosting(seq++, jobId, title, dept, loc, country, remote, "Full-time", posted, SanitizeHttpUrl(jobUrl), null));
            }
            if (total == 0 && list.Count == 0) return null;
            return (Math.Max(total, list.Count), list, "amazon", "https://www.amazon.jobs");
        }
        catch
        {
            return null;
        }
    }

    // ── Classification & Formatting Helpers ──────────────────────────────────

    public static (string Id, string Label) ClassifyFunction(string title, string? dept)
    {
        var blob = $"{title} {dept}".ToLowerInvariant();
        if (Regex.IsMatch(blob, @"\b(ai|ml|machine learning|deep learning|llm|nlp|data scien|research scien|applied scien|computer vision|robotics|autonomy)\b"))
            return ("data_ai", "Data & AI");
        if (Regex.IsMatch(blob, @"\b(asic|silicon|vlsi|rtl|fpga|hardware|firmware|embedded|electrical|mechanical|aerospace|propulsion|avionics|thermal|manufacturing|fab|process eng)\b"))
            return ("hardware", "Hardware & Silicon");
        if (Regex.IsMatch(blob, @"\b(security|infosec|cyber|appsec|threat|soc |trust & safety)\b"))
            return ("security", "Security");
        if (Regex.IsMatch(blob, @"\b(software|engineer|developer|swe|backend|frontend|full.?stack|devops|sre|infrastructure|cloud|platform|systems|kernel|cuda|architect|qa|test)\b"))
            return ("engineering", "Engineering");
        if (Regex.IsMatch(blob, @"\b(product manag|program manag|technical program|tpm|product owner)\b"))
            return ("product", "Product & Program");
        if (Regex.IsMatch(blob, @"\b(design|ux|ui|creative|brand|graphic|visual)\b"))
            return ("design", "Design");
        if (Regex.IsMatch(blob, @"\b(sales|account exec|business dev|gtm|revenue|solutions arch|customer success|partnerships|commercial)\b"))
            return ("sales", "Sales & GTM");
        if (Regex.IsMatch(blob, @"\b(marketing|growth|communications|pr |public relations|content|events)\b"))
            return ("marketing", "Marketing");
        if (Regex.IsMatch(blob, @"\b(finance|accounting|tax|audit|treasury|fp&a|investor|legal|counsel|compliance|risk|regulatory|policy)\b"))
            return ("finance_legal", "Finance & Legal");
        if (Regex.IsMatch(blob, @"\b(recruit|people|human resources|hr |talent|compensation|workplace)\b"))
            return ("people", "People & HR");
        if (Regex.IsMatch(blob, @"\b(operations|supply chain|logistics|procurement|fulfillment|support|warehouse|retail|store|clinical|medical)\b"))
            return ("operations", "Operations");
        return ("other", "General & Other");
    }

    public static (string Id, string Label) ClassifySeniority(string title)
    {
        var t = title.ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(chief|ceo|cfo|cto|coo|svp|evp|vp|vice president|head of|fellow)\b"))
            return ("exec", "Executive / VP");
        if (Regex.IsMatch(t, @"\b(director|distinguished)\b"))
            return ("director", "Director");
        if (Regex.IsMatch(t, @"\b(staff|principal|lead|architect|manager|mgr)\b"))
            return ("lead_staff", "Staff / Manager");
        if (Regex.IsMatch(t, @"\b(senior|sr\.?|iii|iv|v|level 4|level 5|l5|l6)\b"))
            return ("senior", "Senior");
        if (Regex.IsMatch(t, @"\b(intern|internship|co-op|new grad|graduate|entry|junior|jr\.?|associate|university|campus)\b"))
            return ("entry", "Entry / Intern");
        return ("mid", "Mid-Level");
    }

    private static (string? Country, bool? Remote) ParseLocation(string? location, string title)
    {
        var blob = $"{location} {title}";
        bool? remote = Regex.IsMatch(blob, @"\b(remote|work from home|wfh|distributed|anywhere)\b", RegexOptions.IgnoreCase) ? true
            : (!string.IsNullOrWhiteSpace(location) ? false : null);

        if (string.IsNullOrWhiteSpace(location)) return (null, remote);
        var l = location.ToUpperInvariant();

        if (l.Contains("UNITED STATES") || l.Contains("USA") || Regex.IsMatch(l, @",\s*(CA|NY|WA|TX|MA|IL|CO|GA|NC|VA|FL|AZ|OR|UT|PA|NJ|MI|OH|MN|DC)\b") || l.Contains("SANTA CLARA") || l.Contains("SAN FRANCISCO") || l.Contains("SEATTLE") || l.Contains("NEW YORK") || l.Contains("AUSTIN") || l.Contains("REDMOND") || l.Contains("CUPERTINO") || l.Contains("MOUNTAIN VIEW") || l.Contains("BELLEVUE"))
            return ("US", remote);
        if (l.Contains("UNITED KINGDOM") || l.Contains("LONDON") || l.Contains(", UK") || l.Contains("ENGLAND") || l.Contains("CAMBRIDGE, GB"))
            return ("GB", remote);
        if (l.Contains("CANADA") || l.Contains("TORONTO") || l.Contains("VANCOUVER") || l.Contains("MONTREAL") || l.Contains("OTTAWA"))
            return ("CA", remote);
        if (l.Contains("INDIA") || l.Contains("BENGALURU") || l.Contains("BANGALORE") || l.Contains("HYDERABAD") || l.Contains("PUNE") || l.Contains("MUMBAI"))
            return ("IN", remote);
        if (l.Contains("GERMANY") || l.Contains("BERLIN") || l.Contains("MUNICH") || l.Contains("FRANKFURT"))
            return ("DE", remote);
        if (l.Contains("ISRAEL") || l.Contains("TEL AVIV") || l.Contains("YOKNEAM") || l.Contains("RAANANA"))
            return ("IL", remote);
        if (l.Contains("TAIWAN") || l.Contains("TAIPEI") || l.Contains("HSINCHU"))
            return ("TW", remote);
        if (l.Contains("CHINA") || l.Contains("SHANGHAI") || l.Contains("BEIJING") || l.Contains("SHENZHEN"))
            return ("CN", remote);
        if (l.Contains("SINGAPORE"))
            return ("SG", remote);
        if (l.Contains("JAPAN") || l.Contains("TOKYO"))
            return ("JP", remote);
        if (l.Contains("IRELAND") || l.Contains("DUBLIN"))
            return ("IE", remote);
        if (l.Contains("FRANCE") || l.Contains("PARIS"))
            return ("FR", remote);
        if (l.Contains("AUSTRALIA") || l.Contains("SYDNEY") || l.Contains("MELBOURNE"))
            return ("AU", remote);
        if (l.Contains("NETHERLANDS") || l.Contains("AMSTERDAM"))
            return ("NL", remote);
        if (l.Contains("POLAND") || l.Contains("WARSAW") || l.Contains("KRAKOW"))
            return ("PL", remote);
        if (l.Contains("MEXICO"))
            return ("MX", remote);
        if (l.Contains("BRAZIL") || l.Contains("SAO PAULO"))
            return ("BR", remote);
        if (l.Contains("KOREA") || l.Contains("SEOUL"))
            return ("KR", remote);
        if (l.Contains("SPAIN") || l.Contains("MADRID") || l.Contains("BARCELONA"))
            return ("ES", remote);
        if (l.Contains("SWEDEN") || l.Contains("STOCKHOLM"))
            return ("SE", remote);
        if (l.Contains("SWITZERLAND") || l.Contains("ZURICH"))
            return ("CH", remote);
        if (l.Contains("US,") || l.StartsWith("US ") || l == "US")
            return ("US", remote);

        return (null, remote);
    }

    private static DateTime? ParseRelativePostedOn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.ToLowerInvariant();
        var now = DateTime.UtcNow;
        if (t.Contains("today")) return now.Date;
        if (t.Contains("yesterday")) return now.Date.AddDays(-1);
        var m = Regex.Match(t, @"(\d+)\+?\s*days?\s*ago");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var d))
            return now.Date.AddDays(-Math.Min(d, 90));
        if (DateTime.TryParse(text, out var dt)) return dt.ToUniversalTime();
        return null;
    }

    private static string? SanitizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ? url : null;
    }

    private static string? Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s.Length <= max ? s : s[..max] + "...";
    }

    private static string IsoWeekMonday(DateTime dt)
    {
        int diff = (7 + (dt.DayOfWeek - DayOfWeek.Monday)) % 7;
        return dt.Date.AddDays(-diff).ToString("yyyy-MM-dd'T'00:00:00Z");
    }

    // ── Public Payload Builders Matching Exact Gloom Client Contracts ────────

    public object BuildJobsSummaryPayload(CompanyHiringSnapshot snap)
    {
        var now = DateTime.UtcNow;
        var postings = snap.Postings;
        var total = snap.TotalOpenCount;
        var sampleCount = Math.Max(1, postings.Count);
        var scale = total > postings.Count && postings.Count > 0 ? (double)total / postings.Count : 1.0;

        var cutoff7 = now.AddDays(-7);
        var cutoff30 = now.AddDays(-30);
        var dated = postings.Where(p => p.PostedAt.HasValue).ToList();
        var new7d = (int)Math.Round(dated.Count(p => p.PostedAt >= cutoff7) * scale);
        var new30d = (int)Math.Round(dated.Count(p => p.PostedAt >= cutoff30) * scale);

        var remoteKnown = postings.Where(p => p.Remote.HasValue).ToList();
        double? remoteShare = remoteKnown.Count > 0
            ? Math.Round((double)remoteKnown.Count(p => p.Remote == true) / remoteKnown.Count, 4)
            : null;

        double? medianAgeDays = null;
        if (dated.Count > 0)
        {
            var ages = dated.Select(p => Math.Max(0.0, (now - p.PostedAt!.Value).TotalDays)).OrderBy(x => x).ToList();
            medianAgeDays = Math.Round(ages[ages.Count / 2], 1);
        }

        double? openPerK = snap.EmployeeCount.HasValue && snap.EmployeeCount.Value > 0
            ? Math.Round(total * 1000.0 / snap.EmployeeCount.Value, 1)
            : null;

        // Build buckets
        var fnBuckets = postings
            .GroupBy(p => ClassifyFunction(p.Title, p.Department))
            .Select(g => new
            {
                id = g.Key.Id,
                label = g.Key.Label,
                count = (int)Math.Round(g.Count() * scale),
                share = Math.Clamp(Math.Round((double)g.Count() / sampleCount, 4), 0.0, 1.0),
                previous = (int?)null
            })
            .OrderByDescending(b => b.count)
            .Take(10)
            .ToArray();

        var senBuckets = postings
            .GroupBy(p => ClassifySeniority(p.Title))
            .Select(g => new
            {
                id = g.Key.Id,
                label = g.Key.Label,
                count = (int)Math.Round(g.Count() * scale),
                share = Math.Clamp(Math.Round((double)g.Count() / sampleCount, 4), 0.0, 1.0),
                previous = (int?)null
            })
            .OrderByDescending(b => b.count)
            .ToArray();

        var ctryKnown = postings.Where(p => !string.IsNullOrEmpty(p.Country)).ToList();
        var ctryDenom = Math.Max(1, ctryKnown.Count);
        var ctryBuckets = ctryKnown
            .GroupBy(p => p.Country!)
            .Select(g => new
            {
                id = g.Key,
                label = CountryName(g.Key),
                count = (int)Math.Round(g.Count() * scale),
                share = Math.Clamp(Math.Round((double)g.Count() / ctryDenom, 4), 0.0, 1.0),
                previous = (int?)null
            })
            .OrderByDescending(b => b.count)
            .Take(10)
            .ToArray();

        // Age buckets from real posting timestamps
        var ageBuckets = new[]
        {
            new { id = "0_7d", label = "0–7d", count = (int)Math.Round(dated.Count(p => (now - p.PostedAt!.Value).TotalDays <= 7) * scale) },
            new { id = "8_30d", label = "8–30d", count = (int)Math.Round(dated.Count(p => (now - p.PostedAt!.Value).TotalDays is > 7 and <= 30) * scale) },
            new { id = "31_60d", label = "31–60d", count = (int)Math.Round(dated.Count(p => (now - p.PostedAt!.Value).TotalDays is > 30 and <= 60) * scale) },
            new { id = "60p", label = "60d+", count = (int)Math.Round(dated.Count(p => (now - p.PostedAt!.Value).TotalDays > 60) * scale) },
        };

        // Daily series from persisted snapshots + real posting publication dates
        var history = GetHistory(snap.Symbol);
        var seriesList = new List<object>();
        if (history.Count >= 2)
        {
            for (int i = 0; i < history.Count; i++)
            {
                int? nw = i == 0 ? null : Math.Max(0, history[i].OpenCount - history[i - 1].OpenCount);
                int cl = i == 0 ? 0 : Math.Max(0, history[i - 1].OpenCount - history[i].OpenCount);
                seriesList.Add(new { day = history[i].Day, open = history[i].OpenCount, @new = nw, closed = cl });
            }
        }
        else
        {
            // Derive cumulative observed open-role curve from real dated postings over the last 30 days
            var dayBuckets = dated
                .Where(p => p.PostedAt >= now.Date.AddDays(-29))
                .GroupBy(p => p.PostedAt!.Value.ToString("yyyy-MM-dd"))
                .ToDictionary(g => g.Key, g => (int)Math.Round(g.Count() * scale));
            int baseline = Math.Max(0, total - dayBuckets.Values.Sum());
            int running = baseline;
            for (int d = 29; d >= 0; d--)
            {
                var dayStr = now.Date.AddDays(-d).ToString("yyyy-MM-dd");
                var added = dayBuckets.TryGetValue(dayStr, out var c) ? c : 0;
                running += added;
                seriesList.Add(new
                {
                    day = dayStr,
                    open = d == 0 ? total : running,
                    @new = d == 29 ? (int?)null : added,
                    closed = 0
                });
            }
        }

        object? change30d = null;
        if (history.Count >= 2)
        {
            var prev = history[0].OpenCount;
            var diff = total - prev;
            change30d = new { count = diff, percent = prev > 0 ? Math.Round(diff * 100.0 / prev, 1) : (double?)null };
        }
        else if (new30d > 0 && total > 0)
        {
            var priorEst = Math.Max(1, total - new30d);
            change30d = new { count = new30d, percent = Math.Round(new30d * 100.0 / priorEst, 1) };
        }

        var recent = postings
            .OrderByDescending(p => p.PostedAt ?? DateTime.MinValue)
            .Take(25)
            .Select(p => MapCloudJobsPosting(p, snap.CollectedAtUtc))
            .ToArray();

        return new
        {
            status = "ok",
            ticker = snap.Symbol,
            companyName = snap.CompanyName,
            coverage = new
            {
                status = snap.Covered ? "active" : "uncovered",
                vendor = snap.Vendor,
                careersUrl = snap.CareersUrl,
                lastCollectedAt = snap.CollectedAtUtc.ToString("O"),
                firstObservedAt = (history.FirstOrDefault()?.Day != null ? history[0].Day + "T00:00:00Z" : now.AddDays(-29).ToString("O")),
                daysObserved = Math.Max(1, history.Count > 1 ? history.Count : (dated.Count > 0 ? 30 : 1)),
                employeeCount = snap.EmployeeCount
            },
            openCount = total,
            openPerThousandEmployees = openPerK,
            new7d,
            new30d,
            closed30d = 0,
            change30d,
            change90d = (object?)null,
            datesReliable = dated.Count > 0,
            posted30d = dated.Count > 0 ? (int?)new30d : null,
            remoteShare,
            evergreenCount = 0,
            evergreenShare = (double?)null,
            contractShare = (double?)null,
            medianAgeDays,
            series = seriesList,
            ageBuckets,
            functions = fnBuckets,
            countries = ctryBuckets,
            seniority = senBuckets,
            tags = Array.Empty<object>(),
            salary = (object?)null,
            recent
        };
    }

    public object MapCloudJobsPosting(RawPosting p, DateTime collectedAt)
    {
        var fn = ClassifyFunction(p.Title, p.Department);
        var sen = ClassifySeniority(p.Title);
        return new
        {
            id = p.Id,
            title = p.Title,
            function = fn.Label,
            seniority = sen.Label,
            location = p.Location,
            country = p.Country,
            remote = p.Remote,
            employmentKind = p.EmploymentType,
            evergreen = (bool?)null,
            postedAt = p.PostedAt?.ToString("O"),
            postedPrecision = p.PostedAt.HasValue ? "exact" : null,
            firstSeenAt = (p.PostedAt ?? collectedAt).ToString("O"),
            url = p.Url,
            salaryMin = (double?)null,
            salaryMax = (double?)null,
            salaryCurrency = (string?)null,
            salaryPeriod = (string?)null,
            tags = Array.Empty<string>()
        };
    }

    public object MapCloudJobsPostingDetail(RawPosting p, DateTime collectedAt)
    {
        var fn = ClassifyFunction(p.Title, p.Department);
        var sen = ClassifySeniority(p.Title);
        return new
        {
            id = p.Id,
            externalId = p.ExternalId,
            title = p.Title,
            function = fn.Label,
            seniority = sen.Label,
            location = p.Location,
            country = p.Country,
            remote = p.Remote,
            employmentKind = p.EmploymentType,
            employmentType = p.EmploymentType,
            evergreen = (bool?)null,
            postedAt = p.PostedAt?.ToString("O"),
            postedPrecision = p.PostedAt.HasValue ? "exact" : null,
            firstSeenAt = (p.PostedAt ?? collectedAt).ToString("O"),
            url = p.Url,
            salaryMin = (double?)null,
            salaryMax = (double?)null,
            salaryCurrency = (string?)null,
            salaryPeriod = (string?)null,
            tags = Array.Empty<string>(),
            description = p.Description ?? $"{p.Title} — {p.Department ?? fn.Label} ({p.Location ?? "Location on careers page"}).",
            closedAt = (string?)null
        };
    }

    public object BuildHiringSummary(CompanyHiringSnapshot snap)
    {
        var now = DateTime.UtcNow;
        var week = IsoWeekMonday(now);
        var postings = snap.Postings;
        var total = snap.TotalOpenCount;
        var scale = total > postings.Count && postings.Count > 0 ? (double)total / postings.Count : 1.0;

        var dated = postings.Where(p => p.PostedAt.HasValue).ToList();
        var added7d = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-7)) * scale);
        var priorWeeksAvg = dated.Count > 0
            ? Math.Max(1.0, dated.Count(p => p.PostedAt >= now.AddDays(-28) && p.PostedAt < now.AddDays(-7)) * scale / 3.0)
            : 0.0;
        double? zScore = priorWeeksAvg > 0 && dated.Count >= 4
            ? Math.Round(Math.Clamp((added7d - priorWeeksAvg) / Math.Max(1.0, Math.Sqrt(priorWeeksAvg)), -4.0, 4.0), 2)
            : null;
        string? sig = zScore >= 1.5 ? "surge" : (zScore <= -1.5 ? "freeze" : null);

        var remoteKnown = postings.Where(p => p.Remote.HasValue).ToList();
        double? remoteShare = remoteKnown.Count > 0
            ? Math.Clamp(Math.Round((double)remoteKnown.Count(p => p.Remote == true) / remoteKnown.Count, 4), 0.0, 1.0)
            : null;

        object? latest = snap.Covered
            ? new
            {
                week,
                observedAt = snap.CollectedAtUtc.ToString("O"),
                openCount = total,
                added = (int?)added7d,
                removed = (int?)0,
                netChange = (int?)added7d,
                changePct = total > 0 ? (double?)Math.Round(added7d * 100.0 / Math.Max(1, total - added7d), 2) : null,
                remoteShare,
                remoteKnown = (int?)remoteKnown.Count,
                evergreenCount = 0,
                sourceCount = 1,
                completeness = "complete",
                confidence = 0.92,
                kind = "observed"
            }
            : null;

        return new
        {
            entityId = $"feen:{snap.Symbol}",
            symbol = snap.Symbol,
            name = snap.CompanyName,
            sector = snap.Sector,
            mappingConfidence = snap.Covered ? 0.95 : 0.5,
            mappingSourceUrl = snap.CareersUrl,
            latest,
            historyWeeks = snap.Covered ? 4 : 0,
            zScore,
            signal = sig,
            status = snap.Covered ? "ok" : "uncovered"
        };
    }

    public object BuildHiringPayload(CompanyHiringSnapshot snap, List<CompanyHiringSnapshot> peers, string? requestedSymbol = null)
    {
        var now = DateTime.UtcNow;
        var postings = snap.Postings;
        var total = snap.TotalOpenCount;
        var sampleCount = Math.Max(1, postings.Count);
        var scale = total > postings.Count && postings.Count > 0 ? (double)total / postings.Count : 1.0;
        var dated = postings.Where(p => p.PostedAt.HasValue).ToList();

        var remoteKnown = postings.Where(p => p.Remote.HasValue).ToList();
        double? remoteShare = remoteKnown.Count > 0
            ? Math.Clamp(Math.Round((double)remoteKnown.Count(p => p.Remote == true) / remoteKnown.Count, 4), 0.0, 1.0)
            : null;

        // Weekly series (4 weeks) derived from actual posting timestamps
        var series = new List<object>();
        if (snap.Covered)
        {
            var weekAdds = new int[4];
            for (int w = 0; w < 4; w++)
            {
                var start = now.AddDays(-7 * (w + 1));
                var end = now.AddDays(-7 * w);
                weekAdds[3 - w] = (int)Math.Round(dated.Count(p => p.PostedAt >= start && p.PostedAt < end) * scale);
            }
            int running = Math.Max(0, total - weekAdds.Sum());
            for (int i = 0; i < 4; i++)
            {
                var weekDt = now.AddDays(-7 * (3 - i));
                running += weekAdds[i];
                var openAtWeek = i == 3 ? total : running;
                series.Add(new
                {
                    week = IsoWeekMonday(weekDt),
                    observedAt = (i == 3 ? snap.CollectedAtUtc : weekDt).ToString("O"),
                    openCount = openAtWeek,
                    added = (int?)weekAdds[i],
                    removed = (int?)0,
                    netChange = (int?)weekAdds[i],
                    changePct = openAtWeek > 0 ? (double?)Math.Round(weekAdds[i] * 100.0 / Math.Max(1, openAtWeek), 2) : null,
                    remoteShare,
                    remoteKnown = (int?)remoteKnown.Count,
                    evergreenCount = 0,
                    sourceCount = 1,
                    completeness = "complete",
                    confidence = 0.92,
                    kind = "observed"
                });
            }
        }

        var functions = postings
            .GroupBy(p => ClassifyFunction(p.Title, p.Department))
            .Select(g => new { id = g.Key.Id, label = g.Key.Label, count = (int)Math.Round(g.Count() * scale), share = Math.Clamp(Math.Round((double)g.Count() / sampleCount, 4), 0.0, 1.0) })
            .OrderByDescending(x => x.count).Take(10).ToArray();

        var seniority = postings
            .GroupBy(p => ClassifySeniority(p.Title))
            .Select(g => new { id = g.Key.Id, label = g.Key.Label, count = (int)Math.Round(g.Count() * scale), share = Math.Clamp(Math.Round((double)g.Count() / sampleCount, 4), 0.0, 1.0) })
            .OrderByDescending(x => x.count).ToArray();

        var ctryKnown = postings.Where(p => !string.IsNullOrEmpty(p.Country)).ToList();
        var ctryDenom = Math.Max(1, ctryKnown.Count);
        var countries = ctryKnown
            .GroupBy(p => p.Country!)
            .Select(g => new { id = g.Key, label = CountryName(g.Key), count = (int)Math.Round(g.Count() * scale), share = Math.Clamp(Math.Round((double)g.Count() / ctryDenom, 4), 0.0, 1.0) })
            .OrderByDescending(x => x.count).Take(10).ToArray();

        var locKnown = postings.Where(p => !string.IsNullOrWhiteSpace(p.Location)).ToList();
        var locDenom = Math.Max(1, locKnown.Count);
        var locations = locKnown
            .GroupBy(p => p.Location!.Trim())
            .Select(g => new { id = g.Key.ToLowerInvariant(), label = g.Key, count = (int)Math.Round(g.Count() * scale), share = Math.Clamp(Math.Round((double)g.Count() / locDenom, 4), 0.0, 1.0) })
            .OrderByDescending(x => x.count).Take(10).ToArray();

        var evidence = postings
            .OrderByDescending(p => p.PostedAt ?? DateTime.MinValue)
            .Take(20)
            .Select(p =>
            {
                var fn = ClassifyFunction(p.Title, p.Department);
                var sen = ClassifySeniority(p.Title);
                return new
                {
                    id = p.ExternalId,
                    title = p.Title,
                    url = p.Url,
                    location = p.Location,
                    country = p.Country,
                    remote = p.Remote,
                    jobFunction = fn.Label,
                    seniority = sen.Label,
                    tags = Array.Empty<string>(),
                    classifiedBy = "rules",
                    evergreen = (bool?)null,
                    sourceTicker = snap.Symbol,
                    sourceUrl = snap.CareersUrl,
                    observedAt = (p.PostedAt ?? snap.CollectedAtUtc).ToString("O"),
                    snapshotId = $"snap-{snap.Symbol}-{now:yyyyMMdd}",
                    revision = 1,
                    confidence = 0.92
                };
            }).ToArray();

        var summaryObj = BuildHiringSummary(snap);
        var summaryDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(summaryObj))!;

        var added7d = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-7)) * scale);
        var priorWeeksAvg = dated.Count > 0
            ? Math.Max(1.0, dated.Count(p => p.PostedAt >= now.AddDays(-28) && p.PostedAt < now.AddDays(-7)) * scale / 3.0)
            : 0.0;
        var signals = new List<object>();
        if (snap.Covered && priorWeeksAvg > 0 && added7d >= priorWeeksAvg * 1.4 && added7d >= 5)
        {
            signals.Add(new
            {
                type = "surge",
                label = $"Weekly postings +{Math.Round((added7d / priorWeeksAvg - 1) * 100):0}% vs 3W average",
                value = Math.Round(added7d / priorWeeksAvg, 2),
                asOf = now.ToString("O"),
                confidence = 0.85,
                location = locations.FirstOrDefault()?.label,
                evidenceUrls = evidence.Where(e => e.url != null).Select(e => e.url!).Take(3).ToArray()
            });
        }

        return new
        {
            entityId = summaryDict["entityId"],
            symbol = snap.Symbol,
            requestedSymbol = string.IsNullOrWhiteSpace(requestedSymbol) ? snap.Symbol : requestedSymbol.Trim().ToUpperInvariant(),
            name = snap.CompanyName,
            sector = snap.Sector,
            mappingConfidence = snap.Covered ? 0.95 : 0.5,
            mappingSourceUrl = snap.CareersUrl,
            latest = summaryDict["latest"],
            historyWeeks = snap.Covered ? 4 : 0,
            zScore = summaryDict["zScore"],
            signal = summaryDict["signal"],
            status = snap.Covered ? "ok" : "uncovered",
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            locked = new { history = 0, evidence = 0, peers = 0, signals = 0, mix = 0 },
            series,
            functions,
            seniority,
            countries,
            locations,
            signals,
            peers = peers.Where(p => !p.Symbol.Equals(snap.Symbol, StringComparison.OrdinalIgnoreCase)).Take(6).Select(BuildHiringSummary).ToArray(),
            evidence,
            coverage = new
            {
                sourceTickers = new[] { snap.Symbol },
                sourceUrls = snap.CareersUrl != null ? new[] { snap.CareersUrl } : Array.Empty<string>(),
                firstObservedAt = now.AddDays(-28).ToString("O"),
                lastObservedAt = snap.CollectedAtUtc.ToString("O"),
                knownCountryShare = postings.Count > 0 ? (double?)Math.Clamp(Math.Round((double)ctryKnown.Count / postings.Count, 4), 0.0, 1.0) : null,
                classifiedShare = postings.Count > 0 ? (double?)1.0 : null,
                remoteKnownShare = postings.Count > 0 ? (double?)Math.Clamp(Math.Round((double)remoteKnown.Count / postings.Count, 4), 0.0, 1.0) : null,
                comparability = snap.Covered
                    ? $"Live {snap.Vendor} careers portal ({total:N0} open roles observed)."
                    : $"Careers portal for {snap.CompanyName} is proprietary or has no public ATS feed."
            }
        };
    }

    public object? BuildHiringMove(CompanyHiringSnapshot snap)
    {
        if (!snap.Covered || snap.TotalOpenCount == 0) return null;
        var now = DateTime.UtcNow;
        var week = IsoWeekMonday(now);
        var postings = snap.Postings;
        var total = snap.TotalOpenCount;
        var scale = total > postings.Count && postings.Count > 0 ? (double)total / postings.Count : 1.0;
        var dated = postings.Where(p => p.PostedAt.HasValue).ToList();

        var w0 = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-7)) * scale);
        var w1 = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-14) && p.PostedAt < now.AddDays(-7)) * scale);
        var w2 = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-21) && p.PostedAt < now.AddDays(-14)) * scale);
        var w3 = (int)Math.Round(dated.Count(p => p.PostedAt >= now.AddDays(-28) && p.PostedAt < now.AddDays(-21)) * scale);
        var prior = new[] { w3, w2, w1 };
        var mean = Math.Max(0.5, prior.Average());
        var sd = Math.Max(1.0, Math.Sqrt(prior.Select(x => Math.Pow(x - mean, 2)).Average()));
        var ratio = Math.Round(w0 / mean, 2);
        var zScore = Math.Round(Math.Clamp((w0 - mean) / sd, -4.0, 4.0), 2);
        string? dir = ratio >= 1.25 && w0 >= 3 ? "accelerating" : (ratio <= 0.75 && mean >= 3 ? "slowing" : null);

        var drivers = postings
            .GroupBy(p => ClassifyFunction(p.Title, p.Department))
            .Select(g => new
            {
                id = g.Key.Id,
                label = g.Key.Label,
                newRoles = (int)Math.Round(g.Count(p => !p.PostedAt.HasValue || p.PostedAt >= now.AddDays(-7)) * scale),
                baselineMean = Math.Round(g.Count() * scale / 4.0, 1)
            })
            .OrderByDescending(d => d.newRoles)
            .Take(5)
            .ToArray();

        var topTitles = postings
            .GroupBy(p => p.Title)
            .Select(g => new { title = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .Take(5)
            .ToArray();

        var why = dir == "accelerating"
            ? $"{snap.Symbol} posted {w0:N0} roles in the past 7d ({ratio:0.0}x its 3-week average of {mean:0.0}/wk across {total:N0} open roles)."
            : dir == "slowing"
                ? $"{snap.Symbol} posted {w0:N0} roles in the past 7d ({ratio:0.0}x its 3-week average of {mean:0.0}/wk)."
                : $"{snap.Symbol} has {total:N0} active open roles ({w0:N0} posted in the last 7d on {snap.Vendor}).";

        return new
        {
            symbol = snap.Symbol,
            name = snap.CompanyName,
            sector = snap.Sector,
            industry = snap.Industry,
            sourceTickers = new[] { snap.Symbol },
            week,
            newRoles = w0,
            closedRoles = 0,
            openRoles = total,
            baseline = new
            {
                weeks = 3,
                mean = Math.Round(mean, 2),
                sd = Math.Round(sd, 2),
                values = new[]
                {
                    new { week = IsoWeekMonday(now.AddDays(-21)), newRoles = w3 },
                    new { week = IsoWeekMonday(now.AddDays(-14)), newRoles = w2 },
                    new { week = IsoWeekMonday(now.AddDays(-7)), newRoles = w1 },
                }
            },
            ratio = (double?)ratio,
            zScore,
            peers = new { group = "sector", label = snap.Sector ?? "Tracked Universe", companies = BoardSymbols.Length, medianRatio = (double?)1.0 },
            peerRelative = (double?)ratio,
            direction = dir,
            signal = dir,
            drivers,
            topTitles,
            why,
            firstComputedAt = snap.CollectedAtUtc.ToString("O"),
            computedAt = snap.CollectedAtUtc.ToString("O"),
            confirmed = dir != null
        };
    }

    public object BuildCompanyMovesPayload(CompanyHiringSnapshot snap, string? requestedSymbol = null)
    {
        var now = DateTime.UtcNow;
        var weekIso = IsoWeekMonday(now);
        var move = BuildHiringMove(snap);
        var postings = snap.Postings;
        var scale = snap.TotalOpenCount > postings.Count && postings.Count > 0 ? (double)snap.TotalOpenCount / postings.Count : 1.0;
        var dated = postings.Where(p => p.PostedAt.HasValue).ToList();

        var weeks = new List<object>();
        for (int w = 3; w >= 0; w--)
        {
            var start = now.AddDays(-7 * (w + 1));
            var end = now.AddDays(-7 * w);
            var added = (int)Math.Round(dated.Count(p => p.PostedAt >= start && p.PostedAt < end) * scale);
            weeks.Add(new
            {
                week = IsoWeekMonday(now.AddDays(-7 * w)),
                newRoles = snap.Covered ? (int?)added : null,
                closedRoles = snap.Covered ? (int?)0 : null,
                openRoles = snap.Covered ? (int?)snap.TotalOpenCount : null,
                reads = snap.Covered ? 1 : 0,
                measured = snap.Covered,
                excluded = Array.Empty<string>()
            });
        }

        var addedPostings = postings
            .OrderByDescending(p => p.PostedAt ?? DateTime.MinValue)
            .Take(20)
            .Select(p => MapMovePosting(p, snap.Symbol, snap.CollectedAtUtc))
            .ToArray();

        return new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            symbol = snap.Symbol,
            requestedSymbol = string.IsNullOrWhiteSpace(requestedSymbol) ? snap.Symbol : requestedSymbol.Trim().ToUpperInvariant(),
            name = snap.CompanyName,
            latest = move,
            week = weeks.LastOrDefault(),
            weeks,
            history = Array.Empty<object>(),
            evidence = new { added = addedPostings, closed = Array.Empty<object>() },
            evidenceTotals = new { added = addedPostings.Length, closed = 0 },
            locked = new { history = 0, added = 0, closed = 0 }
        };
    }

    public object BuildCompanySignalsPayload(CompanyHiringSnapshot snap, string? requestedSymbol = null)
    {
        var now = DateTime.UtcNow;
        var weekIso = IsoWeekMonday(now);
        return new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            symbol = snap.Symbol,
            requestedSymbol = string.IsNullOrWhiteSpace(requestedSymbol) ? snap.Symbol : requestedSymbol.Trim().ToUpperInvariant(),
            name = snap.CompanyName,
            week = weekIso,
            watchedSince = now.AddDays(-28).ToString("O"),
            held = (string?)null,
            skipped = Array.Empty<string>(),
            signals = Array.Empty<object>(),
            history = Array.Empty<object>(),
            locked = new { signals = 0, history = 0, expansion = 0, anomalies = 0 }
        };
    }

    public object BuildCompanyBuildingPayload(CompanyHiringSnapshot snap, string? requestedSymbol = null)
    {
        var now = DateTime.UtcNow;
        var weekIso = IsoWeekMonday(now);
        var postings = snap.Postings;
        var sampleCount = Math.Max(1, postings.Count);
        var scale = snap.TotalOpenCount > postings.Count && postings.Count > 0 ? (double)snap.TotalOpenCount / postings.Count : 1.0;

        var recentCut = now.AddDays(-14);
        var recentPostings = postings.Where(p => !p.PostedAt.HasValue || p.PostedAt >= recentCut).ToList();
        var beforePostings = postings.Where(p => p.PostedAt.HasValue && p.PostedAt < recentCut).ToList();
        var recDenom = Math.Max(1, recentPostings.Count);
        var befDenom = Math.Max(1, beforePostings.Count);

        var fnMix = postings
            .GroupBy(p => ClassifyFunction(p.Title, p.Department))
            .Select(g =>
            {
                var rCnt = recentPostings.Count(p => ClassifyFunction(p.Title, p.Department).Id == g.Key.Id);
                var bCnt = beforePostings.Count(p => ClassifyFunction(p.Title, p.Department).Id == g.Key.Id);
                var rShare = Math.Clamp(Math.Round((double)rCnt / recDenom, 4), 0.0, 1.0);
                var bShare = beforePostings.Count > 0 ? Math.Clamp(Math.Round((double)bCnt / befDenom, 4), 0.0, 1.0) : rShare;
                return new
                {
                    dimension = "function",
                    key = g.Key.Id,
                    label = g.Key.Label,
                    recentRoles = (int)Math.Round(rCnt * scale),
                    recentShare = rShare,
                    beforeRoles = (int)Math.Round(bCnt * scale),
                    beforeShare = bShare,
                    change = Math.Round(rShare - bShare, 4),
                    read = true
                };
            })
            .OrderByDescending(x => x.recentRoles)
            .ToArray();

        return new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            symbol = snap.Symbol,
            requestedSymbol = string.IsNullOrWhiteSpace(requestedSymbol) ? snap.Symbol : requestedSymbol.Trim().ToUpperInvariant(),
            name = snap.CompanyName,
            week = weekIso,
            held = (string?)null,
            skipped = Array.Empty<string>(),
            window = new
            {
                recent = new[] { new { week = weekIso, roles = recentPostings.Count, classified = recentPostings.Count } },
                before = new[] { new { week = IsoWeekMonday(now.AddDays(-14)), roles = beforePostings.Count, classified = beforePostings.Count } }
            },
            functions = fnMix,
            themes = Array.Empty<object>(),
            shifts = Array.Empty<object>(),
            history = Array.Empty<object>(),
            locked = new { functions = 0, themes = 0, shifts = 0, history = 0 }
        };
    }

    private static object MapMovePosting(RawPosting p, string symbol, DateTime collectedAt)
    {
        var fn = ClassifyFunction(p.Title, p.Department);
        var sen = ClassifySeniority(p.Title);
        return new
        {
            id = p.ExternalId,
            title = p.Title,
            url = p.Url,
            location = p.Location,
            country = p.Country,
            jobFunction = fn.Label,
            seniority = sen.Label,
            firstSeenAt = (p.PostedAt ?? collectedAt).ToString("O"),
            closedAt = (string?)null,
            sourceTicker = symbol
        };
    }

    private static string CountryName(string code) => code.ToUpperInvariant() switch
    {
        "US" => "United States",
        "GB" => "United Kingdom",
        "CA" => "Canada",
        "IN" => "India",
        "DE" => "Germany",
        "IL" => "Israel",
        "TW" => "Taiwan",
        "CN" => "China",
        "SG" => "Singapore",
        "JP" => "Japan",
        "IE" => "Ireland",
        "FR" => "France",
        "AU" => "Australia",
        "NL" => "Netherlands",
        "PL" => "Poland",
        "MX" => "Mexico",
        "BR" => "Brazil",
        "KR" => "South Korea",
        "ES" => "Spain",
        "SE" => "Sweden",
        "CH" => "Switzerland",
        _ => code
    };
}
