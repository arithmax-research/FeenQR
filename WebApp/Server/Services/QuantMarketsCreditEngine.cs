using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed record FredSpreadPoint(string Date, double Value);

public sealed record CreditRateItem(
    string SeriesId,
    string Name,
    string Category,
    string Unit,
    double? Latest,
    string? LatestDate,
    double? Change1M,
    double? Change1Y,
    double? Percentile5Y,
    List<FredSpreadPoint> History);

public sealed class CreditRatesBoard
{
    public string CreditRegime { get; set; } = "NORMAL";
    public string CurveRegime { get; set; } = "NORMAL";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<CreditRateItem> Indicators { get; set; } = new();
    public List<FredSpreadPoint> YieldCurve { get; set; } = new();
}

public sealed class BondYasRequest
{
    public double FaceValue { get; set; } = 1000;
    public double CouponRatePct { get; set; } = 5.0;
    public double YearsToMaturity { get; set; } = 10.0;
    public double YieldToMaturityPct { get; set; } = 4.5;
    public int PaymentsPerYear { get; set; } = 2;
    public double? MarketPrice { get; set; } // Optional: if supplied, solve YTM from MarketPrice
}

public sealed record BondShockRow(int ShockBps, double NewYieldPct, double ExactPrice, double PriceChangePct, double DollarPnl);

public sealed class BondYasResult
{
    public double CleanPrice { get; set; }
    public double PricePctOfPar { get; set; }
    public double YieldToMaturityPct { get; set; }
    public double CurrentYieldPct { get; set; }
    public double MacaulayDuration { get; set; }
    public double ModifiedDuration { get; set; }
    public double Convexity { get; set; }
    public double Dv01Per1000 { get; set; }
    public List<BondShockRow> Shocks { get; set; } = new();
}

public sealed record SecInsiderFiling(
    string Form,
    string FilingDate,
    string ReportDate,
    string AccessionNumber,
    string Description,
    string Url);

public sealed record XbrlAnnualRow(
    int FiscalYear,
    double? RevenueBillions,
    double? GrossProfitBillions,
    double? OperatingIncomeBillions,
    double? NetIncomeBillions,
    double? RdExpenseBillions,
    double? DilutedSharesMillions);

public sealed class SecIntelResult
{
    public string Symbol { get; set; } = string.Empty;
    public string Cik { get; set; } = string.Empty;
    public string EntityName { get; set; } = string.Empty;
    public string SicDescription { get; set; } = string.Empty;
    public int Form4Count90d { get; set; }
    public int Form144Count90d { get; set; }
    public int Activist13DGCount { get; set; }
    public List<SecInsiderFiling> InsiderFilings { get; set; } = new();
    public List<XbrlAnnualRow> XbrlFinancials { get; set; } = new();
}

public sealed record EtfHoldingRow(string Symbol, string Name, double WeightPct);
public sealed record EtfSectorRow(string Sector, double WeightPct);

public sealed class EtfHoldingsResult
{
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public double Price { get; set; }
    public double? NetAssetsBillions { get; set; }
    public double? ExpenseRatioPct { get; set; }
    public double? YieldPct { get; set; }
    public double? Beta3Y { get; set; }
    public double? PeRatio { get; set; }
    public double StockWeightPct { get; set; }
    public double BondWeightPct { get; set; }
    public double CashWeightPct { get; set; }
    public List<EtfHoldingRow> TopHoldings { get; set; } = new();
    public List<EtfSectorRow> SectorWeightings { get; set; } = new();
}

public sealed record FuturesBoardRow(
    string Symbol,
    string Name,
    string Group,
    double LastPrice,
    double Change1dPct,
    double Change5dPct,
    double Change21dPct,
    double Change63dPct,
    double Range52wPct,
    double AnnVolPct);

public sealed class FuturesBoardResult
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<FuturesBoardRow> Contracts { get; set; } = new();
}

public sealed record DefiChainRow(string Name, string TokenSymbol, double TvlBillions);
public sealed record StablecoinRow(string Symbol, string Name, double MarketCapBillions, double Price, double Change7dPct);

public sealed class CryptoDefiResult
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double TotalDefiTvlBillions { get; set; }
    public double TotalStablecoinCapBillions { get; set; }
    public List<DefiChainRow> TopChains { get; set; } = new();
    public List<StablecoinRow> TopStablecoins { get; set; } = new();
}

public sealed class QuantMarketsCreditEngine
{
    private readonly YFinanceApiService _yahoo;
    private readonly MarketDataService _marketData;
    private readonly ILogger<QuantMarketsCreditEngine> _logger;

    private static readonly HttpClient SecClient = CreateHttpClient("FeenQR-Research/1.0 (contact@feenqr.local)", timeoutSeconds: 45);
    private static readonly HttpClient PublicClient = CreateHttpClient("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36", timeoutSeconds: 20);

    private static readonly ConcurrentDictionary<string, (DateTime Expires, List<FredSpreadPoint> Pts)> FredCache = new();
    private static readonly ConcurrentDictionary<string, (DateTime Expires, SecIntelResult Data)> SecIntelCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> TickerToCikCache = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _cikMapExpires = DateTime.MinValue;
    private static readonly SemaphoreSlim CikLock = new(1, 1);

    private static (DateTime Expires, CreditRatesBoard? Data) _creditCache;
    private static (DateTime Expires, FuturesBoardResult? Data) _futuresCache;
    private static (DateTime Expires, CryptoDefiResult? Data) _defiCache;

    public QuantMarketsCreditEngine(
        YFinanceApiService yahoo,
        MarketDataService marketData,
        ILogger<QuantMarketsCreditEngine> logger)
    {
        _yahoo = yahoo;
        _marketData = marketData;
        _logger = logger;
    }

    private static HttpClient CreateHttpClient(string ua, int timeoutSeconds = 20)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        return client;
    }

    // ── 1. Credit Spreads, Sovereign Rates & US Treasury Par Curve ───────────
    public async Task<CreditRatesBoard> GetCreditAndRatesAsync(CancellationToken ct = default)
    {
        if (_creditCache.Data != null && _creditCache.Expires > DateTime.UtcNow)
            return _creditCache.Data;

        var indicatorDefs = new (string Id, string Name, string Cat, string Unit)[]
        {
            ("BAMLC0A0CM", "US Investment Grade Corporate OAS", "Credit Spread", "%"),
            ("BAMLH0A0HYM2", "US High Yield Corporate OAS", "Credit Spread", "%"),
            ("BAMLH0A3HYC", "US CCC & Lower Distressed OAS", "Credit Spread", "%"),
            ("T10Y2Y", "US 2s10s Treasury Spread", "Curve", "%"),
            ("T10Y3M", "US 3m10y Recession Spread", "Curve", "%"),
            ("SOFR", "SOFR Overnight Rate", "Money Market", "%"),
            ("DFF", "Effective Federal Funds Rate", "Money Market", "%"),
            ("DFII10", "10Y TIPS Real Yield", "Rates", "%"),
            ("T10YIE", "10Y Breakeven Inflation", "Inflation", "%"),
        };

        var curveDefs = new (string Id, string Tenor)[]
        {
            ("DGS1MO", "1M"), ("DGS3MO", "3M"), ("DGS6MO", "6M"), ("DGS1", "1Y"),
            ("DGS2", "2Y"), ("DGS5", "5Y"), ("DGS10", "10Y"), ("DGS30", "30Y"),
        };

        var allIds = indicatorDefs.Select(x => x.Id).Concat(curveDefs.Select(x => x.Id)).Distinct().ToList();
        using var sem = new SemaphoreSlim(6);
        var fetched = new ConcurrentDictionary<string, List<FredSpreadPoint>>();

        var tasks = allIds.Select(async id =>
        {
            await sem.WaitAsync(ct);
            try { fetched[id] = await FetchFredSeriesViaCurlAsync(id, ct); }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);

        var items = new List<CreditRateItem>();
        foreach (var (id, name, cat, unit) in indicatorDefs)
        {
            var pts = fetched.GetValueOrDefault(id) ?? new List<FredSpreadPoint>();
            var latest = pts.Count > 0 ? pts[^1] : null;
            var pt1M = pts.Count > 22 ? pts[^23] : pts.FirstOrDefault();
            var pt1Y = pts.Count > 252 ? pts[^253] : pts.FirstOrDefault();
            double? pctl = null;
            if (latest != null && pts.Count >= 20)
            {
                var recent5y = pts.TakeLast(1260).Select(p => p.Value).ToList();
                pctl = Math.Round((recent5y.Count(v => v <= latest.Value) * 100.0) / recent5y.Count, 1);
            }

            items.Add(new CreditRateItem(
                id, name, cat, unit,
                latest?.Value,
                latest?.Date,
                latest != null && pt1M != null ? Math.Round(latest.Value - pt1M.Value, 3) : null,
                latest != null && pt1Y != null ? Math.Round(latest.Value - pt1Y.Value, 3) : null,
                pctl,
                Downsample(pts.TakeLast(504).ToList(), 120)));
        }

        var yieldCurve = new List<FredSpreadPoint>();
        foreach (var (id, tenor) in curveDefs)
        {
            var pts = fetched.GetValueOrDefault(id);
            if (pts != null && pts.Count > 0)
                yieldCurve.Add(new FredSpreadPoint(tenor, pts[^1].Value));
        }

        var hy = items.FirstOrDefault(x => x.SeriesId == "BAMLH0A0HYM2")?.Latest;
        string creditRegime = hy switch
        {
            >= 6.0 => "STRESSED / DISTRESS",
            >= 4.5 => "WIDENING / CAUTION",
            <= 3.2 => "TIGHT / RISK-ON",
            _ => "NORMAL",
        };
        var s210 = items.FirstOrDefault(x => x.SeriesId == "T10Y2Y")?.Latest;
        string curveRegime = s210 switch
        {
            < 0 => "INVERTED (RECESSION WATCH)",
            < 0.25 => "FLAT",
            _ => "NORMAL / STEEP",
        };

        var board = new CreditRatesBoard
        {
            CreditRegime = creditRegime,
            CurveRegime = curveRegime,
            Indicators = items,
            YieldCurve = yieldCurve,
            UpdatedAt = DateTime.UtcNow,
        };
        _creditCache = (DateTime.UtcNow.AddHours(2), board);
        return board;
    }

    // ── 2. Bond Yield, Duration, Convexity & DV01 Calculator (YAS) ───────────
    public BondYasResult ComputeBondYas(BondYasRequest req)
    {
        double face = req.FaceValue > 0 ? req.FaceValue : 1000.0;
        double couponRate = Math.Max(0, req.CouponRatePct) / 100.0;
        double years = Math.Clamp(req.YearsToMaturity, 0.25, 50.0);
        int freq = Math.Clamp(req.PaymentsPerYear, 1, 4);

        double ytm = Math.Clamp(req.YieldToMaturityPct, -2.0, 40.0) / 100.0;
        if (req.MarketPrice.HasValue && req.MarketPrice.Value > 0)
        {
            ytm = SolveBondYtm(face, couponRate, years, freq, req.MarketPrice.Value);
        }

        var (price, macDur, modDur, conv) = PriceAndSensitivity(face, couponRate, years, freq, ytm);
        double currentYield = price > 0 ? (face * couponRate / price) * 100.0 : 0;
        double dv01 = (price * modDur * 0.0001) * (1000.0 / face);

        var shocks = new List<BondShockRow>();
        foreach (int bps in new[] { -200, -100, -50, -25, 25, 50, 100, 200 })
        {
            double ny = Math.Max(-0.01, ytm + (bps / 10_000.0));
            var (np, _, _, _) = PriceAndSensitivity(face, couponRate, years, freq, ny);
            shocks.Add(new BondShockRow(
                bps,
                Math.Round(ny * 100.0, 2),
                Math.Round(np, 2),
                Math.Round(((np / price) - 1.0) * 100.0, 2),
                Math.Round(np - price, 2)));
        }

        return new BondYasResult
        {
            CleanPrice = Math.Round(price, 2),
            PricePctOfPar = Math.Round((price / face) * 100.0, 3),
            YieldToMaturityPct = Math.Round(ytm * 100.0, 3),
            CurrentYieldPct = Math.Round(currentYield, 3),
            MacaulayDuration = Math.Round(macDur, 3),
            ModifiedDuration = Math.Round(modDur, 3),
            Convexity = Math.Round(conv, 2),
            Dv01Per1000 = Math.Round(dv01, 4),
            Shocks = shocks,
        };
    }

    private static (double Price, double MacDur, double ModDur, double Convexity) PriceAndSensitivity(
        double face, double couponRate, double years, int freq, double ytm)
    {
        int n = Math.Max(1, (int)Math.Round(years * freq));
        double c = face * couponRate / freq;
        double r = ytm / freq;

        double pv = 0, weightedT = 0, convSum = 0;
        for (int k = 1; k <= n; k++)
        {
            double cf = k == n ? (c + face) : c;
            double df = Math.Pow(1.0 + r, -k);
            double pvk = cf * df;
            pv += pvk;
            weightedT += (k / (double)freq) * pvk;
            convSum += pvk * k * (k + 1);
        }

        double macDur = pv > 0 ? weightedT / pv : 0;
        double modDur = macDur / (1.0 + r);
        double conv = pv > 0 ? convSum / (pv * Math.Pow(1.0 + r, 2) * freq * freq) : 0;
        return (pv, macDur, modDur, conv);
    }

    private static double SolveBondYtm(double face, double couponRate, double years, int freq, double targetPrice)
    {
        double lo = -0.02, hi = 0.40;
        for (int i = 0; i < 60; i++)
        {
            double mid = 0.5 * (lo + hi);
            var (px, _, _, _) = PriceAndSensitivity(face, couponRate, years, freq, mid);
            if (px > targetPrice) lo = mid; else hi = mid;
        }
        return 0.5 * (lo + hi);
    }

    // ── 3. SEC EDGAR Intelligence (Form 4 Insiders + Official XBRL Facts) ────
    public async Task<SecIntelResult> GetSecIntelligenceAsync(string symbol, CancellationToken ct = default)
    {
        var sym = (symbol ?? "NVDA").Trim().ToUpperInvariant();
        if (SecIntelCache.TryGetValue(sym, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Data;

        var cik = await ResolveCikAsync(sym, ct);
        if (string.IsNullOrEmpty(cik))
            throw new InvalidOperationException($"Could not resolve SEC EDGAR CIK for ticker '{sym}'.");

        var subUrl = $"https://data.sec.gov/submissions/CIK{cik}.json";
        var factsUrl = $"https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json";

        var subTask = FetchJsonSafeAsync(SecClient, subUrl, ct);
        var factsTask = FetchJsonSafeAsync(SecClient, factsUrl, ct);
        await Task.WhenAll(subTask, factsTask);

        using var subDoc = await subTask;
        using var factsDoc = await factsTask;
        if (subDoc == null)
            throw new InvalidOperationException($"SEC EDGAR submissions unavailable for {sym} (CIK {cik}).");

        var root = subDoc.RootElement;
        var entityName = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? sym : sym;
        var sicDesc = root.TryGetProperty("sicDescription", out var sicEl) ? sicEl.GetString() ?? "" : "";

        var insiderFilings = new List<SecInsiderFiling>();
        int f4_90d = 0, f144_90d = 0, f13_count = 0;
        var cutoff90 = DateTime.UtcNow.AddDays(-90);
        var cikNoZero = long.Parse(cik).ToString();

        if (root.TryGetProperty("filings", out var fEl) && fEl.TryGetProperty("recent", out var rec))
        {
            rec.TryGetProperty("form", out var forms);
            rec.TryGetProperty("filingDate", out var fDates);
            rec.TryGetProperty("reportDate", out var rDates);
            rec.TryGetProperty("accessionNumber", out var accs);
            rec.TryGetProperty("primaryDocument", out var docs);
            rec.TryGetProperty("primaryDocDescription", out var descs);

            int len = forms.ValueKind == JsonValueKind.Array ? forms.GetArrayLength() : 0;
            for (int i = 0; i < len && insiderFilings.Count < 35; i++)
            {
                var form = forms[i].GetString() ?? "";
                bool isInsider = form is "4" or "4/A" or "144" or "144/A" or "SC 13D" or "SC 13D/A" or "SC 13G" or "SC 13G/A" or "3" or "5";
                if (!isInsider) continue;

                var fDateStr = i < fDates.GetArrayLength() ? fDates[i].GetString() ?? "" : "";
                var rDateStr = i < rDates.GetArrayLength() ? rDates[i].GetString() ?? "" : "";
                var acc = i < accs.GetArrayLength() ? accs[i].GetString() ?? "" : "";
                var docName = i < docs.GetArrayLength() ? docs[i].GetString() ?? "" : "";
                var desc = i < descs.GetArrayLength() ? descs[i].GetString() ?? "" : "";

                if (DateTime.TryParse(fDateStr, out var dt) && dt >= cutoff90)
                {
                    if (form.StartsWith("4")) f4_90d++;
                    else if (form.StartsWith("144")) f144_90d++;
                }
                if (form.StartsWith("SC 13")) f13_count++;

                var cleanAcc = acc.Replace("-", "");
                var cleanDoc = docName.Contains('/') ? docName[(docName.LastIndexOf('/') + 1)..] : docName;
                var url = $"https://www.sec.gov/Archives/edgar/data/{cikNoZero}/{cleanAcc}/{cleanDoc}";
                insiderFilings.Add(new SecInsiderFiling(form, fDateStr, rDateStr, acc, string.IsNullOrWhiteSpace(desc) ? $"SEC Form {form}" : desc, url));
            }
        }

        // Parse official 5-year GAAP XBRL annual metrics
        var xbrlRows = new List<XbrlAnnualRow>();
        if (factsDoc != null && factsDoc.RootElement.TryGetProperty("facts", out var factsRoot) && factsRoot.TryGetProperty("us-gaap", out var gaap))
        {
            var rev = ExtractXbrlAnnual(gaap, "Revenues", "RevenueFromContractWithCustomerExcludingAssessedTax", "SalesRevenueNet");
            var gp = ExtractXbrlAnnual(gaap, "GrossProfit");
            var opInc = ExtractXbrlAnnual(gaap, "OperatingIncomeLoss");
            var ni = ExtractXbrlAnnual(gaap, "NetIncomeLoss");
            var rd = ExtractXbrlAnnual(gaap, "ResearchAndDevelopmentExpense");
            var sh = ExtractXbrlAnnual(gaap, "WeightedAverageNumberOfDilutedSharesOutstanding", "CommonStockSharesOutstanding");

            var years = rev.Keys.Union(ni.Keys).Union(opInc.Keys).OrderByDescending(y => y).Take(6).OrderBy(y => y).ToList();
            foreach (var yr in years)
            {
                xbrlRows.Add(new XbrlAnnualRow(
                    yr,
                    rev.TryGetValue(yr, out var r) ? Math.Round(r / 1e9, 2) : null,
                    gp.TryGetValue(yr, out var g) ? Math.Round(g / 1e9, 2) : null,
                    opInc.TryGetValue(yr, out var o) ? Math.Round(o / 1e9, 2) : null,
                    ni.TryGetValue(yr, out var n) ? Math.Round(n / 1e9, 2) : null,
                    rd.TryGetValue(yr, out var d) ? Math.Round(d / 1e9, 2) : null,
                    sh.TryGetValue(yr, out var s) ? Math.Round(s / 1e6, 1) : null));
            }
        }

        var res = new SecIntelResult
        {
            Symbol = sym,
            Cik = cik,
            EntityName = entityName,
            SicDescription = sicDesc,
            Form4Count90d = f4_90d,
            Form144Count90d = f144_90d,
            Activist13DGCount = f13_count,
            InsiderFilings = insiderFilings,
            XbrlFinancials = xbrlRows,
        };
        SecIntelCache[sym] = (DateTime.UtcNow.AddMinutes(15), res);
        return res;
    }

    // ── 4. ETF Constituents & Sector Exposure (MEMB) ─────────────────────────
    public async Task<EtfHoldingsResult> GetEtfHoldingsAsync(string symbol, CancellationToken ct = default)
    {
        var sym = (symbol ?? "SPY").Trim().ToUpperInvariant();
        using var doc = await _yahoo.FetchQuoteSummaryAsync(sym, "topHoldings,fundProfile,summaryDetail,price,defaultKeyStatistics", ct);
        if (doc == null ||
            !doc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
            !qs.TryGetProperty("result", out var results) ||
            results.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"Could not fetch ETF holdings for {sym}.");
        }

        var root = results[0];
        root.TryGetProperty("price", out var priceEl);
        root.TryGetProperty("summaryDetail", out var sumEl);
        root.TryGetProperty("fundProfile", out var profEl);
        root.TryGetProperty("topHoldings", out var thEl);
        root.TryGetProperty("defaultKeyStatistics", out var statsEl);

        var holdings = new List<EtfHoldingRow>();
        if (thEl.ValueKind == JsonValueKind.Object && thEl.TryGetProperty("holdings", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hArr.EnumerateArray())
            {
                var hSym = h.TryGetProperty("symbol", out var hs) ? hs.GetString() ?? "" : "";
                var hName = h.TryGetProperty("holdingName", out var hn) ? hn.GetString() ?? hSym : hSym;
                var w = (Raw(h, "holdingPercent") ?? 0) * 100.0;
                holdings.Add(new EtfHoldingRow(hSym, hName, Math.Round(w, 2)));
            }
        }

        var sectors = new List<EtfSectorRow>();
        if (thEl.ValueKind == JsonValueKind.Object && thEl.TryGetProperty("sectorWeightings", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var sObj in sArr.EnumerateArray())
            {
                if (sObj.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in sObj.EnumerateObject())
                {
                    var val = (Raw(sObj, prop.Name) ?? 0) * 100.0;
                    if (val > 0.01)
                        sectors.Add(new EtfSectorRow(prop.Name.Replace('_', ' '), Math.Round(val, 2)));
                }
            }
        }

        double? expenseRatio = null;
        if (profEl.ValueKind == JsonValueKind.Object && profEl.TryGetProperty("feesExpensesInvestment", out var feeEl))
            expenseRatio = Raw(feeEl, "annualReportExpenseRatio") is double er ? Math.Round(er * 100.0, 2) : null;

        double? peRatio = null;
        if (thEl.ValueKind == JsonValueKind.Object && thEl.TryGetProperty("equityHoldings", out var eqEl))
            peRatio = Raw(eqEl, "priceToEarnings") is double pe ? Math.Round(pe, 2) : null;

        return new EtfHoldingsResult
        {
            Symbol = sym,
            Name = Str(priceEl, "longName") ?? Str(priceEl, "shortName") ?? sym,
            Category = Str(profEl, "categoryName") ?? "ETF",
            Price = Math.Round(Raw(priceEl, "regularMarketPrice") ?? 0, 2),
            NetAssetsBillions = Raw(sumEl, "totalAssets") is double ta ? Math.Round(ta / 1e9, 2) : null,
            ExpenseRatioPct = expenseRatio,
            YieldPct = Raw(sumEl, "yield") is double yld ? Math.Round(yld * 100.0, 2) : null,
            Beta3Y = Raw(statsEl, "beta3Year") is double b ? Math.Round(b, 2) : null,
            PeRatio = peRatio,
            StockWeightPct = Math.Round((Raw(thEl, "stockPosition") ?? 0) * 100.0, 1),
            BondWeightPct = Math.Round((Raw(thEl, "bondPosition") ?? 0) * 100.0, 1),
            CashWeightPct = Math.Round((Raw(thEl, "cashPosition") ?? 0) * 100.0, 1),
            TopHoldings = holdings,
            SectorWeightings = sectors.OrderByDescending(s => s.WeightPct).ToList(),
        };
    }

    // ── 5. Global Futures & Commodities Board ────────────────────────────────
    public async Task<FuturesBoardResult> GetFuturesBoardAsync(CancellationToken ct = default)
    {
        if (_futuresCache.Data != null && _futuresCache.Expires > DateTime.UtcNow)
            return _futuresCache.Data;

        var specs = new (string Sym, string Name, string Group)[]
        {
            ("ES=F", "S&P 500 E-Mini", "Equities"),
            ("NQ=F", "Nasdaq 100 E-Mini", "Equities"),
            ("YM=F", "Dow Jones Mini", "Equities"),
            ("RTY=F", "Russell 2000 Mini", "Equities"),
            ("ZN=F", "10Y US T-Note", "Rates & FX"),
            ("ZB=F", "30Y US T-Bond", "Rates & FX"),
            ("DX-Y.NYB", "US Dollar Index (DXY)", "Rates & FX"),
            ("6E=F", "Euro FX", "Rates & FX"),
            ("6J=F", "Japanese Yen", "Rates & FX"),
            ("CL=F", "WTI Crude Oil", "Energy & Metals"),
            ("BZ=F", "Brent Crude Oil", "Energy & Metals"),
            ("NG=F", "Henry Hub Nat Gas", "Energy & Metals"),
            ("GC=F", "COMEX Gold", "Energy & Metals"),
            ("SI=F", "COMEX Silver", "Energy & Metals"),
            ("HG=F", "COMEX Copper", "Energy & Metals"),
            ("ZC=F", "CBOT Corn", "Agriculture"),
            ("ZW=F", "CBOT Wheat", "Agriculture"),
            ("ZS=F", "CBOT Soybeans", "Agriculture"),
        };

        using var sem = new SemaphoreSlim(6);
        var rows = new ConcurrentBag<FuturesBoardRow>();

        var tasks = specs.Select(async spec =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var bars = await _marketData.GetHistoricalDataAsync(spec.Sym, 260);
                if (bars == null || bars.Count < 10) return;
                var prices = bars.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToArray();
                if (prices.Length < 10) return;

                double last = prices[^1];
                double Pct(int back) => prices.Length > back ? ((last / prices[^(back + 1)]) - 1.0) * 100.0 : 0;
                double lo52 = prices.Min(), hi52 = prices.Max();
                double rangePos = hi52 > lo52 ? ((last - lo52) / (hi52 - lo52)) * 100.0 : 50.0;

                var rets = new List<double>();
                for (int i = Math.Max(1, prices.Length - 63); i < prices.Length; i++)
                    rets.Add((prices[i] / prices[i - 1]) - 1.0);
                double mean = rets.Average();
                double vol = Math.Sqrt(rets.Average(r => Math.Pow(r - mean, 2))) * Math.Sqrt(252.0) * 100.0;

                rows.Add(new FuturesBoardRow(
                    spec.Sym, spec.Name, spec.Group,
                    Math.Round(last, last < 10 ? 4 : 2),
                    Math.Round(Pct(1), 2),
                    Math.Round(Pct(5), 2),
                    Math.Round(Pct(21), 2),
                    Math.Round(Pct(63), 2),
                    Math.Round(rangePos, 1),
                    Math.Round(vol, 1)));
            }
            catch { /* skip failed contract */ }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);

        var orderMap = specs.Select((s, i) => (s.Sym, i)).ToDictionary(x => x.Sym, x => x.i);
        var result = new FuturesBoardResult
        {
            UpdatedAt = DateTime.UtcNow,
            Contracts = rows.OrderBy(r => orderMap.GetValueOrDefault(r.Symbol, 999)).ToList(),
        };
        _futuresCache = (DateTime.UtcNow.AddMinutes(5), result);
        return result;
    }

    // ── 6. Crypto DeFi TVL & Stablecoin Liquidity (DeFiLlama Free API) ───────
    public async Task<CryptoDefiResult> GetCryptoDefiAsync(CancellationToken ct = default)
    {
        if (_defiCache.Data != null && _defiCache.Expires > DateTime.UtcNow)
            return _defiCache.Data;

        var chainsTask = FetchJsonSafeAsync(PublicClient, "https://api.llama.fi/v2/chains", ct);
        var stablesTask = FetchJsonSafeAsync(PublicClient, "https://stablecoins.llama.fi/stablecoins?includePrices=true", ct);
        await Task.WhenAll(chainsTask, stablesTask);

        using var chainsDoc = await chainsTask;
        using var stablesDoc = await stablesTask;

        var chains = new List<DefiChainRow>();
        double totalTvl = 0;
        if (chainsDoc != null && chainsDoc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in chainsDoc.RootElement.EnumerateArray())
            {
                double tvl = c.TryGetProperty("tvl", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetDouble() : 0;
                if (tvl <= 0) continue;
                totalTvl += tvl;
                var name = c.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var sym = c.TryGetProperty("tokenSymbol", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
                chains.Add(new DefiChainRow(name, sym, Math.Round(tvl / 1e9, 2)));
            }
        }

        var stables = new List<StablecoinRow>();
        double totalStables = 0;
        if (stablesDoc != null && stablesDoc.RootElement.TryGetProperty("peggedAssets", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in pArr.EnumerateArray())
            {
                double cap = 0, capPrevWeek = 0;
                if (s.TryGetProperty("circulating", out var circ) && circ.TryGetProperty("peggedUSD", out var usd) && usd.ValueKind == JsonValueKind.Number)
                    cap = usd.GetDouble();
                if (s.TryGetProperty("circulatingPrevWeek", out var prevW) && prevW.TryGetProperty("peggedUSD", out var pUsd) && pUsd.ValueKind == JsonValueKind.Number)
                    capPrevWeek = pUsd.GetDouble();
                if (cap <= 1e7) continue;
                totalStables += cap;
                var sym = s.TryGetProperty("symbol", out var sEl) ? sEl.GetString() ?? "" : "";
                var name = s.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                double px = s.TryGetProperty("price", out var pxEl) && pxEl.ValueKind == JsonValueKind.Number ? pxEl.GetDouble() : 1.0;
                double ch7d = capPrevWeek > 0 ? ((cap / capPrevWeek) - 1.0) * 100.0 : 0;
                stables.Add(new StablecoinRow(sym, name, Math.Round(cap / 1e9, 2), Math.Round(px, 4), Math.Round(ch7d, 2)));
            }
        }

        var result = new CryptoDefiResult
        {
            UpdatedAt = DateTime.UtcNow,
            TotalDefiTvlBillions = Math.Round(totalTvl / 1e9, 2),
            TotalStablecoinCapBillions = Math.Round(totalStables / 1e9, 2),
            TopChains = chains.OrderByDescending(c => c.TvlBillions).Take(12).ToList(),
            TopStablecoins = stables.OrderByDescending(s => s.MarketCapBillions).Take(10).ToList(),
        };
        _defiCache = (DateTime.UtcNow.AddMinutes(15), result);
        return result;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────
    private async Task<List<FredSpreadPoint>> FetchFredSeriesViaCurlAsync(string seriesId, CancellationToken ct)
    {
        if (FredCache.TryGetValue(seriesId, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Pts;

        try
        {
            var url = $"https://fred.stlouisfed.org/graph/fredgraph.csv?id={Uri.EscapeDataString(seriesId)}";
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "curl",
                    Arguments = $"-fsSL --max-time 15 \"{url}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            proc.Start();
            var csv = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var pts = new List<FredSpreadPoint>();
            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(csv))
            {
                foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
                {
                    var parts = line.Trim().Split(',');
                    if (parts.Length < 2 || parts[1] == ".") continue;
                    if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                        pts.Add(new FredSpreadPoint(parts[0], Math.Round(val, 4)));
                }
            }
            if (pts.Count > 0) FredCache[seriesId] = (DateTime.UtcNow.AddHours(6), pts);
            return pts;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FRED curl failed for {Series}", seriesId);
            return new List<FredSpreadPoint>();
        }
    }

    private async Task<string?> ResolveCikAsync(string symbol, CancellationToken ct)
    {
        if (TickerToCikCache.TryGetValue(symbol, out var cached) && _cikMapExpires > DateTime.UtcNow)
            return cached;

        await CikLock.WaitAsync(ct);
        try
        {
            if (TickerToCikCache.Count == 0 || _cikMapExpires <= DateTime.UtcNow)
            {
                using var doc = await FetchJsonSafeAsync(SecClient, "https://www.sec.gov/files/company_tickers.json", ct);
                if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var obj = prop.Value;
                        var ticker = obj.TryGetProperty("ticker", out var tEl) ? tEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(ticker) && obj.TryGetProperty("cik_str", out var cEl))
                        {
                            var cikNum = cEl.ValueKind == JsonValueKind.Number ? cEl.GetInt64().ToString() : cEl.GetString() ?? "";
                            if (!string.IsNullOrWhiteSpace(cikNum))
                                TickerToCikCache[ticker.ToUpperInvariant()] = cikNum.PadLeft(10, '0');
                        }
                    }
                    _cikMapExpires = DateTime.UtcNow.AddHours(24);
                }
            }
            return TickerToCikCache.GetValueOrDefault(symbol);
        }
        finally { CikLock.Release(); }
    }

    private static Dictionary<int, double> ExtractXbrlAnnual(JsonElement gaap, params string[] tagNames)
    {
        var map = new Dictionary<int, double>();
        foreach (var tag in tagNames)
        {
            if (!gaap.TryGetProperty(tag, out var tagEl) || !tagEl.TryGetProperty("units", out var units)) continue;
            JsonElement arr = default;
            if (!units.TryGetProperty("USD", out arr) && !units.TryGetProperty("shares", out arr)) continue;
            if (arr.ValueKind != JsonValueKind.Array) continue;

            foreach (var item in arr.EnumerateArray())
            {
                var form = item.TryGetProperty("form", out var fEl) ? fEl.GetString() : "";
                var fp = item.TryGetProperty("fp", out var fpEl) ? fpEl.GetString() : "";
                if (form != "10-K" || fp != "FY") continue;
                if (!item.TryGetProperty("fy", out var fyEl) || fyEl.ValueKind != JsonValueKind.Number) continue;
                if (!item.TryGetProperty("val", out var vEl) || vEl.ValueKind != JsonValueKind.Number) continue;
                int fy = fyEl.GetInt32();
                if (fy < 2015 || fy > 2030) continue;
                map[fy] = vEl.GetDouble();
            }
            if (map.Count > 0) break;
        }
        return map;
    }

    private async Task<JsonDocument?> FetchJsonSafeAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("HTTP JSON fetch timed out or canceled for {Url}", url);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("HTTP JSON fetch failed for {Url}: {Message}", url, ex.Message);
            return null;
        }
    }

    private static List<T> Downsample<T>(List<T> items, int max)
    {
        if (items.Count <= max) return items;
        var res = new List<T>(max);
        double step = (double)(items.Count - 1) / (max - 1);
        for (int i = 0; i < max; i++) res.Add(items[(int)Math.Round(i * step)]);
        return res;
    }

    private static double? Raw(JsonElement parent, string prop)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var direct)) return direct;
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var rVal))
            return rVal;
        return null;
    }

    private static string? Str(JsonElement parent, string prop) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
