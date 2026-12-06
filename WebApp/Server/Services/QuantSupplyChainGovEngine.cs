using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuantResearchAgent.Services;

namespace Server.Services;

// ── Maritime Chokepoints & Energy-Shock Models ───────────────────────────────

public sealed record ChokepointStatusRow(
    string Id,
    string Name,
    double Lat,
    double Lon,
    double OilFlowMbd,
    string AsOfDate,
    double Transits7dAvg,
    double Transits30dAvg,
    double AnomalyPct,
    double Tanker7dAvg,
    double Container7dAvg,
    string Status,
    string AffectedTickers);

public sealed record EnergyShippingBetaRow(
    string Symbol,
    string Name,
    string Group,
    double Price,
    double Change1dPct,
    double Change5dPct,
    double Change21dPct,
    double ShockSensitivity);

public sealed class MaritimeChokepointsBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int DisruptedCount { get; set; }
    public int StressedCount { get; set; }
    public double GlobalOilFlowAtRiskMbd { get; set; }
    public string EnergyShockRegime { get; set; } = "NORMAL";
    public List<ChokepointStatusRow> Chokepoints { get; set; } = new();
    public List<EnergyShippingBetaRow> EnergyBenchmarks { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── Physical Commodities, FAO Food & Gold Intelligence ───────────────────────

public sealed record FaoFoodMonthPoint(
    string Month,
    double FoodIndex,
    double Meat,
    double Dairy,
    double Cereals,
    double Oils,
    double Sugar);

public sealed record PhysicalRatioRow(
    string Name,
    double Value,
    string Signal,
    string Interpretation);

public sealed record CommoditySpotRow(
    string Symbol,
    string Name,
    string Group,
    double Price,
    double Change1dPct,
    double Change21dPct,
    double Change63dPct);

public sealed class CommoditiesGoldBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public FaoFoodMonthPoint? LatestFao { get; set; }
    public double? FaoYoYPct { get; set; }
    public List<FaoFoodMonthPoint> FaoHistory { get; set; } = new();
    public double? RealYield10YPct { get; set; }
    public double? UsCommercialCrudeMbbl { get; set; }
    public double? UsSprCrudeMbbl { get; set; }
    public List<PhysicalRatioRow> MacroRatios { get; set; } = new();
    public List<CommoditySpotRow> Benchmarks { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

// ── USASpending Federal Contracts & Treasury Fiscal / Tariffs ────────────────

public sealed record FederalAwardRow(
    string AwardId,
    string RecipientName,
    string MatchedTicker,
    string Agency,
    double AwardAmountMillions,
    string StartDate,
    string Description);

public sealed record FiscalDebtPoint(string Date, double TotalDebtTrillions);

public sealed record CustomsTariffMonthRow(string Date, double MonthlyBillions, double FytdBillions);

public sealed class GovFiscalBoard
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public double? TotalPublicDebtTrillions { get; set; }
    public string? DebtAsOfDate { get; set; }
    public double? Debt30dChangeBillions { get; set; }
    public double? LatestMonthlyTariffsBillions { get; set; }
    public double? FytdTariffsBillions { get; set; }
    public string? LatestTariffMonth { get; set; }
    public double TotalTopAwardsBillions { get; set; }
    public List<FiscalDebtPoint> DebtHistory { get; set; } = new();
    public List<CustomsTariffMonthRow> TariffHistory { get; set; } = new();
    public List<FederalAwardRow> TopAwards { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Live Supply Chain, Maritime Chokepoints (IMF PortWatch), FAO Food Price Index,
/// Physical Gold/Commodity Ratios, USASpending Federal Contracts & US Treasury
/// Debt/Tariffs Fiscal Engine.
/// </summary>
public sealed class QuantSupplyChainGovEngine
{
    private readonly MarketDataService _marketData;
    private readonly ILogger<QuantSupplyChainGovEngine> _logger;

    private static readonly HttpClient PublicHttp = CreateClient();

    private static (DateTime Expires, MaritimeChokepointsBoard? Data) _chokeCache;
    private static (DateTime Expires, CommoditiesGoldBoard? Data) _commodCache;
    private static (DateTime Expires, GovFiscalBoard? Data) _govCache;

    public QuantSupplyChainGovEngine(
        MarketDataService marketData,
        ILogger<QuantSupplyChainGovEngine> logger)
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
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(22) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FeenQR-Research/1.0 (research@feenqr.local)");
        return client;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 1. MARITIME CHOKEPOINTS (IMF PORTWATCH) + ENERGY-SHOCK BETA MODEL
    // ══════════════════════════════════════════════════════════════════════════

    private sealed record ChokepointSpec(string Id, string PortName, double Lat, double Lon, double OilFlowMbd, string AffectedTickers);

    private static readonly ChokepointSpec[] Chokepoints =
    [
        new("hormuz_strait", "Strait of Hormuz", 26.56, 56.25, 20.5, "BZ=F, CL=F, FRO, STNG, XLE"),
        new("malacca_strait", "Malacca Strait", 2.50, 101.50, 23.7, "BZ=F, ZIM, FXI, EWJ"),
        new("suez", "Suez Canal", 30.45, 32.35, 8.8, "ZIM, BOAT, BZ=F, NG=F"),
        new("bab_el_mandeb", "Bab el-Mandeb Strait", 12.58, 43.33, 8.6, "ZIM, FRO, STNG, BZ=F"),
        new("panama", "Panama Canal", 9.08, -79.68, 2.1, "BOAT, ZIM, NG=F, ZC=F"),
        new("bosphorus", "Bosporus Strait", 41.12, 29.05, 3.4, "ZW=F, BZ=F, TUR"),
        new("taiwan_strait", "Taiwan Strait", 24.50, 119.50, 0.8, "TSM, NVDA, EWT, SMH"),
        new("cape_of_good_hope", "Cape of Good Hope", -34.35, 18.49, 6.0, "ZIM, FRO, STNG"),
    ];

    public async Task<MaritimeChokepointsBoard> GetMaritimeChokepointsAsync(CancellationToken ct = default)
    {
        if (_chokeCache.Data != null && _chokeCache.Expires > DateTime.UtcNow)
            return _chokeCache.Data;

        var board = new MaritimeChokepointsBoard();
        var warnings = new ConcurrentBag<string>();

        var portTask = FetchPortWatchChokepointsAsync(warnings, ct);
        var benchTask = FetchEnergyShippingBenchmarksAsync(ct);
        await Task.WhenAll(portTask, benchTask);

        board.Chokepoints = portTask.Result;
        board.EnergyBenchmarks = benchTask.Result;
        board.DisruptedCount = board.Chokepoints.Count(c => c.Status == "DISRUPTED");
        board.StressedCount = board.Chokepoints.Count(c => c.Status == "STRESSED");
        board.GlobalOilFlowAtRiskMbd = Math.Round(
            board.Chokepoints.Where(c => c.Status is "DISRUPTED" or "STRESSED").Sum(c => c.OilFlowMbd), 1);

        var brent = board.EnergyBenchmarks.FirstOrDefault(b => b.Symbol == "BZ=F");
        board.EnergyShockRegime = (board.DisruptedCount, brent?.Change21dPct ?? 0) switch
        {
            ( >= 2, _) or (_, >= 12.0) => "HIGH ENERGY SHOCK RISK",
            ( >= 1, _) or (_, >= 6.0) => "ELEVATED TRANSIT STRESS",
            _ => "NORMAL FLOW REGIME",
        };
        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        if (board.Chokepoints.Count > 0 || board.EnergyBenchmarks.Count > 0)
            _chokeCache = (DateTime.UtcNow.AddHours(3), board);

        return board;
    }

    private async Task<List<ChokepointStatusRow>> FetchPortWatchChokepointsAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        const string baseUrl = "https://services9.arcgis.com/weJ1QsnbMYJlCHdG/arcgis/rest/services/Daily_Chokepoints_Data/FeatureServer/0/query";
        var since = DateTime.UtcNow.AddDays(-45).ToString("yyyy-MM-dd");
        var rows = new ConcurrentBag<(int Idx, ChokepointStatusRow Row)>();

        using var sem = new SemaphoreSlim(4);
        var tasks = Chokepoints.Select(async (cp, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var where = $"portname='{cp.PortName.Replace("'", "''")}' AND date >= DATE '{since}'";
                var url = $"{baseUrl}?where={Uri.EscapeDataString(where)}&outFields=date,n_total,n_tanker,n_container&orderByFields=date%20DESC&resultRecordCount=40&f=json";
                using var resp = await PublicHttp.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    warnings.Add($"IMF PortWatch {cp.PortName} HTTP {(int)resp.StatusCode}");
                    return;
                }

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("features", out var feats) || feats.ValueKind != JsonValueKind.Array || feats.GetArrayLength() == 0)
                    return;

                var daily = new List<(string Date, double Total, double Tanker, double Container)>();
                foreach (var f in feats.EnumerateArray())
                {
                    if (!f.TryGetProperty("attributes", out var attr)) continue;
                    double total = GetJsonDouble(attr, "n_total");
                    double tanker = GetJsonDouble(attr, "n_tanker");
                    double cont = GetJsonDouble(attr, "n_container");
                    string dateStr = ParseArcGisDate(attr);
                    if (total > 0)
                        daily.Add((dateStr, total, tanker, cont));
                }

                if (daily.Count < 3) return;
                var latest7 = daily.Take(Math.Min(7, daily.Count)).ToList();
                var base30 = daily.Take(Math.Min(30, daily.Count)).ToList();

                double avg7 = latest7.Average(d => d.Total);
                double avg30 = base30.Average(d => d.Total);
                double anomaly = avg30 > 0 ? ((avg7 - avg30) / avg30) * 100.0 : 0;
                double tanker7 = latest7.Average(d => d.Tanker);
                double cont7 = latest7.Average(d => d.Container);

                string status = anomaly switch
                {
                    <= -20.0 => "DISRUPTED",
                    <= -10.0 => "STRESSED",
                    >= 18.0 => "REROUTE SURGE",
                    _ => "NORMAL",
                };

                rows.Add((idx, new ChokepointStatusRow(
                    cp.Id, cp.PortName, cp.Lat, cp.Lon, cp.OilFlowMbd,
                    latest7[0].Date,
                    Math.Round(avg7, 1),
                    Math.Round(avg30, 1),
                    Math.Round(anomaly, 1),
                    Math.Round(tanker7, 1),
                    Math.Round(cont7, 1),
                    status,
                    cp.AffectedTickers)));
            }
            catch (Exception ex)
            {
                warnings.Add($"IMF PortWatch {cp.PortName}: {ex.Message}");
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);
        return rows.OrderBy(r => r.Idx).Select(r => r.Row).ToList();
    }

    private async Task<List<EnergyShippingBetaRow>> FetchEnergyShippingBenchmarksAsync(CancellationToken ct)
    {
        var specs = new (string Sym, string Name, string Group, double Beta)[]
        {
            ("BZ=F", "Brent Crude Futures", "Crude Oil", 1.00),
            ("CL=F", "WTI Crude Futures", "Crude Oil", 0.92),
            ("NG=F", "Henry Hub Natural Gas", "LNG / Gas", 0.75),
            ("FRO", "Frontline Tankers", "Crude Tankers", 1.35),
            ("STNG", "Scorpio Tankers", "Product Tankers", 1.25),
            ("ZIM", "ZIM Integrated Shipping", "Container", 1.60),
            ("XLE", "Energy Select SPDR", "Energy Equities", 0.70),
        };

        using var sem = new SemaphoreSlim(5);
        var outRows = new ConcurrentBag<(int Idx, EnergyShippingBetaRow Row)>();

        var tasks = specs.Select(async (s, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var raw = await _marketData.GetHistoricalDataAsync(s.Sym, 40);
                if (raw == null || raw.Count < 22) return;
                var prices = raw.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
                if (prices.Count < 22) return;

                double last = prices[^1];
                double chg1 = ((last / prices[^2]) - 1.0) * 100.0;
                double chg5 = ((last / prices[^6]) - 1.0) * 100.0;
                double chg21 = ((last / prices[^22]) - 1.0) * 100.0;

                outRows.Add((idx, new EnergyShippingBetaRow(
                    s.Sym, s.Name, s.Group,
                    Math.Round(last, 2),
                    Math.Round(chg1, 2),
                    Math.Round(chg5, 2),
                    Math.Round(chg21, 2),
                    s.Beta)));
            }
            catch { /* skip failed quote */ }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);
        return outRows.OrderBy(r => r.Idx).Select(r => r.Row).ToList();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 2. PHYSICAL COMMODITIES, FAO GLOBAL FOOD INDEX & GOLD INTELLIGENCE
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<CommoditiesGoldBoard> GetCommoditiesGoldIntelAsync(CancellationToken ct = default)
    {
        if (_commodCache.Data != null && _commodCache.Expires > DateTime.UtcNow)
            return _commodCache.Data;

        var board = new CommoditiesGoldBoard();
        var warnings = new ConcurrentBag<string>();

        var faoTask = FetchFaoFoodIndexAsync(warnings, ct);
        var spotsTask = FetchCommoditySpotsAsync(ct);
        var real10Task = FetchFredLatestAsync("DFII10", ct);
        var crudeInvTask = FetchFredLatestAsync("WCESTUS1", ct); // Thousand barrels
        var sprTask = FetchFredLatestAsync("WCSSTUS1", ct);      // Thousand barrels

        await Task.WhenAll(faoTask, spotsTask, real10Task, crudeInvTask, sprTask);

        board.FaoHistory = faoTask.Result;
        if (board.FaoHistory.Count > 0)
        {
            board.LatestFao = board.FaoHistory[^1];
            if (board.FaoHistory.Count >= 13)
            {
                double prevYear = board.FaoHistory[^13].FoodIndex;
                if (prevYear > 0)
                    board.FaoYoYPct = Math.Round(((board.LatestFao.FoodIndex / prevYear) - 1.0) * 100.0, 2);
            }
        }

        board.Benchmarks = spotsTask.Result;
        board.RealYield10YPct = real10Task.Result.HasValue ? Math.Round(real10Task.Result.Value, 2) : null;
        board.UsCommercialCrudeMbbl = crudeInvTask.Result.HasValue ? Math.Round(crudeInvTask.Result.Value / 1000.0, 1) : null;
        board.UsSprCrudeMbbl = sprTask.Result.HasValue ? Math.Round(sprTask.Result.Value / 1000.0, 1) : null;

        // Compute Physical Macro Ratios
        double? gold = board.Benchmarks.FirstOrDefault(b => b.Symbol == "GC=F")?.Price;
        double? silver = board.Benchmarks.FirstOrDefault(b => b.Symbol == "SI=F")?.Price;
        double? copper = board.Benchmarks.FirstOrDefault(b => b.Symbol == "HG=F")?.Price;
        double? wti = board.Benchmarks.FirstOrDefault(b => b.Symbol == "CL=F")?.Price;

        if (gold.HasValue && silver.HasValue && silver.Value > 0)
        {
            double gsr = Math.Round(gold.Value / silver.Value, 1);
            board.MacroRatios.Add(new PhysicalRatioRow(
                "Gold / Silver Ratio", gsr,
                gsr >= 85 ? "DEFENSIVE / SILVER CHEAP" : gsr <= 65 ? "INDUSTRIAL REFLATION" : "BALANCED",
                "High (>85) signals defensive hoarding or undervalued silver; low (<65) signals reflation."));
        }
        if (gold.HasValue && wti.HasValue && wti.Value > 0)
        {
            double gor = Math.Round(gold.Value / wti.Value, 1);
            board.MacroRatios.Add(new PhysicalRatioRow(
                "Gold / WTI Oil Ratio", gor,
                gor >= 35 ? "CRUDE CHEAP VS GOLD" : gor <= 18 ? "ENERGY TIGHTNESS" : "NORMAL",
                "Barrels of WTI crude per ounce of gold; spikes >35 historically precede energy mean-reversion."));
        }
        if (copper.HasValue && gold.HasValue && gold.Value > 0)
        {
            double cgr = Math.Round((copper.Value / gold.Value) * 1000.0, 2);
            board.MacroRatios.Add(new PhysicalRatioRow(
                "Copper / Gold ×1000", cgr,
                cgr >= 1.7 ? "PRO-CYCLICAL GROWTH" : cgr <= 1.3 ? "GROWTH SCARE / SAFE HAVEN" : "NEUTRAL",
                "Classic Dr. Copper vs Safe-Haven Gold global growth & yields leading indicator."));
        }
        if (gold.HasValue && board.RealYield10YPct.HasValue)
        {
            board.MacroRatios.Add(new PhysicalRatioRow(
                "10Y TIPS Real Yield", board.RealYield10YPct.Value,
                board.RealYield10YPct.Value >= 1.8 ? "HIGH REAL RATE (CB GOLD BID)" : "GOLD TAILWIND",
                "Gold advancing despite positive real yields indicates central-bank & sovereign de-dollarization demand."));
        }

        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;
        if (board.FaoHistory.Count > 0 || board.Benchmarks.Count > 0)
            _commodCache = (DateTime.UtcNow.AddHours(2), board);

        return board;
    }

    private async Task<List<FaoFoodMonthPoint>> FetchFaoFoodIndexAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        const string url = "https://www.fao.org/media/docs/worldfoodsituationlibraries/wfs-library/food_price_indices_data.csv";
        var list = new List<FaoFoodMonthPoint>();
        try
        {
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warnings.Add($"FAO Food Index HTTP {(int)resp.StatusCode}");
                return list;
            }
            var csv = (await resp.Content.ReadAsStringAsync(ct)).TrimStart('\uFEFF');
            foreach (var raw in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Regex.IsMatch(raw, @"^\d{4}-\d{2},")) continue;
                var cols = raw.Split(',');
                if (cols.Length < 7) continue;
                if (!double.TryParse(cols[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ffpi)) continue;
                double P(int i) => double.TryParse(cols[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Math.Round(v, 1) : 0;
                list.Add(new FaoFoodMonthPoint(cols[0].Trim(), Math.Round(ffpi, 1), P(2), P(3), P(4), P(5), P(6)));
            }
            return list.TakeLast(24).ToList();
        }
        catch (Exception ex)
        {
            warnings.Add($"FAO Food Price Index unavailable: {ex.Message}");
            return list;
        }
    }

    private async Task<List<CommoditySpotRow>> FetchCommoditySpotsAsync(CancellationToken ct)
    {
        var specs = new (string Sym, string Name, string Group)[]
        {
            ("GC=F", "Gold Futures", "Precious Metals"),
            ("SI=F", "Silver Futures", "Precious Metals"),
            ("HG=F", "Copper Futures", "Industrial Metals"),
            ("CL=F", "WTI Crude Oil", "Energy"),
            ("BZ=F", "Brent Crude Oil", "Energy"),
            ("NG=F", "Natural Gas", "Energy"),
            ("ZW=F", "CBOT Wheat", "Agriculture"),
            ("ZC=F", "CBOT Corn", "Agriculture"),
            ("ZS=F", "CBOT Soybeans", "Agriculture"),
        };

        using var sem = new SemaphoreSlim(5);
        var rows = new ConcurrentBag<(int Idx, CommoditySpotRow Row)>();

        var tasks = specs.Select(async (s, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var raw = await _marketData.GetHistoricalDataAsync(s.Sym, 100);
                if (raw == null || raw.Count < 22) return;
                var prices = raw.OrderBy(b => b.Timestamp).Select(b => b.Close > 0 ? b.Close : b.Price).Where(p => p > 0).ToList();
                if (prices.Count < 22) return;

                double last = prices[^1];
                double Pct(int back) => prices.Count > back ? ((last / prices[^(back + 1)]) - 1.0) * 100.0 : 0;
                rows.Add((idx, new CommoditySpotRow(
                    s.Sym, s.Name, s.Group,
                    Math.Round(last, last < 10 ? 3 : 2),
                    Math.Round(Pct(1), 2),
                    Math.Round(Pct(21), 2),
                    Math.Round(Pct(63), 2))));
            }
            catch { /* skip failed quote */ }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);
        return rows.OrderBy(r => r.Idx).Select(r => r.Row).ToList();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 3. USASPENDING FEDERAL CONTRACTS + TREASURY DEBT & CUSTOMS/TARIFF REVENUE
    // ══════════════════════════════════════════════════════════════════════════

    private static readonly (string Keyword, string Ticker)[] ContractorTickers =
    [
        ("LOCKHEED MARTIN", "LMT"),
        ("RAYTHEON", "RTX"),
        ("RTX CORPORATION", "RTX"),
        ("NORTHROP GRUMMAN", "NOC"),
        ("GENERAL DYNAMICS", "GD"),
        ("BOEING", "BA"),
        ("L3HARRIS", "LHX"),
        ("HUNTINGTON INGALLS", "HII"),
        ("LEIDOS", "LDOS"),
        ("BOOZ ALLEN", "BAH"),
        ("SAIC", "SAIC"),
        ("PALANTIR", "PLTR"),
        ("MICROSOFT", "MSFT"),
        ("AMAZON", "AMZN"),
        ("GOOGLE", "GOOGL"),
        ("ORACLE", "ORCL"),
        ("IBM", "IBM"),
        ("GENERAL ELECTRIC", "GE"),
        ("HONEYWELL", "HON"),
        ("PFIZER", "PFE"),
        ("MERCK", "MRK"),
        ("MCKESSON", "MCK"),
        ("CATERPILLAR", "CAT"),
        ("SPACE EXPLORATION", "SPACEX"),
        ("ANDURIL", "ANDURIL"),
    ];

    public async Task<GovFiscalBoard> GetGovContractsFiscalAsync(CancellationToken ct = default)
    {
        if (_govCache.Data != null && _govCache.Expires > DateTime.UtcNow)
            return _govCache.Data;

        var board = new GovFiscalBoard();
        var warnings = new ConcurrentBag<string>();

        var awardsTask = FetchUsaSpendingAwardsAsync(warnings, ct);
        var debtTask = FetchTreasuryDebtAsync(warnings, ct);
        var tariffsTask = FetchTreasuryTariffsAsync(warnings, ct);

        await Task.WhenAll(awardsTask, debtTask, tariffsTask);

        board.TopAwards = awardsTask.Result;
        board.TotalTopAwardsBillions = Math.Round(board.TopAwards.Sum(a => a.AwardAmountMillions) / 1000.0, 2);

        board.DebtHistory = debtTask.Result;
        if (board.DebtHistory.Count > 0)
        {
            var latest = board.DebtHistory[^1];
            board.TotalPublicDebtTrillions = latest.TotalDebtTrillions;
            board.DebtAsOfDate = latest.Date;
            if (board.DebtHistory.Count >= 20)
                board.Debt30dChangeBillions = Math.Round((latest.TotalDebtTrillions - board.DebtHistory[0].TotalDebtTrillions) * 1000.0, 1);
        }

        board.TariffHistory = tariffsTask.Result;
        if (board.TariffHistory.Count > 0)
        {
            var latestT = board.TariffHistory[^1];
            board.LatestMonthlyTariffsBillions = latestT.MonthlyBillions;
            board.FytdTariffsBillions = latestT.FytdBillions;
            board.LatestTariffMonth = latestT.Date;
        }

        board.Warnings = warnings.ToList();
        board.UpdatedAt = DateTime.UtcNow;

        if (board.TopAwards.Count > 0 || board.DebtHistory.Count > 0)
            _govCache = (DateTime.UtcNow.AddHours(4), board);

        return board;
    }

    private async Task<List<FederalAwardRow>> FetchUsaSpendingAwardsAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        const string url = "https://api.usaspending.gov/api/v2/search/spending_by_award/";
        var startDate = DateTime.UtcNow.AddDays(-90).ToString("yyyy-MM-dd");
        var endDate = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var payload = new
        {
            fields = new[] { "Award ID", "Recipient Name", "Award Amount", "Awarding Agency", "Start Date", "Description" },
            filters = new
            {
                award_type_codes = new[] { "A", "B", "C", "D" },
                time_period = new[] { new { start_date = startDate, end_date = endDate } },
            },
            page = 1,
            limit = 30,
            sort = "Award Amount",
            order = "desc",
        };

        var list = new List<FederalAwardRow>();
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await PublicHttp.PostAsync(url, content, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warnings.Add($"USASpending.gov HTTP {(int)resp.StatusCode}");
                return list;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("results", out var res) || res.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var r in res.EnumerateArray())
            {
                var recip = GetJsonStr(r, "Recipient Name");
                double amt = GetJsonDouble(r, "Award Amount");
                if (string.IsNullOrWhiteSpace(recip) || amt <= 0) continue;

                string ticker = MatchContractorTicker(recip);
                var desc = GetJsonStr(r, "Description");
                if (desc.Length > 130) desc = desc[..130] + "…";

                list.Add(new FederalAwardRow(
                    GetJsonStr(r, "Award ID"),
                    recip,
                    ticker,
                    GetJsonStr(r, "Awarding Agency"),
                    Math.Round(amt / 1_000_000.0, 2),
                    GetJsonStr(r, "Start Date"),
                    desc));
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"USASpending.gov unavailable: {ex.Message}");
        }
        return list;
    }

    private static string MatchContractorTicker(string recipient)
    {
        var upper = recipient.ToUpperInvariant();
        foreach (var (kw, tk) in ContractorTickers)
        {
            if (upper.Contains(kw, StringComparison.Ordinal))
                return tk;
        }
        return "—";
    }

    private async Task<List<FiscalDebtPoint>> FetchTreasuryDebtAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        const string url = "https://api.fiscaldata.treasury.gov/services/api/fiscal_service/v2/accounting/od/debt_to_penny?sort=-record_date&page[size]=30";
        var list = new List<FiscalDebtPoint>();
        try
        {
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warnings.Add($"Treasury Debt-to-Penny HTTP {(int)resp.StatusCode}");
                return list;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var row in data.EnumerateArray())
            {
                var dt = GetJsonStr(row, "record_date");
                var rawDebt = GetJsonStr(row, "tot_pub_debt_out_amt");
                if (double.TryParse(rawDebt, NumberStyles.Float, CultureInfo.InvariantCulture, out var dollars))
                    list.Add(new FiscalDebtPoint(dt, Math.Round(dollars / 1_000_000_000_000.0, 4)));
            }
            list.Reverse();
        }
        catch (Exception ex)
        {
            warnings.Add($"Treasury Debt API unavailable: {ex.Message}");
        }
        return list;
    }

    private async Task<List<CustomsTariffMonthRow>> FetchTreasuryTariffsAsync(ConcurrentBag<string> warnings, CancellationToken ct)
    {
        const string url = "https://api.fiscaldata.treasury.gov/services/api/fiscal_service/v1/accounting/mts/mts_table_4?filter=classification_desc:eq:Customs%20Duties&sort=-record_date&page[size]=14";
        var list = new List<CustomsTariffMonthRow>();
        try
        {
            using var resp = await PublicHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warnings.Add($"Treasury MTS Tariffs HTTP {(int)resp.StatusCode}");
                return list;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var row in data.EnumerateArray())
            {
                var dt = GetJsonStr(row, "record_date");
                double monthly = ParseDouble(GetJsonStr(row, "current_month_net_rcpt_amt")) / 1_000_000_000.0;
                double fytd = ParseDouble(GetJsonStr(row, "current_fytd_net_rcpt_amt")) / 1_000_000_000.0;
                if (monthly > 0 || fytd > 0)
                    list.Add(new CustomsTariffMonthRow(dt, Math.Round(monthly, 2), Math.Round(fytd, 2)));
            }
            list.Reverse();
        }
        catch (Exception ex)
        {
            warnings.Add($"Treasury Customs/Tariffs API unavailable: {ex.Message}");
        }
        return list;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task<double?> FetchFredLatestAsync(string seriesId, CancellationToken ct)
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

        if (string.IsNullOrWhiteSpace(csv)) return null;
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 1; i--)
        {
            var parts = lines[i].Trim().Split(',');
            if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                return val;
        }
        return null;
    }

    private static string ParseArcGisDate(JsonElement attr)
    {
        if (!attr.TryGetProperty("date", out var dEl)) return "";
        if (dEl.ValueKind == JsonValueKind.Number && dEl.TryGetInt64(out var ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd");
        var s = dEl.ToString();
        return s.Length >= 10 ? s[..10] : s;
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
        return ParseDouble(v.GetString());
    }

    private static double ParseDouble(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
