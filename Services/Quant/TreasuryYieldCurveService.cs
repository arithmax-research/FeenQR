#nullable enable

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Services.Storage;

namespace QuantResearchAgent.Services.Quant;

public sealed record YieldCurvePoint(string Tenor, double Years, double RateDecimal);

public sealed record CboeContractRow(
    string ContractSymbol,
    string Type,
    double Strike,
    double LastPrice,
    double Bid,
    double Ask,
    long Volume,
    long OpenInterest,
    double ImpliedVolatility,
    double Delta,
    double Gamma,
    double Theta,
    double Vega);

public sealed record CboeParsedChain(
    string Symbol,
    double SpotPrice,
    List<long> Expirations,
    long SelectedExpiration,
    List<CboeContractRow> Calls,
    List<CboeContractRow> Puts);

/// <summary>
/// Keyless U.S. Treasury CMT yield curve + Cboe delayed full-chain options parser/fetcher
/// modeled on Fincept's scripts/derivatives/deriv_market.py.
/// </summary>
public sealed class TreasuryYieldCurveService
{
    private const int CacheSchemaVersion = 1;
    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly Regex OccSuffixRegex = new(@"(\d{6})([CP])(\d{8})$", RegexOptions.Compiled);

    private static readonly Dictionary<string, double> TenorYearsMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1 Mo"] = 1.0 / 12.0,
        ["2 Mo"] = 2.0 / 12.0,
        ["3 Mo"] = 3.0 / 12.0,
        ["4 Mo"] = 4.0 / 12.0,
        ["6 Mo"] = 6.0 / 12.0,
        ["1 Yr"] = 1.0,
        ["2 Yr"] = 2.0,
        ["3 Yr"] = 3.0,
        ["5 Yr"] = 5.0,
        ["7 Yr"] = 7.0,
        ["10 Yr"] = 10.0,
        ["20 Yr"] = 20.0,
        ["30 Yr"] = 30.0,
    };

    private static readonly Dictionary<string, string> IndexRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SPX"] = "_SPX",
        ["^SPX"] = "_SPX",
        ["NDX"] = "_NDX",
        ["^NDX"] = "_NDX",
        ["VIX"] = "_VIX",
        ["^VIX"] = "_VIX",
        ["RUT"] = "_RUT",
        ["^RUT"] = "_RUT",
        ["XSP"] = "_XSP",
        ["OEX"] = "_OEX",
        ["DJX"] = "_DJX",
    };

    private readonly SqliteCacheStore? _cacheStore;
    private readonly ILogger<TreasuryYieldCurveService>? _logger;

    public TreasuryYieldCurveService(
        SqliteCacheStore? cacheStore = null,
        ILogger<TreasuryYieldCurveService>? logger = null)
    {
        _cacheStore = cacheStore;
        _logger = logger;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) FeenQR/2.0");
        return client;
    }

    public static string NormalizeCboeSymbol(string symbol)
    {
        var clean = (symbol ?? string.Empty).Trim().ToUpperInvariant();
        if (IndexRoots.TryGetValue(clean, out var mapped)) return mapped;
        return clean.TrimStart('^').Replace('.', '-');
    }

    public static bool TryParseOccSymbol(string occ, out DateOnly expiry, out bool isCall, out double strike)
    {
        expiry = default;
        isCall = false;
        strike = 0;
        if (string.IsNullOrWhiteSpace(occ)) return false;

        var m = OccSuffixRegex.Match(occ.Trim().ToUpperInvariant());
        if (!m.Success) return false;

        var yymmdd = m.Groups[1].Value;
        if (!int.TryParse(yymmdd[0..2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int yy) ||
            !int.TryParse(yymmdd[2..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mm) ||
            !int.TryParse(yymmdd[4..6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dd))
        {
            return false;
        }

        int year = 2000 + yy;
        if (mm is < 1 or > 12 || dd < 1 || dd > DateTime.DaysInMonth(year, mm)) return false;

        expiry = new DateOnly(year, mm, dd);
        isCall = m.Groups[2].Value == "C";
        if (!long.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long strikeThousandths))
            return false;

        strike = strikeThousandths / 1000.0;
        return strike > 0;
    }

    public static List<YieldCurvePoint> ParseTreasuryCmtCsv(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return new();

        var lines = csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return new();

        var headers = SplitCsvLine(lines[0]).Select(h => h.Trim().Trim('"')).ToArray();
        int dateCol = Array.FindIndex(headers, h => h.Equals("Date", StringComparison.OrdinalIgnoreCase));
        if (dateCol < 0) dateCol = 0;

        DateOnly latestDate = DateOnly.MinValue;
        string[]? latestRow = null;

        for (int i = 1; i < lines.Length; i++)
        {
            var cols = SplitCsvLine(lines[i]);
            if (cols.Length <= dateCol) continue;
            var dRaw = cols[dateCol].Trim().Trim('"');
            if (DateOnly.TryParse(dRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) &&
                dt >= latestDate)
            {
                latestDate = dt;
                latestRow = cols;
            }
        }

        if (latestRow == null) return new();

        var points = new List<YieldCurvePoint>();
        for (int c = 0; c < headers.Length && c < latestRow.Length; c++)
        {
            if (!TenorYearsMap.TryGetValue(headers[c], out double years)) continue;
            var rawVal = latestRow[c].Trim().Trim('"');
            if (double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) &&
                double.IsFinite(pct))
            {
                points.Add(new YieldCurvePoint(headers[c], years, pct / 100.0));
            }
        }

        return points.OrderBy(p => p.Years).ToList();
    }

    public static double InterpolateRate(IReadOnlyList<YieldCurvePoint> curve, double dteDays, double fallback = 0.0425)
    {
        if (curve == null || curve.Count == 0) return fallback;
        double targetYears = Math.Max(0.0, dteDays) / 365.0;
        if (targetYears <= curve[0].Years) return curve[0].RateDecimal;
        if (targetYears >= curve[^1].Years) return curve[^1].RateDecimal;

        for (int i = 1; i < curve.Count; i++)
        {
            var lo = curve[i - 1];
            var hi = curve[i];
            if (targetYears <= hi.Years)
            {
                double span = hi.Years - lo.Years;
                if (span <= 1e-9) return lo.RateDecimal;
                double frac = (targetYears - lo.Years) / span;
                return lo.RateDecimal + (frac * (hi.RateDecimal - lo.RateDecimal));
            }
        }

        return curve[^1].RateDecimal;
    }

    public static CboeParsedChain? ParseCboeDelayedChainJson(string json, string symbol, long? requestedExpiration = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
            return null;

        double spot = ReadDouble(dataEl, "current_price");
        if (spot <= 0) spot = ReadDouble(dataEl, "close");

        if (!dataEl.TryGetProperty("options", out var optionsEl) || optionsEl.ValueKind != JsonValueKind.Array)
            return null;

        var parsedByExpiry = new SortedDictionary<long, (List<CboeContractRow> Calls, List<CboeContractRow> Puts)>();

        foreach (var opt in optionsEl.EnumerateArray())
        {
            var occ = opt.TryGetProperty("option", out var symEl) ? symEl.GetString() : null;
            if (string.IsNullOrEmpty(occ) || !TryParseOccSymbol(occ, out var expDate, out bool isCall, out double strike))
                continue;

            long expUnix = new DateTimeOffset(expDate.ToDateTime(new TimeOnly(21, 0), DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (!parsedByExpiry.TryGetValue(expUnix, out var bucket))
            {
                bucket = (new List<CboeContractRow>(), new List<CboeContractRow>());
                parsedByExpiry[expUnix] = bucket;
            }

            double iv = ReadDouble(opt, "iv");
            if (iv > 5.0) iv /= 100.0;

            var row = new CboeContractRow(
                ContractSymbol: occ,
                Type: isCall ? "call" : "put",
                Strike: strike,
                LastPrice: ReadDouble(opt, "last_trade_price"),
                Bid: ReadDouble(opt, "bid"),
                Ask: ReadDouble(opt, "ask"),
                Volume: ReadLong(opt, "volume"),
                OpenInterest: ReadLong(opt, "open_interest"),
                ImpliedVolatility: iv,
                Delta: ReadDouble(opt, "delta"),
                Gamma: ReadDouble(opt, "gamma"),
                Theta: ReadDouble(opt, "theta"),
                Vega: ReadDouble(opt, "vega"));

            if (isCall) bucket.Calls.Add(row);
            else bucket.Puts.Add(row);
        }

        if (parsedByExpiry.Count == 0) return null;

        var expirations = parsedByExpiry.Keys.ToList();
        long selected = requestedExpiration.HasValue && parsedByExpiry.ContainsKey(requestedExpiration.Value)
            ? requestedExpiration.Value
            : expirations[0];

        if (requestedExpiration.HasValue && !parsedByExpiry.ContainsKey(requestedExpiration.Value))
        {
            selected = expirations.OrderBy(e => Math.Abs(e - requestedExpiration.Value)).First();
        }

        var chosen = parsedByExpiry[selected];
        return new CboeParsedChain(
            Symbol: symbol.Trim().ToUpperInvariant(),
            SpotPrice: spot,
            Expirations: expirations,
            SelectedExpiration: selected,
            Calls: chosen.Calls.OrderBy(c => c.Strike).ToList(),
            Puts: chosen.Puts.OrderBy(p => p.Strike).ToList());
    }

    public async Task<double> GetRiskFreeRateAsync(double dteDays, CancellationToken ct = default)
    {
        try
        {
            int year = DateTime.UtcNow.Year;
            string cacheKey = $"treasury:cmt:{year}";
            List<YieldCurvePoint>? curve = null;

            if (_cacheStore != null && _cacheStore.TryGet(cacheKey, CacheSchemaVersion, out var cachedJson, out _, allowStale: false))
            {
                curve = JsonSerializer.Deserialize<List<YieldCurvePoint>>(cachedJson);
            }

            if (curve == null || curve.Count == 0)
            {
                string url = $"https://home.treasury.gov/resource-center/data-chart-center/interest-rates/daily-treasury-rates.csv/{year}/all?type=daily_treasury_yield_curve&field_tdr_date_value={year}&page&_format=csv";
                using var resp = await SharedHttp.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var csv = await resp.Content.ReadAsStringAsync(ct);
                    curve = ParseTreasuryCmtCsv(csv);
                    if (curve.Count > 0)
                    {
                        _cacheStore?.Set(cacheKey, JsonSerializer.Serialize(curve), TimeSpan.FromHours(6), CacheSchemaVersion);
                    }
                }
            }

            return curve is { Count: > 0 } ? InterpolateRate(curve, dteDays) : 0.0425;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Treasury CMT curve fetch unavailable; falling back to 4.25%");
            return 0.0425;
        }
    }

    public async Task<CboeParsedChain?> FetchCboeChainAsync(string symbol, long? requestedExpiration = null, CancellationToken ct = default)
    {
        try
        {
            string cboeSym = NormalizeCboeSymbol(symbol);
            string cacheKey = $"cboe:chain:{cboeSym}";
            string? rawJson = null;

            if (_cacheStore != null && _cacheStore.TryGet(cacheKey, CacheSchemaVersion, out var cached, out _, allowStale: false))
            {
                rawJson = cached;
            }
            else
            {
                string url = $"https://cdn.cboe.com/api/global/delayed_quotes/options/{Uri.EscapeDataString(cboeSym)}.json";
                using var resp = await SharedHttp.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) return null;
                rawJson = await resp.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    _cacheStore?.Set(cacheKey, rawJson, TimeSpan.FromMinutes(3), CacheSchemaVersion);
                }
            }

            return string.IsNullOrWhiteSpace(rawJson)
                ? null
                : ParseCboeDelayedChainJson(rawJson, symbol, requestedExpiration);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Cboe delayed options fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    private static string[] SplitCsvLine(string line)
    {
        var result = new List<string>();
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (line[i] == ',' && !inQuotes)
            {
                result.Add(line[start..i]);
                start = i + 1;
            }
        }
        result.Add(line[start..]);
        return result.ToArray();
    }

    private static double ReadDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0.0;

    private static long ReadLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0L;
}
