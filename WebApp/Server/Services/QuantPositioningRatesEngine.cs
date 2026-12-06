using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using QuantResearchAgent.Services;

namespace Server.Services;

// ── CFTC COT Models ──────────────────────────────────────────────────────────

public sealed record CotContractRow(
    string Code,
    string Name,
    string AssetClass,
    string ReportType,
    string ReportDate,
    long OpenInterest,
    long SpecLong,
    long SpecShort,
    long SpecNet,
    long WowNetChange,
    double NetPctOi,
    double Percentile52w,
    double ZScore52w,
    long SecondaryNet,
    string SecondaryLabel,
    string Signal);

public sealed class CotPositioningBoard
{
    public string LatestReportDate { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int ExtremeLongCount { get; set; }
    public int ExtremeShortCount { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<CotContractRow> Contracts { get; set; } = new();
}

// ── G10 Sovereign Yield Curves Models ────────────────────────────────────────

public sealed record SovereignCurvePoint(string Tenor, double YieldPct);

public sealed record SovereignYieldCurveRow(
    string CountryCode,
    string CountryName,
    string Currency,
    string Source,
    string AsOfDate,
    double? YieldShort,
    string ShortTenor,
    double? Yield2Y,
    double? Yield5Y,
    double? Yield10Y,
    double? Yield30Y,
    double? Slope10s2sBps,
    double? SpreadVsUs10YBps,
    bool IsInverted,
    List<SovereignCurvePoint> CurvePoints);

public sealed class G10YieldCurvesBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double? Us10Y { get; set; }
    public int InvertedCount { get; set; }
    public string HighestCarryCountry { get; set; } = "—";
    public string LowestYieldCountry { get; set; } = "—";
    public List<string> Warnings { get; set; } = new();
    public List<SovereignYieldCurveRow> Curves { get; set; } = new();
}

// ── Live SEC 8-K Event Wire Models ───────────────────────────────────────────

public sealed record Sec8KEventRow(
    string Ticker,
    string CompanyName,
    string Cik,
    string AccessionNumber,
    string FiledDate,
    string UpdatedUtc,
    List<string> ItemCodes,
    string PrimaryCategory,
    string Materiality,
    string Summary,
    string Url);

public sealed class Sec8KEventWireResult
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int TotalCount { get; set; }
    public int HighMaterialityCount { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<Sec8KEventRow> Events { get; set; } = new();
}

// ── Sentiment, Stress & Fed Net Liquidity Models ─────────────────────────────

public sealed record FearGreedComponent(string Name, double Score, string Rating);

public sealed record LiquidityHistoryPoint(string Date, double NetLiquidityTrillions, double WalclTrillions, double TgaBillions, double RrpBillions);

public sealed record EtfFlowProxyRow(
    string Symbol,
    string Name,
    string Group,
    double Price,
    double Change1dPct,
    double Change5dPct,
    double Change21dPct,
    double DollarVolumeMillions,
    double RelativeVolume,
    string FlowTone);

public sealed class SentimentLiquidityBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double FearGreedScore { get; set; }
    public string FearGreedRating { get; set; } = "NEUTRAL";
    public string FearGreedSource { get; set; } = string.Empty;
    public double? FearGreed1WAgo { get; set; }
    public double? FearGreed1MAgo { get; set; }
    public List<FearGreedComponent> FearGreedComponents { get; set; } = new();

    public double? StlFinancialStress { get; set; }
    public double? ChicagoNfci { get; set; }
    public double? FedAssetsTrillions { get; set; }
    public double? TreasuryTgaBillions { get; set; }
    public string? TreasuryTgaDate { get; set; }
    public double? ReverseRepoBillions { get; set; }
    public double? NetLiquidityTrillions { get; set; }
    public double? NetLiquidity4WChangeBillions { get; set; }
    public string LiquidityRegime { get; set; } = "NEUTRAL";
    public List<LiquidityHistoryPoint> NetLiquidityHistory { get; set; } = new();
    public List<EtfFlowProxyRow> EtfFlows { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Live Positioning, G10 Sovereign Rates, SEC Form 8-K Catalyst Wire, and
/// Market Sentiment / Fed Net Liquidity engine. Zero synthetic/mock numbers.
/// </summary>
public sealed class QuantPositioningRatesEngine
{
    private readonly MarketDataService _marketData;
    private readonly ILogger<QuantPositioningRatesEngine> _logger;

    private static readonly HttpClient PublicHttp = CreateClient("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
    private static readonly HttpClient SecHttp = CreateClient("FeenQR-Research/1.0 (research@feenqr.local)");

    private static readonly ConcurrentDictionary<string, (DateTime Expires, List<FredSpreadPoint> Pts)> FredCache = new();
    private static readonly ConcurrentDictionary<string, string> CikToTicker = new();
    private static DateTime _cikMapExpires = DateTime.MinValue;
    private static readonly SemaphoreSlim CikLock = new(1, 1);

    private static (DateTime Expires, CotPositioningBoard? Data) _cotCache;
    private static (DateTime Expires, G10YieldCurvesBoard? Data) _g10Cache;
    private static (DateTime Expires, Sec8KEventWireResult? Data) _sec8KCache;
    private static (DateTime Expires, SentimentLiquidityBoard? Data) _liqCache;

    private static readonly Dictionary<string, (string Category, string Materiality)> Sec8KItemCatalog = new()
    {
        ["1.01"] = ("Material Agreement / M&A", "HIGH"),
        ["1.02"] = ("Agreement Termination", "HIGH"),
        ["1.03"] = ("Bankruptcy / Receivership", "HIGH"),
        ["1.05"] = ("Cybersecurity Incident", "HIGH"),
        ["2.01"] = ("Acquisition / Disposition", "HIGH"),
        ["2.02"] = ("Earnings / Results", "HIGH"),
        ["2.03"] = ("Debt / Financial Obligation", "MEDIUM"),
        ["2.04"] = ("Triggering Event / Acceleration", "HIGH"),
        ["2.05"] = ("Restructuring / Exit Costs", "HIGH"),
        ["2.06"] = ("Material Impairment", "HIGH"),
        ["3.01"] = ("Delisting / Listing Notice", "HIGH"),
        ["3.02"] = ("Unregistered Equity Sale", "MEDIUM"),
        ["3.03"] = ("Security Holder Rights Mod", "MEDIUM"),
        ["4.01"] = ("Auditor Change", "HIGH"),
        ["4.02"] = ("Financial Restatement", "HIGH"),
        ["5.01"] = ("Change in Control", "HIGH"),
        ["5.02"] = ("Executive / Board Change", "HIGH"),
        ["5.03"] = ("Bylaws / Charter Amendment", "MEDIUM"),
        ["5.07"] = ("Shareholder Vote", "ROUTINE"),
        ["7.01"] = ("Reg FD Disclosure", "MEDIUM"),
        ["8.01"] = ("Other Corporate Event", "ROUTINE"),
        ["9.01"] = ("Financial Exhibits", "ROUTINE"),
    };

    public QuantPositioningRatesEngine(
        MarketDataService marketData,
        ILogger<QuantPositioningRatesEngine> logger)
    {
        _marketData = marketData;
        _logger = logger;
    }

    private static HttpClient CreateClient(string ua)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(22) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        return client;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 1. CFTC COMMITMENTS OF TRADERS (COT) — TFF FINANCIAL + DISAGGREGATED COMM
    // ══════════════════════════════════════════════════════════════════════════

    private sealed record FinancialCotSpec(string Code, string Name, string AssetClass, string ContractCode);
    private sealed record CommodityCotSpec(string Code, string Name, string AssetClass, string ContractCode);

    private static readonly FinancialCotSpec[] FinancialTargets =
    [
        new("ES", "S&P 500 E-Mini", "Equities", "13874A"),
        new("NQ", "Nasdaq 100 E-Mini", "Equities", "209742"),
        new("RTY", "Russell 2000 E-Mini", "Equities", "239742"),
        new("ZN", "US 10Y Treasury Note", "Rates", "043602"),
        new("ZT", "US 2Y Treasury Note", "Rates", "042601"),
        new("ZB", "US 30Y Treasury Bond", "Rates", "020601"),
        new("EUR", "Euro FX", "FX", "099741"),
        new("JPY", "Japanese Yen", "FX", "097741"),
        new("GBP", "British Pound", "FX", "096742"),
        new("CAD", "Canadian Dollar", "FX", "090741"),
        new("AUD", "Australian Dollar", "FX", "232741"),
        new("CHF", "Swiss Franc", "FX", "092741"),
        new("BTC", "CME Bitcoin", "Crypto", "133741"),
    ];

    private static readonly CommodityCotSpec[] CommodityTargets =
    [
        new("GC", "COMEX Gold", "Metals", "088691"),
        new("SI", "COMEX Silver", "Metals", "084691"),
        new("HG", "COMEX Copper", "Metals", "085692"),
        new("CL", "WTI Crude Oil", "Energy", "067651"),
        new("NG", "Henry Hub Natural Gas", "Energy", "023651"),
    ];

    public async Task<CotPositioningBoard> GetCotPositioningAsync(CancellationToken ct = default)
    {
        if (_cotCache.Data != null && _cotCache.Expires > DateTime.UtcNow)
            return _cotCache.Data;

        var board = new CotPositioningBoard();
        var finCodes = string.Join(",", FinancialTargets.Select(t => $"'{t.ContractCode}'"));
        var commCodes = string.Join(",", CommodityTargets.Select(t => $"'{t.ContractCode}'"));

        var finUrl =
            "https://publicreporting.cftc.gov/resource/yw9f-hn96.json" +
            $"?$limit=1000&$order=report_date_as_yyyy_mm_dd%20DESC&$where=" +
            Uri.EscapeDataString($"futonly_or_combined='Combined' AND cftc_contract_market_code IN({finCodes})");

        var commUrl =
            "https://publicreporting.cftc.gov/resource/rxbv-e226.json" +
            $"?$limit=600&$order=report_date_as_yyyy_mm_dd%20DESC&$where=" +
            Uri.EscapeDataString($"futonly_or_combined='Combined' AND cftc_contract_market_code IN({commCodes})");

        var finTask = FetchJsonArrayAsync(finUrl, board.Warnings, "CFTC TFF Financials", ct);
        var commTask = FetchJsonArrayAsync(commUrl, board.Warnings, "CFTC Disaggregated Commodities", ct);
        await Task.WhenAll(finTask, commTask);

        var finRows = finTask.Result;
        var commRows = commTask.Result;

        var results = new List<CotContractRow>();

        foreach (var target in FinancialTargets)
        {
            var matched = finRows
                .Where(r => string.Equals(GetJsonStr(r, "cftc_contract_market_code"), target.ContractCode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => NormalizeDate(GetJsonStr(r, "report_date_as_yyyy_mm_dd")))
                .Take(52)
                .ToList();

            if (matched.Count == 0) continue;

            var latest = matched[0];
            var prior = matched.Count > 1 ? matched[1] : (JsonElement?)null;

            // TFF: Leveraged Funds = hedge funds/CTAs; Asset Managers = institutional real money
            long levLong = GetJsonLong(latest, "lev_money_positions_long");
            long levShort = GetJsonLong(latest, "lev_money_positions_short");
            long levNet = levLong - levShort;
            long priorLevNet = prior.HasValue
                ? GetJsonLong(prior.Value, "lev_money_positions_long") - GetJsonLong(prior.Value, "lev_money_positions_short")
                : levNet;

            long amNet = GetJsonLong(latest, "asset_mgr_positions_long") - GetJsonLong(latest, "asset_mgr_positions_short");
            long oi = Math.Max(1, GetJsonLong(latest, "open_interest_all"));
            var histNets = matched
                .Select(r => (double)(GetJsonLong(r, "lev_money_positions_long") - GetJsonLong(r, "lev_money_positions_short")))
                .ToList();

            var (pctl, z, signal) = ComputeCrowdedness(levNet, histNets);
            var reportDate = NormalizeDate(GetJsonStr(latest, "report_date_as_yyyy_mm_dd"));

            results.Add(new CotContractRow(
                target.Code, target.Name, target.AssetClass, "TFF", reportDate,
                oi, levLong, levShort, levNet, levNet - priorLevNet,
                Math.Round((levNet * 100.0) / oi, 2),
                pctl, z, amNet, "Asset Mgr", signal));
        }

        foreach (var target in CommodityTargets)
        {
            var matched = commRows
                .Where(r => string.Equals(GetJsonStr(r, "cftc_contract_market_code"), target.ContractCode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => NormalizeDate(GetJsonStr(r, "report_date_as_yyyy_mm_dd")))
                .Take(52)
                .ToList();

            if (matched.Count == 0) continue;

            var latest = matched[0];
            var prior = matched.Count > 1 ? matched[1] : (JsonElement?)null;

            long mmLong = GetJsonLong(latest, "m_money_positions_long_all");
            long mmShort = GetJsonLong(latest, "m_money_positions_short_all");
            long mmNet = mmLong - mmShort;
            long priorMmNet = prior.HasValue
                ? GetJsonLong(prior.Value, "m_money_positions_long_all") - GetJsonLong(prior.Value, "m_money_positions_short_all")
                : mmNet;

            long swapNet = GetJsonLong(latest, "swap_positions_long_all") - GetJsonLong(latest, "swap__positions_short_all");
            long oi = Math.Max(1, GetJsonLong(latest, "open_interest_all"));
            var histNets = matched
                .Select(r => (double)(GetJsonLong(r, "m_money_positions_long_all") - GetJsonLong(r, "m_money_positions_short_all")))
                .ToList();

            var (pctl, z, signal) = ComputeCrowdedness(mmNet, histNets);
            var reportDate = NormalizeDate(GetJsonStr(latest, "report_date_as_yyyy_mm_dd"));

            results.Add(new CotContractRow(
                target.Code, target.Name, target.AssetClass, "Disaggregated", reportDate,
                oi, mmLong, mmShort, mmNet, mmNet - priorMmNet,
                Math.Round((mmNet * 100.0) / oi, 2),
                pctl, z, swapNet, "Swap/Dealer", signal));
        }

        board.Contracts = results;
        board.LatestReportDate = results.Select(r => r.ReportDate).Where(d => !string.IsNullOrEmpty(d)).OrderByDescending(d => d).FirstOrDefault() ?? "—";
        board.ExtremeLongCount = results.Count(r => r.Signal.Contains("EXTREME LONG"));
        board.ExtremeShortCount = results.Count(r => r.Signal.Contains("EXTREME SHORT"));
        board.UpdatedAt = DateTime.UtcNow;

        if (results.Count > 0)
            _cotCache = (DateTime.UtcNow.AddHours(6), board);

        return board;
    }

    private static (double Percentile, double ZScore, string Signal) ComputeCrowdedness(long current, List<double> history)
    {
        if (history.Count < 4) return (50.0, 0.0, "NEUTRAL");
        double pctl = Math.Round((history.Count(v => v <= current) * 100.0) / history.Count, 1);
        double mean = history.Average();
        double variance = history.Sum(v => (v - mean) * (v - mean)) / history.Count;
        double std = Math.Sqrt(variance);
        double z = std > 1e-6 ? Math.Round((current - mean) / std, 2) : 0.0;

        string sig = (z, pctl) switch
        {
            ( >= 1.5, _) or (_, >= 92.0) => "EXTREME LONG",
            ( <= -1.5, _) or (_, <= 8.0) => "EXTREME SHORT",
            ( >= 1.0, _) => "CROWDED LONG",
            ( <= -1.0, _) => "CROWDED SHORT",
            _ => "NEUTRAL",
        };
        return (pctl, z, sig);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 2. G10 SOVEREIGN YIELD CURVES & CARRY SPREAD MATRIX
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<G10YieldCurvesBoard> GetG10YieldCurvesAsync(CancellationToken ct = default)
    {
        if (_g10Cache.Data != null && _g10Cache.Expires > DateTime.UtcNow)
            return _g10Cache.Data;

        var board = new G10YieldCurvesBoard();
        var warnings = new ConcurrentBag<string>();

        var usTask = FetchUsTreasuryCurveAsync(warnings, ct);
        var euTask = FetchEcbEuroCurveAsync(warnings, ct);
        var jpTask = FetchJapanMofCurveAsync(warnings, ct);
        var caTask = FetchCanadaBocCurveAsync(warnings, ct);
        var oecdTask = FetchOecdSovereignCurvesAsync(warnings, ct);

        await Task.WhenAll(usTask, euTask, jpTask, caTask, oecdTask);

        var rawCurves = new List<SovereignYieldCurveRow>();
        if (usTask.Result != null) rawCurves.Add(usTask.Result);
        if (euTask.Result != null) rawCurves.Add(euTask.Result);
        if (jpTask.Result != null) rawCurves.Add(jpTask.Result);
        if (caTask.Result != null) rawCurves.Add(caTask.Result);
        rawCurves.AddRange(oecdTask.Result);

        var us10 = rawCurves.FirstOrDefault(c => c.CountryCode == "US")?.Yield10Y;
        var enriched = rawCurves.Select(c =>
        {
            double? spreadVsUs = (c.Yield10Y.HasValue && us10.HasValue)
                ? Math.Round((c.Yield10Y.Value - us10.Value) * 100.0, 1)
                : null;
            return c with { SpreadVsUs10YBps = spreadVsUs };
        }).ToList();

        board.Us10Y = us10;
        board.Curves = enriched;
        board.InvertedCount = enriched.Count(c => c.IsInverted);
        board.HighestCarryCountry = enriched.Where(c => c.Yield10Y.HasValue).OrderByDescending(c => c.Yield10Y).FirstOrDefault() is { } hi
            ? $"{hi.CountryCode} ({hi.Yield10Y:0.00}%)" : "—";
        board.LowestYieldCountry = enriched.Where(c => c.Yield10Y.HasValue).OrderBy(c => c.Yield10Y).FirstOrDefault() is { } lo
            ? $"{lo.CountryCode} ({lo.Yield10Y:0.00}%)" : "—";
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        if (enriched.Count > 0)
            _g10Cache = (DateTime.UtcNow.AddHours(2), board);

        return board;
    }

    private async Task<SovereignYieldCurveRow?> FetchUsTreasuryCurveAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var series = new (string Id, string Tenor)[]
        {
            ("DGS3MO", "3M"), ("DGS1", "1Y"), ("DGS2", "2Y"), ("DGS5", "5Y"), ("DGS10", "10Y"), ("DGS20", "20Y"), ("DGS30", "30Y")
        };
        var map = new Dictionary<string, double>();
        string latestDate = "";

        var tasks = series.Select(async s =>
        {
            var pts = await FetchFredSeriesAsync(s.Id, ct);
            return (s.Tenor, Pt: pts.LastOrDefault());
        });
        var results = await Task.WhenAll(tasks);

        foreach (var (tenor, pt) in results)
        {
            if (pt == null) continue;
            map[tenor] = pt.Value;
            if (string.CompareOrdinal(pt.Date, latestDate) > 0) latestDate = pt.Date;
        }

        if (map.Count == 0)
        {
            warnings.Add("US Treasury FRED curve unavailable");
            return null;
        }

        double? y2 = map.TryGetValue("2Y", out var v2) ? v2 : null;
        double? y5 = map.TryGetValue("5Y", out var v5) ? v5 : null;
        double? y10 = map.TryGetValue("10Y", out var v10) ? v10 : null;
        double? y30 = map.TryGetValue("30Y", out var v30) ? v30 : null;
        double? yShort = map.TryGetValue("3M", out var v3m) ? v3m : y2;
        double? slope = (y10.HasValue && y2.HasValue) ? Math.Round((y10.Value - y2.Value) * 100.0, 1) : null;

        var ptsOut = series.Where(s => map.ContainsKey(s.Tenor))
            .Select(s => new SovereignCurvePoint(s.Tenor, Math.Round(map[s.Tenor], 3)))
            .ToList();

        return new SovereignYieldCurveRow("US", "United States", "USD", "US Treasury / FRED", latestDate,
            yShort, "3M", y2, y5, y10, y30, slope, 0.0, slope.HasValue && slope.Value < 0, ptsOut);
    }

    private async Task<SovereignYieldCurveRow?> FetchEcbEuroCurveAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            const string url = "https://data-api.ecb.europa.eu/service/data/YC/B.U2.EUR.4F.G_N_A.SV_C_YM.SR_3M+SR_1Y+SR_2Y+SR_5Y+SR_10Y+SR_20Y+SR_30Y?lastNObservations=1&format=csvdata";
            var csv = await FetchTextAsync(url, ct);
            if (string.IsNullOrWhiteSpace(csv)) return null;

            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) return null;

            var headers = SplitCsvLine(lines[0]);
            int colMat = Array.FindIndex(headers, h => h.Equals("DATA_TYPE_FM", StringComparison.OrdinalIgnoreCase));
            int colDate = Array.FindIndex(headers, h => h.Equals("TIME_PERIOD", StringComparison.OrdinalIgnoreCase));
            int colVal = Array.FindIndex(headers, h => h.Equals("OBS_VALUE", StringComparison.OrdinalIgnoreCase));
            if (colMat < 0 || colVal < 0) return null;

            var map = new Dictionary<string, double>();
            string latestDate = "";
            for (int i = 1; i < lines.Length; i++)
            {
                var cols = SplitCsvLine(lines[i]);
                if (cols.Length <= Math.Max(colMat, colVal)) continue;
                var code = cols[colMat].Trim();
                if (!code.StartsWith("SR_", StringComparison.OrdinalIgnoreCase)) continue;
                var tenor = code[3..].ToUpperInvariant();
                if (!double.TryParse(cols[colVal].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val)) continue;
                map[tenor] = Math.Round(val, 3);
                if (colDate >= 0 && cols.Length > colDate && string.CompareOrdinal(cols[colDate].Trim(), latestDate) > 0)
                    latestDate = cols[colDate].Trim();
            }

            if (map.Count == 0) return null;
            var order = new[] { "3M", "1Y", "2Y", "5Y", "10Y", "20Y", "30Y" };
            double? y2 = map.TryGetValue("2Y", out var v2) ? v2 : null;
            double? y5 = map.TryGetValue("5Y", out var v5) ? v5 : null;
            double? y10 = map.TryGetValue("10Y", out var v10) ? v10 : null;
            double? y30 = map.TryGetValue("30Y", out var v30) ? v30 : null;
            double? yShort = map.TryGetValue("3M", out var v3m) ? v3m : y2;
            double? slope = (y10.HasValue && y2.HasValue) ? Math.Round((y10.Value - y2.Value) * 100.0, 1) : null;

            var ptsOut = order.Where(map.ContainsKey).Select(t => new SovereignCurvePoint(t, map[t])).ToList();
            return new SovereignYieldCurveRow("EZ", "Eurozone (AAA)", "EUR", "ECB Yield Curve", latestDate,
                yShort, "3M", y2, y5, y10, y30, slope, null, slope.HasValue && slope.Value < 0, ptsOut);
        }
        catch (Exception ex)
        {
            warnings.Add($"ECB Eurozone curve unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<SovereignYieldCurveRow?> FetchJapanMofCurveAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            const string url = "https://www.mof.go.jp/english/policy/jgbs/reference/interest_rate/jgbcme.csv";
            var csv = await FetchTextAsync(url, ct);
            if (string.IsNullOrWhiteSpace(csv)) return null;

            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int headerIdx = Array.FindIndex(lines, l => l.StartsWith("Date,", StringComparison.OrdinalIgnoreCase));
            if (headerIdx < 0 || headerIdx >= lines.Length - 1) return null;

            var headers = SplitCsvLine(lines[headerIdx]);
            string[]? lastCols = null;
            for (int i = lines.Length - 1; i > headerIdx; i--)
            {
                var cols = SplitCsvLine(lines[i]);
                if (cols.Length >= 10 && cols[0].Contains('/'))
                {
                    lastCols = cols;
                    break;
                }
            }
            if (lastCols == null) return null;

            var map = new Dictionary<string, double>();
            for (int c = 1; c < Math.Min(headers.Length, lastCols.Length); c++)
            {
                var tenor = headers[c].Trim().ToUpperInvariant();
                if (double.TryParse(lastCols[c].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    map[tenor] = Math.Round(val, 3);
            }

            if (map.Count == 0) return null;
            var rawDate = lastCols[0].Trim();
            string isoDate = DateTime.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                ? dt.ToString("yyyy-MM-dd") : rawDate;

            var order = new[] { "1Y", "2Y", "5Y", "10Y", "20Y", "30Y" };
            double? y1 = map.TryGetValue("1Y", out var v1) ? v1 : null;
            double? y2 = map.TryGetValue("2Y", out var v2) ? v2 : null;
            double? y5 = map.TryGetValue("5Y", out var v5) ? v5 : null;
            double? y10 = map.TryGetValue("10Y", out var v10) ? v10 : null;
            double? y30 = map.TryGetValue("30Y", out var v30) ? v30 : null;
            double? slope = (y10.HasValue && y2.HasValue) ? Math.Round((y10.Value - y2.Value) * 100.0, 1) : null;

            var ptsOut = order.Where(map.ContainsKey).Select(t => new SovereignCurvePoint(t, map[t])).ToList();
            return new SovereignYieldCurveRow("JP", "Japan (JGB)", "JPY", "Japan MOF", isoDate,
                y1, "1Y", y2, y5, y10, y30, slope, null, slope.HasValue && slope.Value < 0, ptsOut);
        }
        catch (Exception ex)
        {
            warnings.Add($"Japan MOF JGB curve unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<SovereignYieldCurveRow?> FetchCanadaBocCurveAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        try
        {
            const string url = "https://www.bankofcanada.ca/valet/observations/group/bond_yields_benchmark/csv?recent=5";
            var csv = await FetchTextAsync(url, ct);
            if (string.IsNullOrWhiteSpace(csv)) return null;

            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int obsIdx = Array.FindIndex(lines, l => l.StartsWith("OBSERVATIONS", StringComparison.OrdinalIgnoreCase));
            int headerIdx = obsIdx >= 0 ? obsIdx + 1 : Array.FindIndex(lines, l => l.StartsWith("\"date\"", StringComparison.OrdinalIgnoreCase) || l.StartsWith("date,", StringComparison.OrdinalIgnoreCase));
            if (headerIdx < 0 || headerIdx >= lines.Length - 1) return null;

            var headers = SplitCsvLine(lines[headerIdx]);
            string[]? lastCols = null;
            for (int i = lines.Length - 1; i > headerIdx; i--)
            {
                var cols = SplitCsvLine(lines[i]);
                if (cols.Length >= 4 && Regex.IsMatch(cols[0].Trim(), @"^\d{4}-\d{2}-\d{2}$"))
                {
                    lastCols = cols;
                    break;
                }
            }
            if (lastCols == null) return null;

            var bocMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["BD.CDN.2YR.DQ.YLD"] = "2Y",
                ["BD.CDN.3YR.DQ.YLD"] = "3Y",
                ["BD.CDN.5YR.DQ.YLD"] = "5Y",
                ["BD.CDN.7YR.DQ.YLD"] = "7Y",
                ["BD.CDN.10YR.DQ.YLD"] = "10Y",
                ["BD.CDN.LONG.DQ.YLD"] = "30Y",
            };

            var map = new Dictionary<string, double>();
            for (int c = 1; c < Math.Min(headers.Length, lastCols.Length); c++)
            {
                if (bocMap.TryGetValue(headers[c].Trim(), out var tenor) &&
                    double.TryParse(lastCols[c].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                {
                    map[tenor] = Math.Round(val, 3);
                }
            }

            if (map.Count == 0) return null;
            var order = new[] { "2Y", "3Y", "5Y", "7Y", "10Y", "30Y" };
            double? y2 = map.TryGetValue("2Y", out var v2) ? v2 : null;
            double? y5 = map.TryGetValue("5Y", out var v5) ? v5 : null;
            double? y10 = map.TryGetValue("10Y", out var v10) ? v10 : null;
            double? y30 = map.TryGetValue("30Y", out var v30) ? v30 : null;
            double? slope = (y10.HasValue && y2.HasValue) ? Math.Round((y10.Value - y2.Value) * 100.0, 1) : null;

            var ptsOut = order.Where(map.ContainsKey).Select(t => new SovereignCurvePoint(t, map[t])).ToList();
            return new SovereignYieldCurveRow("CA", "Canada (GoC)", "CAD", "Bank of Canada", lastCols[0].Trim(),
                y2, "2Y", y2, y5, y10, y30, slope, null, slope.HasValue && slope.Value < 0, ptsOut);
        }
        catch (Exception ex)
        {
            warnings.Add($"Bank of Canada curve unavailable: {ex.Message}");
            return null;
        }
    }

    private async Task<List<SovereignYieldCurveRow>> FetchOecdSovereignCurvesAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var specs = new (string Code, string Name, string Ccy, string Fred10Y, string Fred3M)[]
        {
            ("GB", "United Kingdom (Gilt)", "GBP", "IRLTLT01GBM156N", "IR3TIB01GBM156N"),
            ("DE", "Germany (Bund)", "EUR", "IRLTLT01DEM156N", "IR3TIB01EZM156N"),
            ("FR", "France (OAT)", "EUR", "IRLTLT01FRM156N", "IR3TIB01EZM156N"),
            ("IT", "Italy (BTP)", "EUR", "IRLTLT01ITM156N", "IR3TIB01EZM156N"),
            ("AU", "Australia (ACGB)", "AUD", "IRLTLT01AUM156N", "IR3TIB01AUM156N"),
            ("CH", "Switzerland (Eidg.)", "CHF", "IRLTLT01CHM156N", "IR3TIB01CHM156N"),
        };

        using var sem = new SemaphoreSlim(4);
        var fetched = new ConcurrentDictionary<string, FredSpreadPoint?>();
        var allSeries = specs.SelectMany(s => new[] { s.Fred10Y, s.Fred3M }).Distinct().ToList();

        var tasks = allSeries.Select(async id =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var pts = await FetchFredSeriesAsync(id, ct);
                fetched[id] = pts.LastOrDefault();
            }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);

        var rows = new List<SovereignYieldCurveRow>();
        foreach (var s in specs)
        {
            var pt10 = fetched.GetValueOrDefault(s.Fred10Y);
            var pt3m = fetched.GetValueOrDefault(s.Fred3M);
            if (pt10 == null && pt3m == null)
            {
                warnings.Add($"OECD/FRED sovereign yields unavailable for {s.Code}");
                continue;
            }

            double? y10 = pt10 != null ? Math.Round(pt10.Value, 3) : null;
            double? y3m = pt3m != null ? Math.Round(pt3m.Value, 3) : null;
            double? slope = (y10.HasValue && y3m.HasValue) ? Math.Round((y10.Value - y3m.Value) * 100.0, 1) : null;
            var ptsOut = new List<SovereignCurvePoint>();
            if (y3m.HasValue) ptsOut.Add(new SovereignCurvePoint("3M", y3m.Value));
            if (y10.HasValue) ptsOut.Add(new SovereignCurvePoint("10Y", y10.Value));

            rows.Add(new SovereignYieldCurveRow(
                s.Code, s.Name, s.Ccy, "OECD / FRED", pt10?.Date ?? pt3m?.Date ?? "",
                y3m, "3M", null, null, y10, null, slope, null,
                slope.HasValue && slope.Value < 0, ptsOut));
        }
        return rows;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 3. LIVE SEC FORM 8-K MATERIAL EVENT WIRE
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<Sec8KEventWireResult> GetSec8KEventWireAsync(int limit = 60, string? itemFilter = null, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 10, 100);
        Sec8KEventWireResult wire;
        if (_sec8KCache.Data != null && _sec8KCache.Expires > DateTime.UtcNow)
        {
            wire = _sec8KCache.Data;
        }
        else
        {
            wire = await FetchSec8KWireLiveAsync(ct);
            if (wire.Events.Count > 0)
                _sec8KCache = (DateTime.UtcNow.AddMinutes(3), wire);
        }

        var filtered = wire.Events.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(itemFilter) && !itemFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            if (itemFilter.Equals("HIGH", StringComparison.OrdinalIgnoreCase))
                filtered = filtered.Where(e => e.Materiality == "HIGH");
            else
                filtered = filtered.Where(e => e.ItemCodes.Any(c => c.Equals(itemFilter.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        var list = filtered.Take(limit).ToList();
        return new Sec8KEventWireResult
        {
            UpdatedAt = wire.UpdatedAt,
            TotalCount = list.Count,
            HighMaterialityCount = list.Count(e => e.Materiality == "HIGH"),
            Warnings = wire.Warnings,
            Events = list,
        };
    }

    private async Task<Sec8KEventWireResult> FetchSec8KWireLiveAsync(CancellationToken ct)
    {
        var result = new Sec8KEventWireResult();
        await EnsureCikTickerMapAsync(ct);

        const string url = "https://www.sec.gov/cgi-bin/browse-edgar?action=getcurrent&type=8-K&company=&dateb=&owner=include&count=100&output=atom";
        string? xml = null;
        try
        {
            using var resp = await SecHttp.GetAsync(url, ct);
            if (resp.IsSuccessStatusCode)
                xml = await resp.Content.ReadAsStringAsync(ct);
            else
                result.Warnings.Add($"SEC EDGAR returned HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"SEC EDGAR direct request failed: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(xml))
            return result;

        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace atom = "http://www.w3.org/2005/Atom";
            var events = new List<Sec8KEventRow>();
            var seenAcc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in doc.Descendants(atom + "entry"))
            {
                var title = entry.Element(atom + "title")?.Value?.Trim() ?? "";
                if (!title.StartsWith("8-K", StringComparison.OrdinalIgnoreCase)) continue;

                var link = entry.Element(atom + "link")?.Attribute("href")?.Value?.Trim() ?? "";
                var updated = entry.Element(atom + "updated")?.Value?.Trim() ?? "";
                var summaryHtml = entry.Element(atom + "summary")?.Value ?? "";
                var cleanSummary = Regex.Replace(WebUtility.HtmlDecode(summaryHtml), "<[^>]+>", " ");
                cleanSummary = Regex.Replace(cleanSummary, @"\s+", " ").Trim();

                // Title shape: "8-K - ACME CORP (0001234567) (Filer)"
                var titleMatch = Regex.Match(title, @"^8-K(?:/A)?\s*-\s*(.+?)\s*\((\d{7,10})\)");
                string company = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : title;
                string cik = titleMatch.Success ? titleMatch.Groups[2].Value.PadLeft(10, '0') : "";

                var accMatch = Regex.Match(cleanSummary, @"AccNo:\s*([0-9-]+)");
                string acc = accMatch.Success ? accMatch.Groups[1].Value : link;
                if (!seenAcc.Add(acc)) continue;

                var filedMatch = Regex.Match(cleanSummary, @"Filed:\s*(\d{4}-\d{2}-\d{2})");
                string filedDate = filedMatch.Success ? filedMatch.Groups[1].Value : (updated.Length >= 10 ? updated[..10] : "");

                var itemMatches = Regex.Matches(cleanSummary, @"Item\s+(\d+\.\d{2})");
                var codes = itemMatches.Select(m => m.Groups[1].Value).Distinct().ToList();

                string primaryCat = "Corporate Filing";
                string materiality = "ROUTINE";
                foreach (var code in codes)
                {
                    if (Sec8KItemCatalog.TryGetValue(code, out var info))
                    {
                        if (info.Materiality == "HIGH")
                        {
                            primaryCat = info.Category;
                            materiality = "HIGH";
                            break;
                        }
                        if (info.Materiality == "MEDIUM" && materiality == "ROUTINE")
                        {
                            primaryCat = info.Category;
                            materiality = "MEDIUM";
                        }
                        else if (primaryCat == "Corporate Filing")
                        {
                            primaryCat = info.Category;
                        }
                    }
                }

                string ticker = !string.IsNullOrEmpty(cik) && CikToTicker.TryGetValue(cik, out var tk) ? tk : "—";

                events.Add(new Sec8KEventRow(
                    ticker, company, cik, acc, filedDate, updated,
                    codes, primaryCat, materiality,
                    cleanSummary.Length > 240 ? cleanSummary[..240] + "…" : cleanSummary,
                    link));
            }

            result.Events = events;
            result.TotalCount = events.Count;
            result.HighMaterialityCount = events.Count(e => e.Materiality == "HIGH");
            result.UpdatedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"SEC 8-K Atom XML parse error: {ex.Message}");
        }

        return result;
    }

    private async Task EnsureCikTickerMapAsync(CancellationToken ct)
    {
        if (CikToTicker.Count > 0 && _cikMapExpires > DateTime.UtcNow) return;
        await CikLock.WaitAsync(ct);
        try
        {
            if (CikToTicker.Count > 0 && _cikMapExpires > DateTime.UtcNow) return;
            using var resp = await SecHttp.GetAsync("https://www.sec.gov/files/company_tickers.json", ct);
            if (!resp.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.TryGetProperty("cik_str", out var cikEl) &&
                    prop.Value.TryGetProperty("ticker", out var tkEl))
                {
                    var cik = cikEl.ToString().PadLeft(10, '0');
                    var tk = tkEl.GetString()?.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(tk))
                        CikToTicker.TryAdd(cik, tk);
                }
            }
            _cikMapExpires = DateTime.UtcNow.AddHours(24);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SEC company_tickers.json lookup skipped");
        }
        finally
        {
            CikLock.Release();
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 4. MARKET SENTIMENT, FINANCIAL STRESS & FED NET LIQUIDITY
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<SentimentLiquidityBoard> GetSentimentLiquidityAsync(CancellationToken ct = default)
    {
        if (_liqCache.Data != null && _liqCache.Expires > DateTime.UtcNow)
            return _liqCache.Data;

        var board = new SentimentLiquidityBoard();
        var warnings = new ConcurrentBag<string>();

        var cnnTask = FetchCnnFearGreedAsync(ct);
        var walclTask = FetchFredSeriesAsync("WALCL", ct);        // Millions USD (weekly)
        var tgaFredTask = FetchFredSeriesAsync("WTREGEN", ct);    // Millions USD (weekly)
        var rrpTask = FetchFredSeriesAsync("RRPONTSYD", ct);      // Billions USD (daily)
        var stlfsiTask = FetchFredSeriesAsync("STLFSI4", ct);     // Stress index
        var nfciTask = FetchFredSeriesAsync("NFCI", ct);          // Chicago Fed NFCI
        var dtsTgaTask = FetchTreasuryDailyTgaAsync(ct);
        var etfTask = FetchEtfFlowProxiesAsync(warnings, ct);

        await Task.WhenAll(cnnTask, walclTask, tgaFredTask, rrpTask, stlfsiTask, nfciTask, dtsTgaTask, etfTask);

        board.EtfFlows = etfTask.Result;
        board.StlFinancialStress = stlfsiTask.Result.LastOrDefault()?.Value is double s ? Math.Round(s, 3) : null;
        board.ChicagoNfci = nfciTask.Result.LastOrDefault()?.Value is double n ? Math.Round(n, 3) : null;

        // Compute Fed Net Liquidity = WALCL - TGA - RRP
        var walcl = walclTask.Result;
        var tgaFred = tgaFredTask.Result;
        var rrp = rrpTask.Result;

        if (walcl.Count > 0)
        {
            var rrpByDate = rrp.ToDictionary(p => p.Date, p => p.Value);
            var tgaByDate = tgaFred.ToDictionary(p => p.Date, p => p.Value);
            double lastRrp = rrp.LastOrDefault()?.Value ?? 0.0;
            double lastTgaM = tgaFred.LastOrDefault()?.Value ?? 0.0;

            var hist = new List<LiquidityHistoryPoint>();
            foreach (var w in walcl.TakeLast(52))
            {
                // WALCL & WTREGEN are in millions; RRPONTSYD is in billions
                double wTril = w.Value / 1_000_000.0;
                double tgaB = (tgaByDate.TryGetValue(w.Date, out var tv) ? tv : lastTgaM) / 1_000.0;
                double rrpB = FindNearestPriorValue(rrp, w.Date, lastRrp);
                double netTril = wTril - (tgaB / 1_000.0) - (rrpB / 1_000.0);
                hist.Add(new LiquidityHistoryPoint(
                    w.Date,
                    Math.Round(netTril, 3),
                    Math.Round(wTril, 3),
                    Math.Round(tgaB, 1),
                    Math.Round(rrpB, 1)));
            }

            board.NetLiquidityHistory = hist;
            if (hist.Count > 0)
            {
                var latest = hist[^1];
                board.FedAssetsTrillions = latest.WalclTrillions;
                board.TreasuryTgaBillions = dtsTgaTask.Result.BalanceBillions ?? latest.TgaBillions;
                board.TreasuryTgaDate = dtsTgaTask.Result.Date ?? latest.Date;
                board.ReverseRepoBillions = rrp.LastOrDefault()?.Value is double rv ? Math.Round(rv, 1) : latest.RrpBillions;
                board.NetLiquidityTrillions = Math.Round(
                    latest.WalclTrillions - ((board.TreasuryTgaBillions ?? latest.TgaBillions) / 1000.0) - ((board.ReverseRepoBillions ?? latest.RrpBillions) / 1000.0),
                    3);

                if (hist.Count >= 5)
                {
                    double deltaB = (latest.NetLiquidityTrillions - hist[^5].NetLiquidityTrillions) * 1000.0;
                    board.NetLiquidity4WChangeBillions = Math.Round(deltaB, 1);
                    board.LiquidityRegime = deltaB switch
                    {
                        >= 75 => "EXPANDING (RISK-ON TAILWIND)",
                        <= -75 => "DRAINING (LIQUIDITY HEADWIND)",
                        _ => "STABLE / NEUTRAL",
                    };
                }
            }
        }
        else
        {
            warnings.Add("FRED Fed balance sheet (WALCL) temporarily unavailable");
        }

        // CNN Fear & Greed with transparent live market composite fallback if CNN blocks server IP
        if (cnnTask.Result != null)
        {
            var cnn = cnnTask.Result;
            board.FearGreedScore = cnn.Score;
            board.FearGreedRating = cnn.Rating;
            board.FearGreedSource = "CNN Fear & Greed (Live)";
            board.FearGreed1WAgo = cnn.OneWeekAgo;
            board.FearGreed1MAgo = cnn.OneMonthAgo;
            board.FearGreedComponents = cnn.Components;
        }
        else
        {
            var fallback = await BuildLiveMarketFearGreedCompositeAsync(ct);
            board.FearGreedScore = fallback.Score;
            board.FearGreedRating = fallback.Rating;
            board.FearGreedSource = "FeenQR Live Cross-Asset Composite (VIX/Credit/Momentum)";
            board.FearGreedComponents = fallback.Components;
            warnings.Add("CNN Fear & Greed endpoint unreachable; using live Yahoo VIX/Credit/Momentum composite");
        }

        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;
        _liqCache = (DateTime.UtcNow.AddMinutes(15), board);
        return board;
    }

    private sealed record CnnFgSnapshot(double Score, string Rating, double? OneWeekAgo, double? OneMonthAgo, List<FearGreedComponent> Components);

    private async Task<CnnFgSnapshot?> FetchCnnFearGreedAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://production.dataviz.cnn.io/index/fearandgreed/graphdata");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.cnn.com/markets/fear-and-greed");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await PublicHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("fear_and_greed", out var fg)) return null;

            double score = Math.Round(fg.GetProperty("score").GetDouble(), 1);
            string rating = fg.TryGetProperty("rating", out var rEl) ? (rEl.GetString() ?? ClassifyFg(score)).ToUpperInvariant() : ClassifyFg(score);
            double? w1 = fg.TryGetProperty("previous_1_week", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? Math.Round(wEl.GetDouble(), 1) : null;
            double? m1 = fg.TryGetProperty("previous_1_month", out var mEl) && mEl.ValueKind == JsonValueKind.Number ? Math.Round(mEl.GetDouble(), 1) : null;

            var comps = new List<FearGreedComponent>();
            var keys = new (string Key, string Label)[]
            {
                ("market_momentum_sp500", "S&P 500 Momentum"),
                ("stock_price_strength", "52W Price Strength"),
                ("stock_price_breadth", "Market Breadth"),
                ("put_call_options", "Put/Call Options"),
                ("market_volatility_vix", "VIX Volatility"),
                ("junk_bond_demand", "Junk Bond Demand"),
                ("safe_haven_demand", "Safe Haven Demand"),
            };
            foreach (var (key, label) in keys)
            {
                if (doc.RootElement.TryGetProperty(key, out var cEl) && cEl.TryGetProperty("score", out var sEl) && sEl.ValueKind == JsonValueKind.Number)
                {
                    var cs = Math.Round(sEl.GetDouble(), 1);
                    var cr = cEl.TryGetProperty("rating", out var crEl) ? (crEl.GetString() ?? ClassifyFg(cs)).ToUpperInvariant() : ClassifyFg(cs);
                    comps.Add(new FearGreedComponent(label, cs, cr));
                }
            }

            return new CnnFgSnapshot(score, rating, w1, m1, comps);
        }
        catch
        {
            return null;
        }
    }

    private async Task<CnnFgSnapshot> BuildLiveMarketFearGreedCompositeAsync(CancellationToken ct)
    {
        var comps = new List<FearGreedComponent>();
        try
        {
            var vixTask = _marketData.GetHistoricalDataAsync("^VIX", 120);
            var spyTask = _marketData.GetHistoricalDataAsync("SPY", 120);
            var hygTask = _marketData.GetHistoricalDataAsync("HYG", 120);
            var tltTask = _marketData.GetHistoricalDataAsync("TLT", 120);
            await Task.WhenAll(vixTask, spyTask, hygTask, tltTask);

            if (vixTask.Result?.Count > 0)
            {
                var vixBars = vixTask.Result.OrderBy(b => b.Timestamp).ToList();
                double vix = vixBars[^1].Close > 0 ? vixBars[^1].Close : vixBars[^1].Price;
                double vixScore = Math.Clamp(100.0 - ((vix - 11.0) / 29.0) * 100.0, 2, 98);
                comps.Add(new FearGreedComponent($"VIX ({vix:0.0})", Math.Round(vixScore, 1), ClassifyFg(vixScore)));
            }
            if (spyTask.Result?.Count >= 55)
            {
                var closes = spyTask.Result.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
                if (closes.Count >= 50)
                {
                    double sma50 = closes.TakeLast(50).Average();
                    double devPct = ((closes[^1] / sma50) - 1.0) * 100.0;
                    double momScore = Math.Clamp(50.0 + devPct * 8.0, 2, 98);
                    comps.Add(new FearGreedComponent("SPY vs 50D SMA", Math.Round(momScore, 1), ClassifyFg(momScore)));
                }
            }
            if (hygTask.Result?.Count >= 22 && tltTask.Result?.Count >= 22)
            {
                var hyg = hygTask.Result.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
                var tlt = tltTask.Result.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
                if (hyg.Count >= 22 && tlt.Count >= 22)
                {
                    var hygRet = (hyg[^1] / hyg[^22] - 1.0) * 100.0;
                    var tltRet = (tlt[^1] / tlt[^22] - 1.0) * 100.0;
                    double creditScore = Math.Clamp(50.0 + (hygRet - tltRet) * 7.0, 2, 98);
                    comps.Add(new FearGreedComponent("HYG vs TLT 1M", Math.Round(creditScore, 1), ClassifyFg(creditScore)));
                }
            }
        }
        catch { /* handled below */ }

        double avg = comps.Count > 0 ? Math.Round(comps.Average(c => c.Score), 1) : 50.0;
        return new CnnFgSnapshot(avg, ClassifyFg(avg), null, null, comps);
    }

    private static string ClassifyFg(double score) => score switch
    {
        <= 25 => "EXTREME FEAR",
        <= 44 => "FEAR",
        < 56 => "NEUTRAL",
        < 75 => "GREED",
        _ => "EXTREME GREED",
    };

    private async Task<(double? BalanceBillions, string? Date)> FetchTreasuryDailyTgaAsync(CancellationToken ct)
    {
        try
        {
            const string url = "https://api.fiscaldata.treasury.gov/services/api/fiscal_service/v1/accounting/dts/operating_cash_balance?sort=-record_date&page[size]=15";
            var text = await FetchTextAsync(url, ct);
            if (string.IsNullOrWhiteSpace(text)) return (null, null);

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return (null, null);

            foreach (var row in data.EnumerateArray())
            {
                var acct = GetJsonStr(row, "account_type");
                if (!acct.Contains("Treasury General Account", StringComparison.OrdinalIgnoreCase)) continue;
                var raw = GetJsonStr(row, "close_today_bal");
                if (string.IsNullOrWhiteSpace(raw) || raw == "null") raw = GetJsonStr(row, "open_today_bal");
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var millions))
                    return (Math.Round(millions / 1000.0, 1), GetJsonStr(row, "record_date"));
            }
            return (null, null);
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<List<EtfFlowProxyRow>> FetchEtfFlowProxiesAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        var specs = new (string Sym, string Name, string Group)[]
        {
            ("IBIT", "iShares Bitcoin Trust", "Spot BTC ETF"),
            ("FBTC", "Fidelity Wise Origin BTC", "Spot BTC ETF"),
            ("ARKB", "ARK 21Shares Bitcoin", "Spot BTC ETF"),
            ("SPY", "SPDR S&P 500", "US Equity"),
            ("QQQ", "Invesco Nasdaq 100", "US Equity"),
            ("HYG", "iShares High Yield Corp", "Credit"),
            ("TLT", "iShares 20+ Yr Treasury", "Rates"),
            ("GLD", "SPDR Gold Shares", "Commodities"),
            ("XLK", "Technology Select", "Sector"),
            ("XLF", "Financials Select", "Sector"),
            ("XLE", "Energy Select", "Sector"),
        };

        using var sem = new SemaphoreSlim(5);
        var rows = new ConcurrentBag<(int Idx, EtfFlowProxyRow Row)>();

        var tasks = specs.Select(async (s, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var rawBars = await _marketData.GetHistoricalDataAsync(s.Sym, 70);
                if (rawBars == null || rawBars.Count < 22) return;
                var bars = rawBars.OrderBy(b => b.Timestamp).ToList();

                var last = bars[^1];
                double lastPx = last.Close > 0 ? last.Close : last.Price;
                double px1 = bars[^2].Close > 0 ? bars[^2].Close : bars[^2].Price;
                double px5 = bars[^6].Close > 0 ? bars[^6].Close : bars[^6].Price;
                double px21 = bars[^22].Close > 0 ? bars[^22].Close : bars[^22].Price;

                double chg1 = px1 > 0 ? ((lastPx - px1) / px1) * 100.0 : 0;
                double chg5 = px5 > 0 ? ((lastPx - px5) / px5) * 100.0 : 0;
                double chg21 = px21 > 0 ? ((lastPx - px21) / px21) * 100.0 : 0;

                double avgVol20 = bars.TakeLast(21).Take(20).Average(b => (double)b.Volume);
                double rvol = avgVol20 > 0 ? last.Volume / avgVol20 : 1.0;
                double dollarVolM = (lastPx * last.Volume) / 1_000_000.0;

                string tone = (chg5, rvol) switch
                {
                    ( >= 1.5, >= 1.15) => "INFLOW ACCEL",
                    ( >= 0.5, _) => "ACCUMULATION",
                    ( <= -1.5, >= 1.15) => "OUTFLOW SURGE",
                    ( <= -0.5, _) => "DISTRIBUTION",
                    _ => "BALANCED",
                };

                rows.Add((idx, new EtfFlowProxyRow(
                    s.Sym, s.Name, s.Group,
                    Math.Round(lastPx, 2),
                    Math.Round(chg1, 2),
                    Math.Round(chg5, 2),
                    Math.Round(chg21, 2),
                    Math.Round(dollarVolM, 1),
                    Math.Round(rvol, 2),
                    tone)));
            }
            catch
            {
                warnings.Add($"ETF flow proxy skipped for {s.Sym}");
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);
        return rows.OrderBy(r => r.Idx).Select(r => r.Row).ToList();
    }

    // ── Shared Helpers ────────────────────────────────────────────────────────

    private static async Task<List<JsonElement>> FetchJsonArrayAsync(string url, List<string> warnings, string label, CancellationToken ct)
    {
        try
        {
            var text = await FetchTextAsync(url, ct);
            if (string.IsNullOrWhiteSpace(text))
            {
                warnings.Add($"{label}: empty response");
                return new List<JsonElement>();
            }
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new List<JsonElement>();
            return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch (Exception ex)
        {
            warnings.Add($"{label} unavailable: {ex.Message}");
            return new List<JsonElement>();
        }
    }

    private static async Task<string?> FetchTextAsync(string url, CancellationToken ct)
    {
        using var resp = await PublicHttp.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<List<FredSpreadPoint>> FetchFredSeriesAsync(string seriesId, CancellationToken ct)
    {
        if (FredCache.TryGetValue(seriesId, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Pts;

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
        catch
        {
            csv = null;
        }

        if (string.IsNullOrWhiteSpace(csv))
        {
            try { csv = await FetchTextAsync(url, ct); }
            catch { csv = null; }
        }

        var pts = new List<FredSpreadPoint>();
        if (!string.IsNullOrWhiteSpace(csv))
        {
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Trim().Split(',');
                if (parts.Length < 2) continue;
                if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    pts.Add(new FredSpreadPoint(parts[0], val));
            }
        }

        if (pts.Count > 0)
            FredCache[seriesId] = (DateTime.UtcNow.AddHours(2), pts);

        return pts;
    }

    private static double FindNearestPriorValue(List<FredSpreadPoint> sortedAsc, string date, double fallback)
    {
        if (sortedAsc.Count == 0) return fallback;
        double best = sortedAsc[0].Value;
        for (int i = sortedAsc.Count - 1; i >= 0; i--)
        {
            if (string.CompareOrdinal(sortedAsc[i].Date, date) <= 0)
                return sortedAsc[i].Value;
        }
        return best;
    }

    private static string GetJsonStr(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.ToString();
    }

    private static long GetJsonLong(JsonElement el, string prop)
    {
        var s = GetJsonStr(el, prop).Replace(",", "").Trim();
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return (long)Math.Round(d);
        return 0;
    }

    private static string NormalizeDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        return s.Length >= 10 ? s[..10] : s;
    }

    private static string[] SplitCsvLine(string line)
    {
        var list = new List<string>();
        bool inQuotes = false;
        var cur = new System.Text.StringBuilder();
        foreach (char ch in line)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (ch == ',' && !inQuotes)
            {
                list.Add(cur.ToString());
                cur.Clear();
            }
            else
            {
                cur.Append(ch);
            }
        }
        list.Add(cur.ToString());
        return list.ToArray();
    }
}
