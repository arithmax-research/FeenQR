using System.Text;
using QuantResearchAgent.Services;

namespace Server.Services;

public sealed record ConvergenceSignal(
    string Id,
    string Title,
    string Severity, // CRITICAL | HIGH | MEDIUM | POSITIVE
    int PillarCount,
    List<string> Pillars,
    string Summary,
    string ActionableTickers);

public sealed record DeskPillarSnapshot(
    string Pillar,
    string HeadlineMetric,
    string Regime,
    string Tone); // positive | negative | accent | neutral

public sealed class SignalConvergenceBoard
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public int RiskScore { get; set; } // 0 = Extreme Stress / Risk-Off, 100 = Risk-On
    public string DeskPosture { get; set; } = "BALANCED";
    public List<DeskPillarSnapshot> Pillars { get; set; } = new();
    public List<ConvergenceSignal> Signals { get; set; } = new();
    public List<string> TopVelocityTopics { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public sealed class MorningBriefResult
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string Title { get; set; } = string.Empty;
    public string DeskPosture { get; set; } = "BALANCED";
    public int RiskScore { get; set; }
    public bool UsedLlm { get; set; }
    public string Markdown { get; set; } = string.Empty;
    public SignalConvergenceBoard Convergence { get; set; } = new();
}

/// <summary>
/// Cross-Stream Signal Convergence & Automated Morning Desk Brief Engine.
/// Fuses live outputs across Credit/Rates, CFTC COT, G10 Yields, SEC 8-K Wire,
/// Fed Net Liquidity, GDELT/BIS Country Risk, Polymarket Odds & IMF PortWatch Chokepoints.
/// </summary>
public sealed class QuantMorningBriefEngine
{
    private readonly QuantMarketsCreditEngine _creditEngine;
    private readonly QuantPositioningRatesEngine _positioningEngine;
    private readonly QuantGlobalIntelEngine _intelEngine;
    private readonly QuantSupplyChainGovEngine _supplyEngine;
    private readonly QuantResearchStore _store;
    private readonly ILLMService? _llm;
    private readonly ILogger<QuantMorningBriefEngine> _logger;

    private static (DateTime Expires, SignalConvergenceBoard? Data) _convCache;

    public QuantMorningBriefEngine(
        QuantMarketsCreditEngine creditEngine,
        QuantPositioningRatesEngine positioningEngine,
        QuantGlobalIntelEngine intelEngine,
        QuantSupplyChainGovEngine supplyEngine,
        QuantResearchStore store,
        ILogger<QuantMorningBriefEngine> logger,
        ILLMService? llm = null)
    {
        _creditEngine = creditEngine;
        _positioningEngine = positioningEngine;
        _intelEngine = intelEngine;
        _supplyEngine = supplyEngine;
        _store = store;
        _logger = logger;
        _llm = llm;
    }

    private sealed record FusedDeskContext(
        CreditRatesBoard? Credit,
        CotPositioningBoard? Cot,
        G10YieldCurvesBoard? G10,
        Sec8KEventWireResult? Sec8K,
        SentimentLiquidityBoard? Liq,
        IntelWireResult? Wire,
        CountryRiskBoard? Cii,
        PolymarketBoard? Poly,
        MaritimeChokepointsBoard? Choke,
        CommoditiesGoldBoard? Commod,
        GovFiscalBoard? Gov,
        List<string> Warnings);

    private async Task<FusedDeskContext> GatherAllPillarsAsync(CancellationToken ct)
    {
        var warnings = new System.Collections.Concurrent.ConcurrentBag<string>();

        async Task<T?> Safe<T>(string name, Func<Task<T>> call) where T : class
        {
            try { return await call(); }
            catch (Exception ex)
            {
                warnings.Add($"{name}: {ex.Message}");
                return null;
            }
        }

        var tCredit = Safe("Credit/Rates", () => _creditEngine.GetCreditAndRatesAsync(ct));
        var tCot = Safe("CFTC COT", () => _positioningEngine.GetCotPositioningAsync(ct));
        var tG10 = Safe("G10 Curves", () => _positioningEngine.GetG10YieldCurvesAsync(ct));
        var t8k = Safe("SEC 8-K", () => _positioningEngine.GetSec8KEventWireAsync(30, "HIGH", ct));
        var tLiq = Safe("Liquidity/F&G", () => _positioningEngine.GetSentimentLiquidityAsync(ct));
        var tWire = Safe("Intel Wire", () => _intelEngine.GetIntelWireAsync("ALL", null, 50, ct));
        var tCii = Safe("Country Risk", () => _intelEngine.GetCountryRiskAsync(ct));
        var tPoly = Safe("Polymarket", () => _intelEngine.GetPolymarketOddsAsync("ALL", 20, ct));
        var tChoke = Safe("Chokepoints", () => _supplyEngine.GetMaritimeChokepointsAsync(ct));
        var tCommod = Safe("Commodities/FAO", () => _supplyEngine.GetCommoditiesGoldIntelAsync(ct));
        var tGov = Safe("Gov/Fiscal", () => _supplyEngine.GetGovContractsFiscalAsync(ct));

        await Task.WhenAll(tCredit, tCot, tG10, t8k, tLiq, tWire, tCii, tPoly, tChoke, tCommod, tGov);

        return new FusedDeskContext(
            tCredit.Result, tCot.Result, tG10.Result, t8k.Result, tLiq.Result,
            tWire.Result, tCii.Result, tPoly.Result, tChoke.Result, tCommod.Result, tGov.Result,
            warnings.ToList());
    }

    public async Task<SignalConvergenceBoard> GetConvergenceAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _convCache.Data != null && _convCache.Expires > DateTime.UtcNow)
            return _convCache.Data;

        var ctx = await GatherAllPillarsAsync(ct);
        var board = EvaluateConvergence(ctx);
        _convCache = (DateTime.UtcNow.AddMinutes(5), board);
        return board;
    }

    private static SignalConvergenceBoard EvaluateConvergence(FusedDeskContext ctx)
    {
        var board = new SignalConvergenceBoard
        {
            GeneratedAtUtc = DateTime.UtcNow,
            Warnings = ctx.Warnings,
            TopVelocityTopics = ctx.Wire?.VelocitySpikes.Take(6).Select(s => $"{s.Keyword} (×{s.Mentions})").ToList() ?? new(),
        };

        int score = 55; // neutral baseline (0=max stress, 100=max risk-on)

        // Pillar snapshots
        var hyOas = ctx.Credit?.Indicators.FirstOrDefault(i => i.SeriesId == "BAMLH0A0HYM2")?.Latest;
        if (ctx.Credit != null)
        {
            string tone = ctx.Credit.CreditRegime.Contains("TIGHT") ? "positive" : ctx.Credit.CreditRegime.Contains("STRESS") ? "negative" : "accent";
            board.Pillars.Add(new DeskPillarSnapshot("Credit & Curve",
                hyOas.HasValue ? $"HY OAS {(hyOas.Value * 100):0}bp" : ctx.Credit.CreditRegime,
                $"{ctx.Credit.CreditRegime} · {ctx.Credit.CurveRegime}", tone));
            if (hyOas >= 5.0) score -= 14;
            else if (hyOas <= 3.4) score += 8;
        }

        if (ctx.Liq != null)
        {
            string tone = (ctx.Liq.NetLiquidity4WChangeBillions ?? 0) >= 0 ? "positive" : "negative";
            board.Pillars.Add(new DeskPillarSnapshot("Fed Liquidity & F&G",
                $"${ctx.Liq.NetLiquidityTrillions:0.00}T · F&G {ctx.Liq.FearGreedScore:0}",
                $"{ctx.Liq.LiquidityRegime} · {ctx.Liq.FearGreedRating}", tone));
            if (ctx.Liq.FearGreedScore <= 30) score -= 8;
            else if (ctx.Liq.FearGreedScore >= 65) score += 6;
            if ((ctx.Liq.NetLiquidity4WChangeBillions ?? 0) <= -75) score -= 10;
            else if ((ctx.Liq.NetLiquidity4WChangeBillions ?? 0) >= 75) score += 8;
        }

        if (ctx.Cot != null)
        {
            int totalExt = ctx.Cot.ExtremeLongCount + ctx.Cot.ExtremeShortCount;
            board.Pillars.Add(new DeskPillarSnapshot("CFTC Positioning",
                $"{ctx.Cot.ExtremeLongCount} Ext Long / {ctx.Cot.ExtremeShortCount} Ext Short",
                totalExt >= 4 ? "CROWDED EXTREMES" : "ORDERLY POSITIONING",
                totalExt >= 4 ? "accent" : "neutral"));
        }

        if (ctx.Cii != null)
        {
            board.Pillars.Add(new DeskPillarSnapshot("Geopolitical CII",
                $"{ctx.Cii.CriticalCount} Critical / {ctx.Cii.ElevatedCount} Elevated",
                $"Peak: {ctx.Cii.HighestRiskCountry}",
                ctx.Cii.CriticalCount >= 3 ? "negative" : ctx.Cii.CriticalCount >= 1 ? "accent" : "positive"));
            score -= Math.Min(15, ctx.Cii.CriticalCount * 4);
        }

        if (ctx.Choke != null)
        {
            board.Pillars.Add(new DeskPillarSnapshot("Maritime & Energy",
                $"{ctx.Choke.GlobalOilFlowAtRiskMbd:0.0} mb/d at risk",
                ctx.Choke.EnergyShockRegime,
                ctx.Choke.DisruptedCount > 0 ? "negative" : "positive"));
            score -= Math.Min(12, ctx.Choke.DisruptedCount * 5 + ctx.Choke.StressedCount * 2);
        }

        if (ctx.Sec8K != null)
        {
            board.Pillars.Add(new DeskPillarSnapshot("SEC 8-K Catalysts",
                $"{ctx.Sec8K.HighMaterialityCount} High-Impact Filings",
                "Live EDGAR Material Wire", "accent"));
        }

        // Cross-Stream Convergence Rules
        var signals = new List<ConvergenceSignal>();

        // 1. Maritime Chokepoint + Energy Price Shock Convergence
        if (ctx.Choke != null && (ctx.Choke.DisruptedCount > 0 || ctx.Choke.StressedCount > 0))
        {
            var disruptedNames = ctx.Choke.Chokepoints
                .Where(c => c.Status is "DISRUPTED" or "STRESSED")
                .Select(c => $"{c.Name} ({c.AnomalyPct:+0;-0}%)")
                .ToList();
            var brent = ctx.Choke.EnergyBenchmarks.FirstOrDefault(b => b.Symbol == "BZ=F");
            bool energyNews = ctx.Wire?.VelocitySpikes.Any(s => s.Keyword is "OIL" or "HORMUZ" or "IRAN" or "OPEC" or "RED SEA") ?? false;
            var pillars = new List<string> { "IMF PortWatch", "Energy Futures" };
            if (energyNews) pillars.Add("RSS Velocity");

            signals.Add(new ConvergenceSignal(
                "conv-energy",
                "Maritime Transit Disruption & Energy Shock Risk",
                ctx.Choke.DisruptedCount >= 2 || (brent?.Change5dPct ?? 0) >= 5 ? "CRITICAL" : "HIGH",
                pillars.Count, pillars,
                $"{string.Join(", ", disruptedNames)} showing transit drops ({ctx.Choke.GlobalOilFlowAtRiskMbd:0.1} mb/d exposed)" +
                (brent != null ? $"; Brent ${brent.priceOrFallback():0.00} ({brent.Change5dPct:+0.0;-0.0}% 5D)." : "."),
                "BZ=F, CL=F, FRO, STNG, ZIM, XLE"));
        }

        // 2. Crowded COT Positioning + Sentiment Extreme Convergence
        if (ctx.Cot != null && (ctx.Cot.ExtremeLongCount > 0 || ctx.Cot.ExtremeShortCount > 0))
        {
            var extremes = ctx.Cot.Contracts
                .Where(c => c.Signal.Contains("EXTREME"))
                .Take(4)
                .Select(c => $"{c.Code} ({c.ZScore52w:+0.0;-0.0}σ {c.Signal})")
                .ToList();
            var pillars = new List<string> { "CFTC COT" };
            if (ctx.Liq != null) pillars.Add($"F&G ({ctx.Liq.FearGreedScore:0})");

            signals.Add(new ConvergenceSignal(
                "conv-cot",
                "Contrarian Positioning Squeeze Watch",
                extremes.Count >= 3 ? "HIGH" : "MEDIUM",
                pillars.Count, pillars,
                $"Speculator crowding at 52W extremes in {string.Join(", ", extremes)}" +
                (ctx.Liq != null ? $" alongside {ctx.Liq.FearGreedRating} sentiment ({ctx.Liq.FearGreedScore:0}/100)." : "."),
                string.Join(", ", ctx.Cot.Contracts.Where(c => c.Signal.Contains("EXTREME")).Take(5).Select(c => c.Code))));
        }

        // 3. Fed Net Liquidity vs Credit Spreads Divergence / Confirmation
        if (ctx.Liq?.NetLiquidity4WChangeBillions != null && ctx.Credit != null)
        {
            double deltaB = ctx.Liq.NetLiquidity4WChangeBillions.Value;
            var pillars = new List<string> { "Fed Net Liquidity", "Credit OAS", "G10 Rates" };
            if (deltaB <= -50 || (hyOas ?? 0) >= 4.5)
            {
                signals.Add(new ConvergenceSignal(
                    "conv-liq-drain",
                    "Macro Liquidity Drain / Financial Tightening",
                    deltaB <= -100 && (hyOas ?? 0) >= 4.5 ? "CRITICAL" : "HIGH",
                    pillars.Count, pillars,
                    $"Fed Net Liquidity shifted {deltaB:+0;-0}B over 4W (TGA ${ctx.Liq.TreasuryTgaBillions:0}B, RRP ${ctx.Liq.ReverseRepoBillions:0}B) with HY OAS at {(hyOas ?? 0) * 100:0}bp ({ctx.Credit.CreditRegime}).",
                    "SPY, QQQ, HYG, TLT, IBIT, DXY"));
            }
            else if (deltaB >= 50 && (hyOas ?? 4.0) <= 3.8)
            {
                signals.Add(new ConvergenceSignal(
                    "conv-liq-expand",
                    "Liquidity Expansion + Tight Credit Tailwind",
                    "POSITIVE",
                    pillars.Count, pillars,
                    $"Fed Net Liquidity expanded +${deltaB:0}B over 4W while HY OAS remains contained at {(hyOas ?? 0) * 100:0}bp — constructive backdrop for risk assets.",
                    "QQQ, SPY, IBIT, XLK, HYG"));
            }
        }

        // 4. Geopolitical CII + Safe-Haven Gold / Polymarket Convergence
        if (ctx.Cii != null && ctx.Cii.CriticalCount > 0)
        {
            var critNames = ctx.Cii.Countries.Where(c => c.Tier == "CRITICAL").Select(c => $"{c.CountryName} ({c.CompositeScore:0})").ToList();
            var gold = ctx.Commod?.Benchmarks.FirstOrDefault(b => b.Symbol == "GC=F");
            var geoPoly = ctx.Poly?.Markets.FirstOrDefault(m => m.Category == "Geopolitics");
            var pillars = new List<string> { "GDELT + CII" };
            if (gold != null) pillars.Add("Gold Spot");
            if (geoPoly != null) pillars.Add("Polymarket");

            signals.Add(new ConvergenceSignal(
                "conv-geo",
                "Sovereign & Geopolitical Tail-Risk Convergence",
                ctx.Cii.CriticalCount >= 3 ? "CRITICAL" : "HIGH",
                pillars.Count, pillars,
                $"Critical CII readings in {string.Join(", ", critNames)}" +
                (gold != null ? $"; Gold at ${gold.Price:N0} ({gold.Change21dPct:+0.0;-0.0}% 21D)" : "") +
                (geoPoly != null ? $"; Top Polymarket risk: \"{geoPoly.Question}\" ({geoPoly.YesProbabilityPct:0}% YES)." : "."),
                "GLD, GC=F, LMT, RTX, NOC, USO, ^VIX"));
        }

        // 5. Sovereign Yield Curve / Carry Divergence
        if (ctx.G10 != null && ctx.G10.Curves.Count >= 4)
        {
            var jp = ctx.G10.Curves.FirstOrDefault(c => c.CountryCode == "JP");
            if (ctx.G10.InvertedCount >= 2 || (jp?.Yield10Y ?? 0) >= 1.2)
            {
                signals.Add(new ConvergenceSignal(
                    "conv-g10",
                    "Global Sovereign Yield & Carry Shift",
                    "MEDIUM",
                    2, new List<string> { "G10 Yield Curves", "FX Carry" },
                    $"US 10Y at {ctx.G10.Us10Y:0.00}% with {ctx.G10.InvertedCount} inverted curves globally" +
                    (jp?.Yield10Y != null ? $"; Japan 10Y JGB at {jp.Yield10Y:0.00}% (vs US {jp.SpreadVsUs10YBps:+0;-0}bp) — watch JPY carry sensitivity." : "."),
                    "TLT, EWJ, FXY, FXE, UUP"));
            }
        }

        board.Signals = signals;
        board.RiskScore = Math.Clamp(score, 5, 95);
        board.DeskPosture = board.RiskScore switch
        {
            <= 35 => "DEFENSIVE / HEDGE",
            <= 48 => "CAUTIOUS / SELECTIVE",
            >= 68 => "CONSTRUCTIVE / RISK-ON",
            _ => "BALANCED / TACTICAL",
        };
        return board;
    }

    public async Task<MorningBriefResult> GenerateMorningBriefAsync(bool useLlm = true, CancellationToken ct = default)
    {
        var ctx = await GatherAllPillarsAsync(ct);
        var conv = EvaluateConvergence(ctx);
        _convCache = (DateTime.UtcNow.AddMinutes(5), conv);

        var todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var structuredMemo = BuildStructuredDeskMemo(ctx, conv, todayStr);

        bool usedLlm = false;
        string finalMarkdown = structuredMemo;

        if (useLlm && _llm != null)
        {
            try
            {
                var prompt =
                    "You are the Chief Macro & Quant Strategist at FeenQR institutional desk. " +
                    "Rewrite and elevate the following live cross-asset telemetry into a tight, institutional Morning Desk Brief " +
                    "(5 concise sections: Executive Verdict, Cross-Stream Convergences, Macro/Rates/Liquidity, Geopolitical & Supply-Chain Risks, Actionable Trade & Hedge Watchlist). " +
                    "Preserve ALL exact numbers, percentages, basis points, and tickers from the telemetry — do not invent any figures.\n\n" +
                    structuredMemo;

                var aiResp = await _llm.GetChatCompletionAsync(prompt);
                if (!string.IsNullOrWhiteSpace(aiResp) && aiResp.Length > 200)
                {
                    finalMarkdown = aiResp.Trim();
                    usedLlm = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "Morning Brief LLM synthesis unavailable; returning deterministic live desk brief");
            }
        }

        return new MorningBriefResult
        {
            GeneratedAtUtc = DateTime.UtcNow,
            Title = $"FeenQR Morning Desk Brief — {todayStr}",
            DeskPosture = conv.DeskPosture,
            RiskScore = conv.RiskScore,
            UsedLlm = usedLlm,
            Markdown = finalMarkdown,
            Convergence = conv,
        };
    }

    public Task<ResearchNoteRecord> SaveBriefToResearchNotesAsync(string title, string markdown, string posture, CancellationToken ct = default)
    {
        return _store.SaveNoteAsync(new ResearchNoteRecord
        {
            Symbol = "MACRO",
            Title = string.IsNullOrWhiteSpace(title) ? $"FeenQR Morning Desk Brief — {DateTime.UtcNow:yyyy-MM-dd}" : title,
            Stance = "MACRO",
            Conviction = posture.Contains("DEFENSIVE") || posture.Contains("RISK-ON") ? "HIGH" : "MEDIUM",
            Tags = new List<string> { "morning-brief", "convergence", "macro-desk" },
            BodyMarkdown = markdown,
        }, ct);
    }

    private static string BuildStructuredDeskMemo(FusedDeskContext ctx, SignalConvergenceBoard conv, string todayStr)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# FeenQR Daily Morning Macro, Quant & Intelligence Brief ({todayStr})");
        sb.AppendLine($"**Desk Posture:** `{conv.DeskPosture}` · **Risk-On Score:** `{conv.RiskScore}/100` · **Generated:** {DateTime.UtcNow:HH:mm} UTC");
        sb.AppendLine();

        sb.AppendLine("## 1. Cross-Stream Signal Convergences");
        if (conv.Signals.Count == 0)
        {
            sb.AppendLine("- No extreme multi-pillar stress convergences triggered; markets operating in normal dispersion regime.");
        }
        else
        {
            foreach (var sig in conv.Signals)
                sb.AppendLine($"- **[{sig.Severity}] {sig.Title}** ({string.Join(" + ", sig.Pillars)}): {sig.Summary} → *Watch:* `{sig.ActionableTickers}`");
        }
        sb.AppendLine();

        sb.AppendLine("## 2. Rates, Credit, Positioning & Fed Liquidity");
        if (ctx.Credit != null)
        {
            var hy = ctx.Credit.Indicators.FirstOrDefault(i => i.SeriesId == "BAMLH0A0HYM2")?.Latest;
            var ig = ctx.Credit.Indicators.FirstOrDefault(i => i.SeriesId == "BAMLC0A0CM")?.Latest;
            var s210 = ctx.Credit.Indicators.FirstOrDefault(i => i.SeriesId == "T10Y2Y")?.Latest;
            sb.AppendLine($"- **US Credit & Curve:** IG OAS `{(ig ?? 0) * 100:0}bp` · HY OAS `{(hy ?? 0) * 100:0}bp` ({ctx.Credit.CreditRegime}) · 2s10s `{(s210 ?? 0) * 100:+0;-0}bp` ({ctx.Credit.CurveRegime}).");
        }
        if (ctx.G10 != null && ctx.G10.Curves.Count > 0)
        {
            var topCurves = string.Join(" · ", ctx.G10.Curves.Take(6).Select(c => $"{c.CountryCode} 10Y `{c.Yield10Y:0.00}%`"));
            sb.AppendLine($"- **G10 Sovereign Yields:** {topCurves} (Inverted: `{ctx.G10.InvertedCount}`).");
        }
        if (ctx.Liq != null)
        {
            sb.AppendLine($"- **Fed Net Liquidity:** `${ctx.Liq.NetLiquidityTrillions:0.00}T` (4W Δ: `{ctx.Liq.NetLiquidity4WChangeBillions:+0;-0}B`, TGA `${ctx.Liq.TreasuryTgaBillions:0}B`, RRP `${ctx.Liq.ReverseRepoBillions:0}B`) · **Sentiment:** `{ctx.Liq.FearGreedScore:0}/100 ({ctx.Liq.FearGreedRating})`.");
        }
        if (ctx.Cot != null && ctx.Cot.Contracts.Count > 0)
        {
            var topZ = string.Join(", ", ctx.Cot.Contracts.OrderByDescending(c => Math.Abs(c.ZScore52w)).Take(5).Select(c => $"{c.Code} `{c.ZScore52w:+0.0;-0.0}σ` ({c.Signal})"));
            sb.AppendLine($"- **CFTC COT Crowdedness ({ctx.Cot.LatestReportDate}):** {topZ}.");
        }
        sb.AppendLine();

        sb.AppendLine("## 3. Geopolitics, Chokepoints, Commodities & Fiscal");
        if (ctx.Cii != null && ctx.Cii.Countries.Count > 0)
        {
            var topRisk = string.Join(", ", ctx.Cii.Countries.Take(5).Select(c => $"{c.CountryName} `{c.CompositeScore:0}` ({c.Tier})"));
            sb.AppendLine($"- **Country Instability Index (CII):** {topRisk}.");
        }
        if (ctx.Choke != null)
        {
            sb.AppendLine($"- **Maritime Chokepoints:** `{ctx.Choke.EnergyShockRegime}` · `{ctx.Choke.GlobalOilFlowAtRiskMbd:0.1} mb/d` at risk (`{ctx.Choke.DisruptedCount}` disrupted, `{ctx.Choke.StressedCount}` stressed).");
        }
        if (ctx.Commod != null)
        {
            var ratios = string.Join(" · ", ctx.Commod.MacroRatios.Select(r => $"{r.Name} `{r.Value:0.0}`"));
            sb.AppendLine($"- **Physicals & Food:** FAO Food Index `{ctx.Commod.LatestFao?.FoodIndex:0.0}` (YoY `{ctx.Commod.FaoYoYPct:+0.0;-0.0}%`) · {ratios}.");
        }
        if (ctx.Gov != null)
        {
            sb.AppendLine($"- **US Fiscal & Tariffs:** Public Debt `${ctx.Gov.TotalPublicDebtTrillions:0.00}T` (30D Δ `{ctx.Gov.Debt30dChangeBillions:+0;-0}B`) · Monthly Customs/Tariffs `${ctx.Gov.LatestMonthlyTariffsBillions:0.00}B` (FYTD `${ctx.Gov.FytdTariffsBillions:0.0}B`).");
        }
        sb.AppendLine();

        sb.AppendLine("## 4. Top Market Catalysts, Wire Spikes & Prediction Odds");
        if (conv.TopVelocityTopics.Count > 0)
            sb.AppendLine($"- **Headline Velocity Spikes:** {string.Join(" · ", conv.TopVelocityTopics)}");
        if (ctx.Poly != null && ctx.Poly.Markets.Count > 0)
        {
            foreach (var m in ctx.Poly.Markets.Take(4))
                sb.AppendLine($"- **Polymarket [{m.Category}]:** {m.Question} → **`{m.YesProbabilityPct:0}% YES`** (`${m.Volume24hUsd / 1e6:0.00}M` 24h vol)");
        }
        if (ctx.Sec8K != null && ctx.Sec8K.Events.Count > 0)
        {
            foreach (var ev in ctx.Sec8K.Events.Take(5))
                sb.AppendLine($"- **SEC 8-K [{ev.Ticker}]:** {ev.CompanyName} — Items `{string.Join(",", ev.ItemCodes)}` ({ev.PrimaryCategory}, {ev.FiledDate})");
        }

        return sb.ToString();
    }
}

internal static class EnergyBenchExtensions
{
    public static double priceOrFallback(this EnergyShippingBetaRow b) => b.Price;
}
