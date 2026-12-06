using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace Server.Services;

public sealed record MacroYearPoint(int Year, double Value);

public sealed record CountryMacroMetric(
    string Id,
    string Name,
    string ShortName,
    string Unit,
    int? LatestYear,
    double? LatestValue,
    double? PreviousValue,
    double? Delta,
    List<MacroYearPoint> History);

public sealed class CountryMacroScorecard
{
    public string CountryCode { get; set; } = string.Empty;
    public string CountryName { get; set; } = string.Empty;
    public string Source { get; set; } = "World Bank (WDI)";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<CountryMacroMetric> Metrics { get; set; } = new();
}

public sealed record CountryComparisonSeries(
    string Code,
    string Name,
    int? LatestYear,
    double? LatestValue,
    double? PreviousValue,
    List<MacroYearPoint> History);

public sealed class MultiCountryMacroComparison
{
    public string IndicatorId { get; set; } = string.Empty;
    public string IndicatorName { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public string Source { get; set; } = "World Bank (WDI)";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<CountryComparisonSeries> Countries { get; set; } = new();
}

public sealed class QuantGlobalMacroEngine
{
    private const string WorldBankBase = "https://api.worldbank.org/v2";
    private static readonly HttpClient Client = CreateClient();
    private static readonly ConcurrentDictionary<string, (DateTime Expires, CountryMacroScorecard Data)> ScorecardCache = new();
    private static readonly ConcurrentDictionary<string, (DateTime Expires, MultiCountryMacroComparison Data)> CompareCache = new();

    public static readonly (string Id, string Name, string ShortName, string Unit)[] CoreIndicators =
    {
        ("NY.GDP.MKTP.CD", "GDP (Current US$)", "GDP", "USD"),
        ("NY.GDP.MKTP.KD.ZG", "Real GDP Growth (Annual %)", "GDP Growth", "%"),
        ("FP.CPI.TOTL.ZG", "Inflation, Consumer Prices (Annual %)", "CPI Inflation", "%"),
        ("SL.UEM.TOTL.ZS", "Unemployment Rate (% of Labor Force)", "Unemployment", "%"),
        ("NY.GDP.PCAP.CD", "GDP Per Capita (Current US$)", "GDP / Capita", "USD"),
        ("GC.DOD.TOTL.GD.ZS", "Central Government Debt (% of GDP)", "Govt Debt / GDP", "%"),
        ("BN.CAB.XOKA.GD.ZS", "Current Account Balance (% of GDP)", "Current Acct / GDP", "%"),
        ("NE.EXP.GNFS.ZS", "Exports of Goods & Services (% of GDP)", "Exports / GDP", "%"),
    };

    private static readonly Dictionary<string, string> CountryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UK"] = "GB",
        ["USA"] = "US",
        ["EU"] = "EUU",
        ["EUROZONE"] = "EMU",
        ["EA"] = "EMU",
        ["CHINA"] = "CN",
        ["JAPAN"] = "JP",
        ["GERMANY"] = "DE",
        ["FRANCE"] = "FR",
        ["INDIA"] = "IN",
        ["CANADA"] = "CA",
        ["AUSTRALIA"] = "AU",
        ["SWITZERLAND"] = "CH",
        ["BRAZIL"] = "BR",
        ["KOREA"] = "KR",
        ["SINGAPORE"] = "SG",
        ["KENYA"] = "KE",
        ["NIGERIA"] = "NG",
        ["MEXICO"] = "MX",
        ["WORLD"] = "WLD",
    };

    private readonly ILogger<QuantGlobalMacroEngine> _logger;

    public QuantGlobalMacroEngine(ILogger<QuantGlobalMacroEngine> logger)
    {
        _logger = logger;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("FeenQR-Macro/1.0");
        return c;
    }

    public static string NormalizeCountryCode(string raw)
    {
        var trimmed = (raw ?? "US").Trim().ToUpperInvariant();
        return CountryAliases.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;
    }

    public async Task<CountryMacroScorecard> GetCountryScorecardAsync(string rawCountry, CancellationToken ct = default)
    {
        var code = NormalizeCountryCode(rawCountry);
        if (ScorecardCache.TryGetValue(code, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Data;

        var tasks = CoreIndicators.Select(async ind =>
        {
            try
            {
                var url = $"{WorldBankBase}/country/{Uri.EscapeDataString(code)}/indicator/{ind.Id}?date=2000:2026&per_page=100&format=json";
                using var resp = await Client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) return (ind, (string?)null, new List<MacroYearPoint>());

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2)
                    return (ind, (string?)null, new List<MacroYearPoint>());

                var rows = doc.RootElement[1];
                if (rows.ValueKind != JsonValueKind.Array)
                    return (ind, (string?)null, new List<MacroYearPoint>());

                string? resolvedName = null;
                var pts = new List<MacroYearPoint>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (resolvedName == null && row.TryGetProperty("country", out var cEl) && cEl.TryGetProperty("value", out var cv))
                        resolvedName = cv.GetString();

                    if (!row.TryGetProperty("value", out var vEl) || vEl.ValueKind != JsonValueKind.Number) continue;
                    if (!row.TryGetProperty("date", out var dEl) || !int.TryParse(dEl.GetString(), out var yr)) continue;
                    pts.Add(new MacroYearPoint(yr, Math.Round(vEl.GetDouble(), 3)));
                }
                pts.Sort((a, b) => a.Year.CompareTo(b.Year));
                return (ind, resolvedName, pts);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "World Bank fetch failed for {Country}/{Indicator}", code, ind.Id);
                return (ind, (string?)null, new List<MacroYearPoint>());
            }
        });

        var results = await Task.WhenAll(tasks);
        var countryName = results.Select(r => r.Item2).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? code;

        var metrics = results.Select(r =>
        {
            var pts = r.Item3;
            var latest = pts.Count > 0 ? pts[^1] : null;
            var prev = pts.Count > 1 ? pts[^2] : null;
            double? delta = (latest != null && prev != null) ? Math.Round(latest.Value - prev.Value, 3) : null;
            return new CountryMacroMetric(
                r.ind.Id,
                r.ind.Name,
                r.ind.ShortName,
                r.ind.Unit,
                latest?.Year,
                latest?.Value,
                prev?.Value,
                delta,
                pts);
        }).ToList();

        if (metrics.All(m => m.LatestValue == null))
        {
            throw new InvalidOperationException($"No World Bank macro data found for country code '{rawCountry}'. Try ISO-2 codes like US, CN, JP, GB, DE, IN, EUU, EMU, KE, BR.");
        }

        var scorecard = new CountryMacroScorecard
        {
            CountryCode = code,
            CountryName = countryName,
            Metrics = metrics,
            UpdatedAt = DateTime.UtcNow,
        };

        ScorecardCache[code] = (DateTime.UtcNow.AddHours(6), scorecard);
        return scorecard;
    }

    public async Task<MultiCountryMacroComparison> CompareCountriesAsync(
        IEnumerable<string> rawCountries,
        string indicatorId = "NY.GDP.MKTP.KD.ZG",
        CancellationToken ct = default)
    {
        var codes = rawCountries
            .Select(NormalizeCountryCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .Take(8)
            .ToList();
        if (codes.Count == 0) codes = new List<string> { "US", "CN", "EMU", "JP", "GB", "IN" };

        var indMeta = CoreIndicators.FirstOrDefault(x => x.Id.Equals(indicatorId, StringComparison.OrdinalIgnoreCase));
        var resolvedId = string.IsNullOrWhiteSpace(indMeta.Id) ? indicatorId.Trim() : indMeta.Id;
        var cacheKey = $"{string.Join(";", codes)}:{resolvedId}";
        if (CompareCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Data;

        var joined = string.Join(";", codes);
        var url = $"{WorldBankBase}/country/{Uri.EscapeDataString(joined)}/indicator/{Uri.EscapeDataString(resolvedId)}?date=2005:2026&per_page=1000&format=json";
        using var resp = await Client.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"World Bank returned HTTP {(int)resp.StatusCode} for {joined} / {resolvedId}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2 || doc.RootElement[1].ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"No comparison rows returned by World Bank for {resolvedId}.");

        var byCountry = new Dictionary<string, (string Name, List<MacroYearPoint> Points)>(StringComparer.OrdinalIgnoreCase);
        string? indicatorName = indMeta.Name;

        foreach (var row in doc.RootElement[1].EnumerateArray())
        {
            if (string.IsNullOrWhiteSpace(indicatorName) && row.TryGetProperty("indicator", out var iEl) && iEl.TryGetProperty("value", out var iv))
                indicatorName = iv.GetString();

            var iso2 = row.TryGetProperty("country", out var cEl) && cEl.TryGetProperty("id", out var cid) ? cid.GetString() ?? "" : "";
            var iso3 = row.TryGetProperty("countryiso3code", out var c3) ? c3.GetString() ?? "" : "";
            var cName = cEl.ValueKind == JsonValueKind.Object && cEl.TryGetProperty("value", out var cn) ? cn.GetString() ?? iso2 : iso2;
            var key = !string.IsNullOrWhiteSpace(iso2) ? iso2 : iso3;
            if (string.IsNullOrWhiteSpace(key)) continue;

            if (!row.TryGetProperty("value", out var vEl) || vEl.ValueKind != JsonValueKind.Number) continue;
            if (!row.TryGetProperty("date", out var dEl) || !int.TryParse(dEl.GetString(), out var yr)) continue;

            if (!byCountry.TryGetValue(key, out var entry))
            {
                entry = (cName, new List<MacroYearPoint>());
                byCountry[key] = entry;
            }
            entry.Points.Add(new MacroYearPoint(yr, Math.Round(vEl.GetDouble(), 3)));
        }

        var series = byCountry.Select(kv =>
        {
            var pts = kv.Value.Points.OrderBy(p => p.Year).ToList();
            var latest = pts.Count > 0 ? pts[^1] : null;
            var prev = pts.Count > 1 ? pts[^2] : null;
            return new CountryComparisonSeries(kv.Key, kv.Value.Name, latest?.Year, latest?.Value, prev?.Value, pts);
        })
        .OrderByDescending(s => s.LatestValue ?? double.MinValue)
        .ToList();

        var comparison = new MultiCountryMacroComparison
        {
            IndicatorId = resolvedId,
            IndicatorName = indicatorName ?? resolvedId,
            Unit = string.IsNullOrWhiteSpace(indMeta.Unit) ? "" : indMeta.Unit,
            Countries = series,
            UpdatedAt = DateTime.UtcNow,
        };

        CompareCache[cacheKey] = (DateTime.UtcNow.AddHours(6), comparison);
        return comparison;
    }
}
