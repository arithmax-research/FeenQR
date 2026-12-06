using System.Collections.Concurrent;
using System.Text.Json;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed class DcfWorkbenchRequest
{
    public string Symbol { get; set; } = "NVDA";
    public double? FcfGrowthPct { get; set; }        // User override for Year 1-5 FCF CAGR (%)
    public double? WaccPct { get; set; }             // User override for WACC (%)
    public double? TerminalGrowthPct { get; set; }   // Default 2.5%
    public double? ExitEvEbitdaMultiple { get; set; }// Optional override for Exit Multiple TV
    public double? EquityRiskPremiumPct { get; set; }// Default 5.0%
    public double? MarginOfSafetyPct { get; set; }   // Default 15%
    public bool UseSbcAdjustedFcf { get; set; } = false;
}

public sealed record DcfYearProjection(
    int Year,
    double GrowthRatePct,
    double ProjectedFcfBillions,
    double DiscountFactor,
    double PresentValueBillions);

public sealed record DcfScenarioRow(
    string Scenario,
    double FcfGrowthPct,
    double WaccPct,
    double TerminalGrowthPct,
    double FairValueGordon,
    double FairValueExitMultiple,
    double BlendedFairValue,
    double UpsidePct);

public sealed record SensitivityGrid(
    List<double> WaccStepsPct,
    List<double> TerminalGrowthStepsPct,
    List<List<double>> FairValues);

public sealed record FootballFieldBar(
    string Label,
    double Low,
    double Mid,
    double High,
    string Source);

public sealed record PiotroskiCheck(
    string Name,
    string Category,
    bool Passed,
    string Detail);

public sealed class AccountingForensics
{
    public int PiotroskiScore { get; set; }
    public int PiotroskiMax { get; set; } = 9;
    public string PiotroskiRating { get; set; } = string.Empty;
    public List<PiotroskiCheck> PiotroskiChecks { get; set; } = new();

    public double? AltmanZScore { get; set; }
    public string AltmanZone { get; set; } = "N/A";

    public double? SloanAccrualsRatioPct { get; set; }
    public string AccrualsQuality { get; set; } = "N/A";

    public double? RoicPct { get; set; }
    public double? RoicWaccSpreadPct { get; set; }
    public double? FcfMarginPct { get; set; }
    public double? FcfConversionPct { get; set; }
    public double? SbcBillions { get; set; }
    public double? SbcPctOfFcf { get; set; }
    public double? ShareDilutionYoyPct { get; set; }
    public double? NetDebtToEbitda { get; set; }
    public double? InterestCoverage { get; set; }
}

public sealed class WaccBreakdown
{
    public double RiskFreeRatePct { get; set; }
    public double Beta { get; set; }
    public double EquityRiskPremiumPct { get; set; }
    public double CostOfEquityPct { get; set; }
    public double PreTaxCostOfDebtPct { get; set; }
    public double EffectiveTaxRatePct { get; set; }
    public double AfterTaxCostOfDebtPct { get; set; }
    public double EquityWeightPct { get; set; }
    public double DebtWeightPct { get; set; }
    public double ComputedWaccPct { get; set; }
    public double AppliedWaccPct { get; set; }
}

public sealed class DcfWorkbenchResult
{
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Industry { get; set; } = string.Empty;
    public string Currency { get; set; } = "USD";
    public double CurrentPrice { get; set; }
    public double MarketCapBillions { get; set; }
    public double EnterpriseValueBillions { get; set; }
    public double CashBillions { get; set; }
    public double TotalDebtBillions { get; set; }
    public double NetCashBillions { get; set; }
    public double DilutedSharesMillions { get; set; }
    public double BaseFcfBillions { get; set; }
    public double SbcAdjustedFcfBillions { get; set; }
    public bool UsedSbcAdjustedFcf { get; set; }
    public double EbitdaBillions { get; set; }
    public double RevenueBillions { get; set; }
    public double RevenueGrowthPct { get; set; }
    public double OperatingMarginPct { get; set; }
    public double GrossMarginPct { get; set; }
    public double TrailingPe { get; set; }
    public double ForwardPe { get; set; }
    public double EvToEbitda { get; set; }
    public double PriceToSales { get; set; }
    public double PriceToBook { get; set; }
    public double DividendYieldPct { get; set; }

    // Valuation outputs
    public double FairValueGordon { get; set; }
    public double FairValueExitMultiple { get; set; }
    public double BlendedFairValue { get; set; }
    public double BuyBelowPrice { get; set; }
    public double UpsidePct { get; set; }
    public string Verdict { get; set; } = string.Empty;
    public double? ReverseDcfImpliedCagrPct { get; set; }
    public double? AchestFairValue { get; set; }
    public double? AnalystTargetLow { get; set; }
    public double? AnalystTargetMean { get; set; }
    public double? AnalystTargetHigh { get; set; }

    // Assumptions applied
    public double AppliedFcfGrowthPct { get; set; }
    public double AppliedTerminalGrowthPct { get; set; }
    public double AppliedExitMultiple { get; set; }
    public double AppliedMarginOfSafetyPct { get; set; }

    public WaccBreakdown Wacc { get; set; } = new();
    public List<DcfYearProjection> Projections { get; set; } = new();
    public List<DcfScenarioRow> Scenarios { get; set; } = new();
    public SensitivityGrid Sensitivity { get; set; } = new(new(), new(), new());
    public List<FootballFieldBar> FootballField { get; set; } = new();
    public AccountingForensics Forensics { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

public sealed class QuantFundamentalEngine
{
    private readonly YFinanceApiService _yahoo;
    private readonly AchestService _achest;
    private readonly ILogger<QuantFundamentalEngine> _logger;
    private static readonly ConcurrentDictionary<string, (DateTime Expires, double Value)> RateCache = new();

    public QuantFundamentalEngine(
        YFinanceApiService yahoo,
        AchestService achest,
        ILogger<QuantFundamentalEngine> logger)
    {
        _yahoo = yahoo;
        _achest = achest;
        _logger = logger;
    }

    public async Task<DcfWorkbenchResult> RunWorkbenchAsync(DcfWorkbenchRequest req, CancellationToken ct = default)
    {
        var symbol = (req.Symbol ?? "NVDA").Trim().ToUpperInvariant();
        var yahooSym = symbol.Replace('.', '-');

        const string modules =
            "price,summaryDetail,defaultKeyStatistics,financialData,assetProfile," +
            "incomeStatementHistory,balanceSheetHistory,cashflowStatementHistory,earningsTrend";

        var summaryTask = _yahoo.FetchQuoteSummaryAsync(yahooSym, modules, ct);
        var rfTask = GetLiveRiskFreeRateAsync(ct);
        var achestFvTask = SafeAchestFairValueAsync(symbol, ct);
        var achestPtTask = SafeAchestPriceTargetAsync(symbol, ct);

        await Task.WhenAll(summaryTask, rfTask, achestFvTask, achestPtTask);

        using var doc = await summaryTask;
        if (doc == null ||
            !doc.RootElement.TryGetProperty("quoteSummary", out var qs) ||
            !qs.TryGetProperty("result", out var results) ||
            results.ValueKind != JsonValueKind.Array ||
            results.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"Could not retrieve fundamental financial statements for {symbol}.");
        }

        var root = results[0];
        root.TryGetProperty("price", out var priceEl);
        root.TryGetProperty("summaryDetail", out var summaryEl);
        root.TryGetProperty("defaultKeyStatistics", out var statsEl);
        root.TryGetProperty("financialData", out var finEl);
        root.TryGetProperty("assetProfile", out var profileEl);

        var incomeStmts = ExtractStatements(root, "incomeStatementHistory", "incomeStatementHistory");
        var balanceStmts = ExtractStatements(root, "balanceSheetHistory", "balanceSheetStatements");
        var cashStmts = ExtractStatements(root, "cashflowStatementHistory", "cashflowStatements");

        var notes = new List<string>();
        double currentPrice = Raw(finEl, "currentPrice") ?? Raw(priceEl, "regularMarketPrice") ?? Raw(summaryEl, "previousClose") ?? 0;
        if (currentPrice <= 0) throw new InvalidOperationException($"No valid market price available for {symbol}.");

        double marketCap = Raw(priceEl, "marketCap") ?? Raw(summaryEl, "marketCap") ?? 0;
        double shares = Raw(statsEl, "sharesOutstanding") ?? (marketCap > 0 ? marketCap / currentPrice : 0);
        if (marketCap <= 0 && shares > 0) marketCap = shares * currentPrice;
        if (shares <= 0) throw new InvalidOperationException($"Could not determine diluted share count for {symbol}.");

        var inc0 = incomeStmts.Count > 0 ? incomeStmts[0] : default;
        var inc1 = incomeStmts.Count > 1 ? incomeStmts[1] : default;
        var bs0 = balanceStmts.Count > 0 ? balanceStmts[0] : default;
        var bs1 = balanceStmts.Count > 1 ? balanceStmts[1] : default;
        var cf0 = cashStmts.Count > 0 ? cashStmts[0] : default;

        double totalCash = Raw(finEl, "totalCash") ?? Raw(bs0, "cash") ?? 0;
        double totalDebt = Raw(finEl, "totalDebt") ?? ((Raw(bs0, "longTermDebt") ?? 0) + (Raw(bs0, "shortLongTermDebt") ?? 0));
        double enterpriseValue = Raw(statsEl, "enterpriseValue") ?? (marketCap + totalDebt - totalCash);

        double revenue = Raw(finEl, "totalRevenue") ?? Raw(inc0, "totalRevenue") ?? 0;
        double ebitda = Raw(finEl, "ebitda") ?? 0;
        double ebit = Raw(inc0, "ebit") ?? Raw(inc0, "operatingIncome") ?? (revenue * (Raw(finEl, "operatingMargins") ?? 0));
        double netIncome = Raw(inc0, "netIncome") ?? Raw(statsEl, "netIncomeToCommon") ?? 0;
        double ocf = Raw(finEl, "operatingCashflow") ?? Raw(cf0, "totalCashFromOperatingActivities") ?? 0;
        double capex = Math.Abs(Raw(cf0, "capitalExpenditures") ?? 0);
        double reportedFcf = Raw(finEl, "freeCashflow") ?? (ocf > 0 ? ocf - capex : 0);

        // Estimate SBC from cash flow statement if present (or 0)
        double sbc = Math.Abs(Raw(cf0, "stockBasedCompensation") ?? Raw(cf0, "issuanceOfStock") ?? 0);
        // Guard against issuanceOfStock capturing secondary offerings instead of SBC
        if (Raw(cf0, "stockBasedCompensation") == null && sbc > Math.Max(reportedFcf * 0.6, revenue * 0.15))
            sbc = 0;

        double sbcAdjFcf = reportedFcf - sbc;
        double baseFcf = req.UseSbcAdjustedFcf && sbcAdjFcf > 0 ? sbcAdjFcf : reportedFcf;

        if (baseFcf <= 0)
        {
            // Fallback proxy for negative-FCF growth firms: 75% of Operating Cash Flow or 80% of Net Income or 65% of EBITDA
            if (ocf > 0) { baseFcf = ocf * 0.75; notes.Add("Reported FCF was negative/unavailable; normalized FCF approximated as 75% of Operating Cash Flow."); }
            else if (netIncome > 0) { baseFcf = netIncome * 0.85; notes.Add("Reported FCF was negative/unavailable; normalized FCF approximated as 85% of Net Income."); }
            else if (ebitda > 0) { baseFcf = ebitda * 0.55; notes.Add("Reported FCF was negative/unavailable; normalized FCF approximated as 55% of EBITDA."); }
            else { baseFcf = marketCap * 0.03; notes.Add("Company has negative cash flows; DCF seeded with 3% normalized steady-state FCF yield."); }
        }

        // ── CAPM WACC Calculation ────────────────────────────────────────────
        double rfPct = await rfTask; // live 10Y Treasury yield %
        double beta = Math.Clamp(Raw(statsEl, "beta") ?? Raw(summaryEl, "beta") ?? 1.05, 0.45, 2.40);
        double erpPct = Math.Clamp(req.EquityRiskPremiumPct ?? 5.0, 2.5, 9.0);
        double kePct = rfPct + (beta * erpPct);

        double interestExp = Math.Abs(Raw(inc0, "interestExpense") ?? 0);
        double preTaxIncome = Raw(inc0, "incomeBeforeTax") ?? 0;
        double taxExp = Raw(inc0, "incomeTaxExpense") ?? 0;
        double effTaxRate = (preTaxIncome > 0 && taxExp > 0) ? Math.Clamp(taxExp / preTaxIncome, 0.08, 0.30) : 0.21;
        double preTaxKd = (totalDebt > 0 && interestExp > 0) ? Math.Clamp((interestExp / totalDebt) * 100.0, rfPct + 0.5, 11.0) : (rfPct + 1.5);
        double afterTaxKd = preTaxKd * (1.0 - effTaxRate);

        double totalCap = Math.Max(1, marketCap + totalDebt);
        double eqWeight = marketCap / totalCap;
        double debtWeight = totalDebt / totalCap;
        double computedWaccPct = Math.Clamp((eqWeight * kePct) + (debtWeight * afterTaxKd), 6.0, 16.0);
        double appliedWaccPct = req.WaccPct.HasValue ? Math.Clamp(req.WaccPct.Value, 4.5, 20.0) : computedWaccPct;

        // ── Growth, Terminal Growth & Exit Multiple Defaults ─────────────────
        double revGrowth = (Raw(finEl, "revenueGrowth") ?? 0.08) * 100.0;
        double earnGrowth = (Raw(finEl, "earningsGrowth") ?? revGrowth / 100.0) * 100.0;
        double analyst5yGrowth = ExtractAnalyst5yGrowthPct(root) ?? ((revGrowth * 0.6) + (earnGrowth * 0.4));
        // Institutional prudence: cap base 5Y FCF CAGR at 25% and floor at 2% unless user overrides
        double defaultGrowthPct = Math.Clamp(analyst5yGrowth, 2.0, 25.0);
        double appliedGrowthPct = req.FcfGrowthPct.HasValue ? Math.Clamp(req.FcfGrowthPct.Value, -15.0, 45.0) : defaultGrowthPct;
        double appliedTermGrowthPct = Math.Clamp(req.TerminalGrowthPct ?? 2.5, 0.5, Math.Min(4.5, appliedWaccPct - 1.5));

        double currentEvEbitda = (ebitda > 0 && enterpriseValue > 0) ? enterpriseValue / ebitda : (Raw(statsEl, "enterpriseToEbitda") ?? 14.0);
        double defaultExitMult = Math.Clamp(currentEvEbitda * 0.85, 8.0, 22.0);
        double appliedExitMult = req.ExitEvEbitdaMultiple.HasValue ? Math.Clamp(req.ExitEvEbitdaMultiple.Value, 4.0, 35.0) : defaultExitMult;
        double marginOfSafetyPct = Math.Clamp(req.MarginOfSafetyPct ?? 15.0, 0.0, 50.0);

        // ── Run Base 2-Stage DCF ─────────────────────────────────────────────
        var (fvGordon, fvExit, projections) = RunTwoStageDcf(
            baseFcf, ebitda > 0 ? ebitda : baseFcf * 1.45,
            totalCash, totalDebt, shares,
            appliedGrowthPct / 100.0, appliedWaccPct / 100.0, appliedTermGrowthPct / 100.0, appliedExitMult);

        double blendedFv = (fvGordon > 0 && fvExit > 0) ? (fvGordon + fvExit) / 2.0 : Math.Max(fvGordon, fvExit);
        double upsidePct = ((blendedFv - currentPrice) / currentPrice) * 100.0;
        double buyBelow = blendedFv * (1.0 - (marginOfSafetyPct / 100.0));

        string verdict = upsidePct >= marginOfSafetyPct
            ? "UNDERVALUED (Margin of Safety Met)"
            : upsidePct >= 5.0
                ? "MODERATELY UNDERVALUED"
                : upsidePct >= -10.0
                    ? "FAIRLY VALUED"
                    : upsidePct >= -25.0
                        ? "MODERATELY OVERVALUED"
                        : "OVERVALUED";

        // ── Bear / Base / Bull Scenarios ─────────────────────────────────────
        var scenarios = new List<DcfScenarioRow>();
        var specs = new[]
        {
            ("Bear Case", Math.Max(-5.0, appliedGrowthPct - 5.0), appliedWaccPct + 1.0, Math.Max(1.0, appliedTermGrowthPct - 0.5), Math.Max(6.0, appliedExitMult * 0.8)),
            ("Base Case", appliedGrowthPct, appliedWaccPct, appliedTermGrowthPct, appliedExitMult),
            ("Bull Case", Math.Min(40.0, appliedGrowthPct + 5.0), Math.Max(5.5, appliedWaccPct - 1.0), Math.Min(4.0, appliedTermGrowthPct + 0.5), Math.Min(30.0, appliedExitMult * 1.2)),
        };
        foreach (var (name, g, w, tg, xm) in specs)
        {
            double safeTg = Math.Min(tg, w - 1.0);
            var (gFv, xFv, _) = RunTwoStageDcf(baseFcf, ebitda > 0 ? ebitda : baseFcf * 1.45, totalCash, totalDebt, shares, g / 100.0, w / 100.0, safeTg / 100.0, xm);
            double bFv = (gFv + xFv) / 2.0;
            scenarios.Add(new DcfScenarioRow(
                name,
                Math.Round(g, 1),
                Math.Round(w, 2),
                Math.Round(safeTg, 2),
                Math.Round(gFv, 2),
                Math.Round(xFv, 2),
                Math.Round(bFv, 2),
                Math.Round(((bFv - currentPrice) / currentPrice) * 100.0, 1)));
        }

        // ── Reverse DCF: Solve Implied 5Y FCF CAGR for Current Market Price ──
        double? reverseCagr = SolveReverseDcfCagrPct(
            currentPrice, baseFcf, totalCash, totalDebt, shares,
            appliedWaccPct / 100.0, appliedTermGrowthPct / 100.0);

        // ── 5×5 Sensitivity Matrix (WACC × Terminal Growth) ──────────────────
        var waccSteps = new[] { -1.0, -0.5, 0.0, 0.5, 1.0 }.Select(d => Math.Round(Math.Max(4.5, appliedWaccPct + d), 2)).ToList();
        var tgSteps = new[] { -0.5, -0.25, 0.0, 0.25, 0.5 }.Select(d => Math.Round(Math.Max(0.5, appliedTermGrowthPct + d), 2)).ToList();
        var matrix = new List<List<double>>();
        foreach (var w in waccSteps)
        {
            var row = new List<double>();
            foreach (var tg in tgSteps)
            {
                if (w <= tg + 0.4) { row.Add(0); continue; }
                var (fv, _, _) = RunTwoStageDcf(baseFcf, ebitda > 0 ? ebitda : baseFcf * 1.45, totalCash, totalDebt, shares, appliedGrowthPct / 100.0, w / 100.0, tg / 100.0, appliedExitMult);
                row.Add(Math.Round(fv, 2));
            }
            matrix.Add(row);
        }

        // ── Valuation Football Field ─────────────────────────────────────────
        var football = new List<FootballFieldBar>();
        double low52 = Raw(summaryEl, "fiftyTwoWeekLow") ?? 0;
        double high52 = Raw(summaryEl, "fiftyTwoWeekHigh") ?? 0;
        if (low52 > 0 && high52 > low52)
            football.Add(new FootballFieldBar("52-Week Range", Math.Round(low52, 2), Math.Round(currentPrice, 2), Math.Round(high52, 2), "Market"));

        var achestPt = await achestPtTask;
        double? ptLow = Raw(finEl, "targetLowPrice") ?? achestPt?.TargetLow;
        double? ptMean = Raw(finEl, "targetMeanPrice") ?? achestPt?.TargetMean;
        double? ptHigh = Raw(finEl, "targetHighPrice") ?? achestPt?.TargetHigh;
        if (ptLow > 0 && ptMean > 0 && ptHigh > 0)
            football.Add(new FootballFieldBar("Analyst Targets", Math.Round(ptLow.Value, 2), Math.Round(ptMean.Value, 2), Math.Round(ptHigh.Value, 2), "Wall St Consensus"));

        football.Add(new FootballFieldBar("DCF (Gordon Growth)", scenarios[0].FairValueGordon, scenarios[1].FairValueGordon, scenarios[2].FairValueGordon, "2-Stage UFCF"));
        football.Add(new FootballFieldBar("DCF (Exit EV/EBITDA)", scenarios[0].FairValueExitMultiple, scenarios[1].FairValueExitMultiple, scenarios[2].FairValueExitMultiple, $"{appliedExitMult:F1}x Exit"));

        var achestFvObj = await achestFvTask;
        double? achestFv = achestFvObj?.FairValue is double afv && afv > 0 ? Math.Round(afv, 2) : null;
        if (achestFv.HasValue)
            football.Add(new FootballFieldBar("Achest Model FV", Math.Round(achestFv.Value * 0.9, 2), achestFv.Value, Math.Round(achestFv.Value * 1.1, 2), "Eulerpool/Achest"));

        // ── Accounting Forensics (Piotroski, Altman Z, ROIC, Sloan Accruals) ─
        var forensics = ComputeForensics(inc0, inc1, bs0, bs1, cf0, marketCap, totalCash, totalDebt, ebit, ebitda, netIncome, ocf, reportedFcf, sbc, revenue, effTaxRate, appliedWaccPct);

        return new DcfWorkbenchResult
        {
            Symbol = symbol,
            CompanyName = Str(priceEl, "longName") ?? Str(priceEl, "shortName") ?? symbol,
            Sector = Str(profileEl, "sector") ?? "N/A",
            Industry = Str(profileEl, "industry") ?? "N/A",
            Currency = Str(priceEl, "currency") ?? "USD",
            CurrentPrice = Math.Round(currentPrice, 2),
            MarketCapBillions = Math.Round(marketCap / 1e9, 2),
            EnterpriseValueBillions = Math.Round(enterpriseValue / 1e9, 2),
            CashBillions = Math.Round(totalCash / 1e9, 2),
            TotalDebtBillions = Math.Round(totalDebt / 1e9, 2),
            NetCashBillions = Math.Round((totalCash - totalDebt) / 1e9, 2),
            DilutedSharesMillions = Math.Round(shares / 1e6, 2),
            BaseFcfBillions = Math.Round(reportedFcf / 1e9, 3),
            SbcAdjustedFcfBillions = Math.Round(sbcAdjFcf / 1e9, 3),
            UsedSbcAdjustedFcf = req.UseSbcAdjustedFcf && sbcAdjFcf > 0,
            EbitdaBillions = Math.Round(ebitda / 1e9, 2),
            RevenueBillions = Math.Round(revenue / 1e9, 2),
            RevenueGrowthPct = Math.Round(revGrowth, 2),
            OperatingMarginPct = Math.Round((Raw(finEl, "operatingMargins") ?? 0) * 100.0, 2),
            GrossMarginPct = Math.Round((Raw(finEl, "grossMargins") ?? 0) * 100.0, 2),
            TrailingPe = Math.Round(Raw(summaryEl, "trailingPE") ?? 0, 2),
            ForwardPe = Math.Round(Raw(summaryEl, "forwardPE") ?? Raw(statsEl, "forwardPE") ?? 0, 2),
            EvToEbitda = Math.Round(currentEvEbitda, 2),
            PriceToSales = Math.Round(Raw(summaryEl, "priceToSalesTrailing12Months") ?? 0, 2),
            PriceToBook = Math.Round(Raw(statsEl, "priceToBook") ?? 0, 2),
            DividendYieldPct = Math.Round((Raw(summaryEl, "dividendYield") ?? 0) * 100.0, 2),
            FairValueGordon = Math.Round(fvGordon, 2),
            FairValueExitMultiple = Math.Round(fvExit, 2),
            BlendedFairValue = Math.Round(blendedFv, 2),
            BuyBelowPrice = Math.Round(buyBelow, 2),
            UpsidePct = Math.Round(upsidePct, 1),
            Verdict = verdict,
            ReverseDcfImpliedCagrPct = reverseCagr.HasValue ? Math.Round(reverseCagr.Value, 1) : null,
            AchestFairValue = achestFv,
            AnalystTargetLow = ptLow.HasValue ? Math.Round(ptLow.Value, 2) : null,
            AnalystTargetMean = ptMean.HasValue ? Math.Round(ptMean.Value, 2) : null,
            AnalystTargetHigh = ptHigh.HasValue ? Math.Round(ptHigh.Value, 2) : null,
            AppliedFcfGrowthPct = Math.Round(appliedGrowthPct, 1),
            AppliedTerminalGrowthPct = Math.Round(appliedTermGrowthPct, 2),
            AppliedExitMultiple = Math.Round(appliedExitMult, 1),
            AppliedMarginOfSafetyPct = Math.Round(marginOfSafetyPct, 1),
            Wacc = new WaccBreakdown
            {
                RiskFreeRatePct = Math.Round(rfPct, 2),
                Beta = Math.Round(beta, 2),
                EquityRiskPremiumPct = Math.Round(erpPct, 2),
                CostOfEquityPct = Math.Round(kePct, 2),
                PreTaxCostOfDebtPct = Math.Round(preTaxKd, 2),
                EffectiveTaxRatePct = Math.Round(effTaxRate * 100.0, 1),
                AfterTaxCostOfDebtPct = Math.Round(afterTaxKd, 2),
                EquityWeightPct = Math.Round(eqWeight * 100.0, 1),
                DebtWeightPct = Math.Round(debtWeight * 100.0, 1),
                ComputedWaccPct = Math.Round(computedWaccPct, 2),
                AppliedWaccPct = Math.Round(appliedWaccPct, 2),
            },
            Projections = projections,
            Scenarios = scenarios,
            Sensitivity = new SensitivityGrid(waccSteps, tgSteps, matrix),
            FootballField = football,
            Forensics = forensics,
            Notes = notes,
        };
    }

    private static (double FvGordon, double FvExit, List<DcfYearProjection> Projections) RunTwoStageDcf(
        double baseFcf,
        double baseEbitda,
        double cash,
        double debt,
        double shares,
        double growthRate,
        double wacc,
        double termGrowth,
        double exitEvEbitda)
    {
        double pvFcfSum = 0;
        double fcf = baseFcf;
        double ebitda = baseEbitda;
        var projections = new List<DcfYearProjection>(5);

        // Linear fade over years 1-5 from initial growth toward 65% of initial + 35% of terminal growth
        for (int yr = 1; yr <= 5; yr++)
        {
            double fadeFrac = (yr - 1) / 4.0;
            double g = growthRate * (1.0 - (0.35 * fadeFrac)) + (termGrowth * 0.35 * fadeFrac);
            fcf *= (1.0 + g);
            ebitda *= (1.0 + g * 0.9);
            double df = 1.0 / Math.Pow(1.0 + wacc, yr);
            double pv = fcf * df;
            pvFcfSum += pv;
            projections.Add(new DcfYearProjection(
                yr,
                Math.Round(g * 100.0, 1),
                Math.Round(fcf / 1e9, 3),
                Math.Round(df, 4),
                Math.Round(pv / 1e9, 3)));
        }

        double denom = Math.Max(0.005, wacc - termGrowth);
        double tvGordon = (fcf * (1.0 + termGrowth)) / denom;
        double pvTvGordon = tvGordon / Math.Pow(1.0 + wacc, 5);
        double evGordon = pvFcfSum + pvTvGordon;
        double eqGordon = Math.Max(0, evGordon + cash - debt);

        double tvExit = ebitda * exitEvEbitda;
        double pvTvExit = tvExit / Math.Pow(1.0 + wacc, 5);
        double evExit = pvFcfSum + pvTvExit;
        double eqExit = Math.Max(0, evExit + cash - debt);

        return (eqGordon / shares, eqExit / shares, projections);
    }

    private static double? SolveReverseDcfCagrPct(
        double targetPrice,
        double baseFcf,
        double cash,
        double debt,
        double shares,
        double wacc,
        double termGrowth)
    {
        if (baseFcf <= 0 || targetPrice <= 0 || shares <= 0 || wacc <= termGrowth + 0.005) return null;
        double lo = -0.30, hi = 0.80;
        for (int i = 0; i < 45; i++)
        {
            double mid = 0.5 * (lo + hi);
            var (fv, _, _) = RunTwoStageDcf(baseFcf, baseFcf * 1.4, cash, debt, shares, mid, wacc, termGrowth, 12.0);
            if (fv < targetPrice) lo = mid; else hi = mid;
        }
        return 0.5 * (lo + hi) * 100.0;
    }

    private static AccountingForensics ComputeForensics(
        JsonElement inc0, JsonElement inc1,
        JsonElement bs0, JsonElement bs1,
        JsonElement cf0,
        double marketCap, double cash, double debt,
        double ebit, double ebitda, double netIncome, double ocf, double fcf, double sbc, double revenue,
        double effTaxRate, double waccPct)
    {
        var f = new AccountingForensics();
        double totalAssets0 = Raw(bs0, "totalAssets") ?? 0;
        double totalAssets1 = Raw(bs1, "totalAssets") ?? 0;
        double currAssets0 = Raw(bs0, "totalCurrentAssets") ?? 0;
        double currLiab0 = Raw(bs0, "totalCurrentLiabilities") ?? 0;
        double currAssets1 = Raw(bs1, "totalCurrentAssets") ?? 0;
        double currLiab1 = Raw(bs1, "totalCurrentLiabilities") ?? 0;
        double totalLiab0 = Raw(bs0, "totalLiab") ?? (totalAssets0 - (Raw(bs0, "totalStockholderEquity") ?? 0));
        double equity0 = Raw(bs0, "totalStockholderEquity") ?? 0;
        double retained0 = Raw(bs0, "retainedEarnings") ?? 0;
        double ltDebt0 = Raw(bs0, "longTermDebt") ?? 0;
        double ltDebt1 = Raw(bs1, "longTermDebt") ?? 0;
        double grossProfit0 = Raw(inc0, "grossProfit") ?? 0;
        double grossProfit1 = Raw(inc1, "grossProfit") ?? 0;
        double rev1 = Raw(inc1, "totalRevenue") ?? 0;
        double ni1 = Raw(inc1, "netIncome") ?? 0;
        double interestExp = Math.Abs(Raw(inc0, "interestExpense") ?? 0);

        // ROIC = NOPAT / Invested Capital (Total Equity + Total Debt - Cash)
        double investedCap = equity0 + debt - cash;
        if (investedCap > 0 && ebit != 0)
        {
            double nopat = ebit * (1.0 - effTaxRate);
            double roic = (nopat / investedCap) * 100.0;
            f.RoicPct = Math.Round(roic, 2);
            f.RoicWaccSpreadPct = Math.Round(roic - waccPct, 2);
        }

        if (revenue > 0) f.FcfMarginPct = Math.Round((fcf / revenue) * 100.0, 2);
        if (netIncome > 0) f.FcfConversionPct = Math.Round((fcf / netIncome) * 100.0, 1);
        if (sbc > 0)
        {
            f.SbcBillions = Math.Round(sbc / 1e9, 3);
            if (fcf > 0) f.SbcPctOfFcf = Math.Round((sbc / fcf) * 100.0, 1);
        }
        if (ebitda > 0) f.NetDebtToEbitda = Math.Round((debt - cash) / ebitda, 2);
        if (interestExp > 0 && ebit > 0) f.InterestCoverage = Math.Round(ebit / interestExp, 1);

        // Sloan Accruals Ratio: (Net Income - OCF) / Total Assets
        if (totalAssets0 > 0)
        {
            double accruals = ((netIncome - ocf) / totalAssets0) * 100.0;
            f.SloanAccrualsRatioPct = Math.Round(accruals, 2);
            f.AccrualsQuality = accruals <= 0 ? "HIGH (Cash-Backed Earnings)" : accruals <= 5.0 ? "NORMAL" : "CAUTION (High Non-Cash Accruals)";
        }

        // Altman Z-Score: 1.2*WC/TA + 1.4*RE/TA + 3.3*EBIT/TA + 0.6*MVE/TL + 1.0*Sales/TA
        if (totalAssets0 > 0 && totalLiab0 > 0)
        {
            double x1 = (currAssets0 - currLiab0) / totalAssets0;
            double x2 = retained0 / totalAssets0;
            double x3 = ebit / totalAssets0;
            double x4 = marketCap / totalLiab0;
            double x5 = revenue / totalAssets0;
            double z = (1.2 * x1) + (1.4 * x2) + (3.3 * x3) + (0.6 * x4) + (1.0 * x5);
            f.AltmanZScore = Math.Round(z, 2);
            f.AltmanZone = z >= 2.99 ? "SAFE ZONE (> 2.99)" : z >= 1.81 ? "GREY ZONE (1.81–2.99)" : "DISTRESS RISK (< 1.81)";
        }

        // Piotroski F-Score (9 binary tests)
        double roa0 = totalAssets0 > 0 ? netIncome / totalAssets0 : 0;
        double roa1 = totalAssets1 > 0 ? ni1 / totalAssets1 : roa0;
        double cr0 = currLiab0 > 0 ? currAssets0 / currLiab0 : 0;
        double cr1 = currLiab1 > 0 ? currAssets1 / currLiab1 : cr0;
        double gm0 = revenue > 0 ? grossProfit0 / revenue : 0;
        double gm1 = rev1 > 0 ? grossProfit1 / rev1 : gm0;
        double at0 = totalAssets0 > 0 ? revenue / totalAssets0 : 0;
        double at1 = totalAssets1 > 0 ? rev1 / totalAssets1 : at0;
        double lev0 = totalAssets0 > 0 ? ltDebt0 / totalAssets0 : 0;
        double lev1 = totalAssets1 > 0 ? ltDebt1 / totalAssets1 : lev0;
        double sharesIssued = Raw(cf0, "issuanceOfStock") ?? 0;

        var checks = new List<PiotroskiCheck>
        {
            new("Positive Net Income (ROA > 0)", "Profitability", netIncome > 0, $"ROA {roa0 * 100:F1}%"),
            new("Positive Operating Cash Flow", "Profitability", ocf > 0, $"OCF ${ocf / 1e9:F2}B"),
            new("Rising ROA YoY", "Profitability", roa0 >= roa1, $"{roa1 * 100:F1}% → {roa0 * 100:F1}%"),
            new("Cash Flow Quality (OCF > Net Income)", "Profitability", ocf > netIncome, $"OCF/NI {(netIncome != 0 ? ocf / netIncome : 0):F2}x"),
            new("Lower Leverage (LT Debt / Assets)", "Leverage", lev0 <= lev1, $"{lev1 * 100:F1}% → {lev0 * 100:F1}%"),
            new("Improving Liquidity (Current Ratio)", "Leverage", cr0 >= cr1 && cr0 > 0, $"{cr1:F2}x → {cr0:F2}x"),
            new("No Excessive Share Dilution", "Leverage", sharesIssued <= Math.Max(marketCap * 0.02, 1), sharesIssued <= 0 ? "No new equity issued" : $"Issuance ${sharesIssued / 1e9:F2}B"),
            new("Expanding Gross Margin YoY", "Efficiency", gm0 >= gm1 && gm0 > 0, $"{gm1 * 100:F1}% → {gm0 * 100:F1}%"),
            new("Improving Asset Turnover YoY", "Efficiency", at0 >= at1 && at0 > 0, $"{at1:F2}x → {at0:F2}x"),
        };

        f.PiotroskiChecks = checks;
        f.PiotroskiScore = checks.Count(c => c.Passed);
        f.PiotroskiRating = f.PiotroskiScore >= 7 ? "STRONG FUNDAMENTALS" : f.PiotroskiScore >= 4 ? "AVERAGE / MIXED" : "WEAK / VALUE TRAP RISK";
        return f;
    }

    private async Task<double> GetLiveRiskFreeRateAsync(CancellationToken ct)
    {
        if (RateCache.TryGetValue("TNX", out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Value;
        try
        {
            using var doc = await _yahoo.FetchQuoteSummaryAsync("^TNX", "price", ct);
            if (doc != null &&
                doc.RootElement.TryGetProperty("quoteSummary", out var qs) &&
                qs.TryGetProperty("result", out var res) &&
                res.GetArrayLength() > 0 &&
                res[0].TryGetProperty("price", out var p))
            {
                var rate = Raw(p, "regularMarketPrice");
                if (rate is > 1.0 and < 10.0)
                {
                    RateCache["TNX"] = (DateTime.UtcNow.AddHours(1), rate.Value);
                    return rate.Value;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch live ^TNX yield; using 4.25% fallback");
        }
        return 4.25;
    }

    private async Task<AchestFairValue?> SafeAchestFairValueAsync(string symbol, CancellationToken ct)
    {
        try { return await _achest.GetFairValueAsync(symbol, ct); } catch { return null; }
    }

    private async Task<AchestPriceTarget?> SafeAchestPriceTargetAsync(string symbol, CancellationToken ct)
    {
        try { return await _achest.GetPriceTargetAsync(symbol, ct); } catch { return null; }
    }

    private static List<JsonElement> ExtractStatements(JsonElement root, string outerProp, string arrayProp)
    {
        var list = new List<JsonElement>();
        if (root.TryGetProperty(outerProp, out var outer) &&
            outer.TryGetProperty(arrayProp, out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray()) list.Add(item);
        }
        return list;
    }

    private static double? ExtractAnalyst5yGrowthPct(JsonElement root)
    {
        if (!root.TryGetProperty("earningsTrend", out var et) ||
            !et.TryGetProperty("trend", out var arr) ||
            arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("period", out var per) && per.GetString() == "+5y")
            {
                var g = Raw(item, "growth");
                if (g.HasValue) return g.Value * 100.0;
            }
        }
        return null;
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
