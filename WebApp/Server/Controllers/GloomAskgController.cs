using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Core;
using QuantResearchAgent.Services;
using Server.Services;

namespace WebApp.Server.Controllers;

[ApiController]
public class GloomAskgController : ControllerBase
{
    private readonly FeenRAGenticService? _feenService;
    private readonly QuantBacktestEngine? _backtestEngine;
    private readonly QuantOptionsEngine? _optionsEngine;
    private readonly QuantFundamentalEngine? _fundamentalEngine;
    private readonly QuantGlobalMacroEngine? _globalMacroEngine;
    private readonly QuantCrossSectionalEngine? _crossSectionalEngine;
    private readonly QuantPortfolioBacktestEngine? _portfolioBacktestEngine;
    private readonly QuantRegimeMonteCarloEngine? _regimeMcEngine;
    private readonly QuantMarketsCreditEngine? _marketsCreditEngine;
    private readonly QuantPositioningRatesEngine? _positioningEngine;
    private readonly QuantGlobalIntelEngine? _globalIntelEngine;
    private readonly QuantSupplyChainGovEngine? _supplyGovEngine;
    private readonly QuantMorningBriefEngine? _morningBriefEngine;
    private readonly QuantExtendedIntelEngine? _extendedIntelEngine;
    private readonly QuantResearchStore? _researchStore;
    private readonly FactorModelService? _factorModelService;
    private readonly CointegrationService? _cointegrationService;
    private readonly AdvancedRiskService? _riskService;
    private readonly AdvancedOptimizationService? _optimizationService;
    private readonly TechnicalAnalysisService? _technicalService;
    private readonly ILogger<GloomAskgController> _logger;

    private static readonly ConcurrentDictionary<string, PersistedConversation> FallbackConversations = new();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "I", "A", "AN", "THE", "AND", "OR", "FOR", "ON", "IN", "OF", "TO", "IS", "AT", "BY", "AS", "VS", "WITH", "FROM",
        "RUN", "TEST", "SHOW", "GIVE", "TELL", "WHAT", "HOW", "WHY", "ARE", "CAN", "YOU", "MY", "ME", "OUR", "THIS", "THAT",
        "VAR", "CVAR", "HRP", "RSI", "SMA", "EMA", "GEX", "MACD", "ETF", "GDP", "CPI", "FED", "FOMC", "API", "PDF", "URL",
        "LLM", "AI", "ML", "RL", "US", "EU", "UK", "FF3", "FF4", "FF5", "IV", "OI", "DTE", "ATM", "OTM", "ITM", "CAGR",
        "BUY", "SELL", "LONG", "SHORT", "CALL", "PUT", "PUTS", "CALLS", "RISK", "PAIR", "PAIRS", "HIGH", "LOW", "MAX", "MIN",
        "DAYS", "YEAR", "YEARS", "MONTH", "WEEK", "OVER", "BELOW", "ABOVE", "STOP", "LOSS", "PROFIT", "BETA", "ALPHA", "SHARPE"
    };

    public GloomAskgController(IServiceProvider services, ILogger<GloomAskgController> logger)
    {
        _feenService = services.GetService<FeenRAGenticService>();
        _backtestEngine = services.GetService<QuantBacktestEngine>();
        _optionsEngine = services.GetService<QuantOptionsEngine>();
        _fundamentalEngine = services.GetService<QuantFundamentalEngine>();
        _globalMacroEngine = services.GetService<QuantGlobalMacroEngine>();
        _crossSectionalEngine = services.GetService<QuantCrossSectionalEngine>();
        _portfolioBacktestEngine = services.GetService<QuantPortfolioBacktestEngine>();
        _regimeMcEngine = services.GetService<QuantRegimeMonteCarloEngine>();
        _marketsCreditEngine = services.GetService<QuantMarketsCreditEngine>();
        _positioningEngine = services.GetService<QuantPositioningRatesEngine>();
        _globalIntelEngine = services.GetService<QuantGlobalIntelEngine>();
        _supplyGovEngine = services.GetService<QuantSupplyChainGovEngine>();
        _morningBriefEngine = services.GetService<QuantMorningBriefEngine>();
        _extendedIntelEngine = services.GetService<QuantExtendedIntelEngine>();
        _researchStore = services.GetService<QuantResearchStore>();
        _factorModelService = services.GetService<FactorModelService>();
        _cointegrationService = services.GetService<CointegrationService>();
        _riskService = services.GetService<AdvancedRiskService>();
        _optimizationService = services.GetService<AdvancedOptimizationService>();
        _technicalService = services.GetService<TechnicalAnalysisService>();
        _logger = logger;
    }

    public class AskgSessionStartRequest
    {
        [JsonPropertyName("manifestHash")]
        public string? ManifestHash { get; set; }
    }

    public class AskgTurnContext
    {
        [JsonPropertyName("symbol")]
        public string? Symbol { get; set; }

        [JsonPropertyName("paneId")]
        public string? PaneId { get; set; }

        [JsonPropertyName("query")]
        public string? Query { get; set; }
    }

    public class AskgTurnRequest
    {
        [JsonPropertyName("turnId")]
        public string TurnId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonPropertyName("conversationId")]
        public string? ConversationId { get; set; }

        [JsonPropertyName("input")]
        public string Input { get; set; } = string.Empty;

        [JsonPropertyName("context")]
        public AskgTurnContext? Context { get; set; }
    }

    [HttpPost("/api/askg/session")]
    public IActionResult StartSession([FromBody] AskgSessionStartRequest? request)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        return Ok(new
        {
            protocolVersion = 1,
            sessionId,
            manifestHash = request?.ManifestHash ?? "feenqr-local",
            serverTools = new object[]
            {
                new { name = "quant.backtest", description = "Run walk-forward strategy backtest and tearsheet" },
                new { name = "quant.options_gex", description = "Compute live Black-Scholes Greeks, GEX, Max Pain, and IV Skew" },
                new { name = "quant.dcf", description = "Run 2-stage UFCF DCF, Reverse DCF, live CAPM WACC & Piotroski/Altman forensics" },
                new { name = "quant.global_macro", description = "Fetch live World Bank GDP, inflation, unemployment, debt & trade stats across 200+ countries" },
                new { name = "quant.factor_ic", description = "Run BQuant cross-sectional Rank IC, ICIR, factor decay & Q5-Q1 spread" },
                new { name = "quant.portfolio_backtest", description = "Run multi-asset Momentum Top-K, Risk Parity or Pairs Stat-Arb walk-forward backtest" },
                new { name = "quant.regime_corr", description = "Compute cross-asset correlation matrix, live market regimes & macro shock beta impacts" },
                new { name = "quant.credit_rates", description = "Fetch live FRED IG/HY/CCC credit OAS spreads, Treasury par curve & SOFR" },
                new { name = "quant.sec_intel", description = "Fetch live SEC EDGAR Form 4 insider filings & audited XBRL GAAP financials" },
                new { name = "quant.factor_model", description = "Run Fama-French 3/5-Factor and Carhart 4-Factor regressions" },
                new { name = "quant.cointegration", description = "Run Engle-Granger cointegration, hedge ratio, and spread half-life" },
                new { name = "quant.risk_var", description = "Compute Monte Carlo / Historical VaR and CVaR" },
                new { name = "quant.optimize", description = "Run Risk Parity and Hierarchical Risk Parity (HRP) optimization" },
                new { name = "quant.technical", description = "Run multi-indicator technical analysis scan" },
                new { name = "quant.research_notes", description = "Recall persisted research notes and investment theses from server store" },
            },
            acceptedTools = Array.Empty<string>(),
            rejectedTools = Array.Empty<object>(),
            limits = new
            {
                requestsPerMinute = 60,
                turnsPerDay = 1000,
                turnsRemainingToday = 1000,
                maxToolCallsPerTurn = 10,
                turnWallClockMs = 120000,
                clientToolTimeoutMs = 30000
            },
            tier = "pro",
            model = "feenqr-ragentic",
            promptVersion = "2",
            expiresAt = DateTime.UtcNow.AddHours(12).ToString("O"),
            capabilities = new { feedback = 1, followUps = 1 }
        });
    }

    [HttpPost("/api/askg/session/{sessionId}/turn")]
    public async Task RunTurn(string sessionId, [FromBody] AskgTurnRequest request, CancellationToken ct)
    {
        Response.StatusCode = 200;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";

        var turnId = string.IsNullOrWhiteSpace(request.TurnId) ? Guid.NewGuid().ToString("N") : request.TurnId;
        var conversationId = string.IsNullOrWhiteSpace(request.ConversationId) ? Guid.NewGuid().ToString("N") : request.ConversationId;
        var titleFallback = string.IsNullOrWhiteSpace(request.Input) ? "FeenBot" : request.Input;

        if (_researchStore != null)
        {
            await _researchStore.AppendMessageAsync(conversationId, titleFallback, "user", request.Input, ct);
        }
        else
        {
            var conv = FallbackConversations.GetOrAdd(conversationId, id => new PersistedConversation
            {
                Id = id,
                Title = titleFallback.Length > 48 ? titleFallback[..48] + "..." : titleFallback
            });
            conv.Messages.Add(new PersistedChatMessage { Role = "user", Text = request.Input, Timestamp = DateTime.UtcNow });
            conv.UpdatedAt = DateTime.UtcNow;
        }

        int seq = 1;
        await WriteSseEventAsync("session", new
        {
            seq = seq++,
            type = "session",
            sessionId,
            turnId,
            model = "feenqr-ragentic",
            promptVersion = "2",
            conversationId
        }, ct);

        var activeSymbol = request.Context?.Symbol?.Trim().ToUpperInvariant();
        var tickers = ExtractTickers(request.Input, activeSymbol);
        var primaryTicker = tickers.FirstOrDefault() ?? "NVDA";

        // ── Execute real C# Quant Engine tools when intent matches ───────────
        var toolOutputs = new List<string>();
        int toolRef = 1;
        var lower = request.Input.ToLowerInvariant();

        // 1. Walk-Forward Backtest (Multi-Asset / Pairs vs Single-Stock)
        if (_portfolioBacktestEngine != null && MatchesAny(lower, "pairs backtest", "pairs stat", "stat arb", "stat-arb", "momentum rotation", "top-k", "portfolio backtest"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-pbt-{Guid.NewGuid():N}"[..16];
            try
            {
                var strat = MatchesAny(lower, "pairs", "stat arb", "stat-arb") ? "pairs_stat_arb"
                    : lower.Contains("risk parity") ? "inverse_vol_parity"
                    : "momentum_top_k";
                var syms = tickers.Count >= 2 ? tickers : (strat == "pairs_stat_arb" ? new List<string> { "XOM", "CVX" } : new List<string> { "NVDA", "MSFT", "AAPL", "AMZN", "META", "GLD", "TLT" });
                var res = await _portfolioBacktestEngine.RunAsync(new PortfolioBacktestRequest { Symbols = syms, Strategy = strat }, ct);
                sw.Stop();
                var md = $"### BQuant Multi-Asset Backtest: {res.Summary}\n" +
                         $"| Metric | Value |\n|---|---|\n" +
                         $"| Period | {res.StartDate} → {res.EndDate} ({res.TradingDays}d) |\n" +
                         $"| Total Return / CAGR | {res.TotalReturnPct:+0.00;-0.00}% / {res.CagrPct:+0.00;-0.00}% (SPY: {res.BenchmarkReturnPct:+0.00;-0.00}%) |\n" +
                         $"| Sharpe / Sortino / Calmar | {res.SharpeRatio:0.00} / {res.SortinoRatio:0.00} / {res.CalmarRatio:0.00} |\n" +
                         $"| Max Drawdown / Ann. Vol | {res.MaxDrawdownPct:0.00}% / {res.AnnualizedVolPct:0.0}% |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.portfolio_backtest", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["strategy"] = res.Strategy, ["universe"] = string.Join(",", res.Universe) },
                    $"Ret {res.TotalReturnPct:+0.0;-0.0}%, Sharpe {res.SharpeRatio:0.00}, MaxDD {res.MaxDrawdownPct:0.0}%", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.portfolio_backtest", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbols"] = string.Join(",", tickers) }, ex.Message, toolRef++, ct);
            }
        }
        else if (_backtestEngine != null && MatchesAny(lower, "backtest", "tearsheet", "golden cross", "sma crossover", "ema crossover", "rsi mean reversion", "bollinger", "simulate strategy"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-bt-{Guid.NewGuid():N}"[..16];
            try
            {
                var btReq = new BacktestRequest { Symbol = primaryTicker, Prompt = request.Input, Range = "2y" };
                var res = await _backtestEngine.RunAsync(btReq, ct);
                sw.Stop();
                var md = $"### Backtest Tearsheet: {res.StrategySummary}\n" +
                         $"| Metric | Value |\n|---|---|\n" +
                         $"| Period | {res.StartDate} → {res.EndDate} ({res.TradingDays} trading days) |\n" +
                         $"| Total Return | {res.TotalReturnPct:+0.00;-0.00}% (Benchmark B&H: {res.BenchmarkReturnPct:+0.00;-0.00}%, Alpha: {res.ExcessReturnPct:+0.00;-0.00}%) |\n" +
                         $"| CAGR / Ann. Vol | {res.CagrPct:+0.00;-0.00}% / {res.AnnualizedVolPct:0.00}% |\n" +
                         $"| Sharpe / Sortino / Calmar | {res.SharpeRatio:0.00} / {res.SortinoRatio:0.00} / {res.CalmarRatio:0.00} |\n" +
                         $"| Max Drawdown | {res.MaxDrawdownPct:0.00}% ({res.MaxDrawdownDurationDays}d) |\n" +
                         $"| Trades / Win Rate / PF | {res.TotalTrades} / {res.WinRatePct:0.0}% / {res.ProfitFactor:0.00} |\n" +
                         $"| Final Equity ($100k start) | ${res.FinalEquity:N2} (Costs: ${res.TotalCosts:N2}) |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.backtest", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = res.Symbol, ["strategy"] = res.Strategy },
                    $"{res.StrategySummary}: Return {res.TotalReturnPct:+0.0;-0.0}%, Sharpe {res.SharpeRatio:0.00}", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.backtest", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 2. Options Greeks, GEX, Max Pain & IV Skew
        if (_optionsEngine != null && MatchesAny(lower, "gex", "gamma exposure", "max pain", "options greeks", "iv skew", "iv smile", "call wall", "put wall", "zero gamma", "options analytics"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-opt-{Guid.NewGuid():N}"[..16];
            try
            {
                var res = await _optionsEngine.AnalyzeChainAsync(primaryTicker, null, ct);
                sw.Stop();
                var md = $"### Live Options Analytics: {res.Symbol} (Expiry {res.SelectedExpirationDate}, {res.DaysToExpiration} DTE)\n" +
                         $"| Metric | Value |\n|---|---|\n" +
                         $"| Spot Price | ${res.SpotPrice:N2} |\n" +
                         $"| Net Dealer GEX | {res.TotalNetGexMillions:+0.00;-0.00}M (Call: +{res.TotalCallGexMillions:0.00}M, Put: {res.TotalPutGexMillions:0.00}M) |\n" +
                         $"| Zero-Gamma Flip | ${res.ZeroGammaLevel:N2} |\n" +
                         $"| Call Wall / Put Wall | ${res.CallWallStrike:N2} / ${res.PutWallStrike:N2} |\n" +
                         $"| Max Pain Strike | ${res.MaxPainStrike:N2} |\n" +
                         $"| ATM IV / 25Δ Skew | {res.AtmIvPct:0.0}% / {res.Skew25DeltaPct:+0.0;-0.0}% |\n" +
                         $"| Put/Call OI & Vol Ratio | {res.PutCallOiRatio:0.00} / {res.PutCallVolumeRatio:0.00} |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.options_gex", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = res.Symbol, ["expiry"] = res.SelectedExpirationDate },
                    $"Net GEX {res.TotalNetGexMillions:+0.00;-0.00}M, Max Pain ${res.MaxPainStrike:N2}, ATM IV {res.AtmIvPct:0.0}%", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.options_gex", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 3. Institutional 2-Stage DCF, Reverse DCF & Accounting Forensics
        if (_fundamentalEngine != null && MatchesAny(lower, "dcf", "intrinsic value", "fair value", "reverse dcf", "pricing in", "piotroski", "altman", "z-score", "f-score", "roic", "wacc", "undervalued", "overvalued", "fundamental analysis"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-dcf-{Guid.NewGuid():N}"[..16];
            try
            {
                var res = await _fundamentalEngine.RunWorkbenchAsync(new DcfWorkbenchRequest { Symbol = primaryTicker }, ct);
                sw.Stop();
                var md = $"### Institutional Valuation & Forensics: {res.Symbol} ({res.CompanyName})\n" +
                         $"| Metric | Value |\n|---|---|\n" +
                         $"| Spot Price | ${res.CurrentPrice:N2} |\n" +
                         $"| Blended Fair Value (Gordon / Exit) | ${res.BlendedFairValue:N2} (${res.FairValueGordon:N2} / ${res.FairValueExitMultiple:N2}) |\n" +
                         $"| Upside / Buy Below (15% MoS) | {res.UpsidePct:+0.0;-0.0}% / ${res.BuyBelowPrice:N2} ({res.Verdict}) |\n" +
                         $"| Reverse DCF Implied 5Y FCF CAGR | {(res.ReverseDcfImpliedCagrPct.HasValue ? $"{res.ReverseDcfImpliedCagrPct:0.0}%/yr" : "N/A")} (Base Assumption: {res.AppliedFcfGrowthPct:0.0}%) |\n" +
                         $"| CAPM WACC (Live 10Y Rf={res.Wacc.RiskFreeRatePct:0.00}%, β={res.Wacc.Beta:0.00}) | {res.Wacc.AppliedWaccPct:0.00}% |\n" +
                         $"| ROIC / ROIC–WACC Spread | {(res.Forensics.RoicPct.HasValue ? $"{res.Forensics.RoicPct:0.0}% ({res.Forensics.RoicWaccSpreadPct:+0.0;-0.0}%)" : "N/A")} |\n" +
                         $"| Piotroski F-Score / Altman Z-Score | {res.Forensics.PiotroskiScore}/9 ({res.Forensics.PiotroskiRating}) · Z={(res.Forensics.AltmanZScore.HasValue ? $"{res.Forensics.AltmanZScore:0.00}" : "N/A")} ({res.Forensics.AltmanZone}) |\n" +
                         $"| Sloan Accruals / FCF Conversion | {(res.Forensics.SloanAccrualsRatioPct.HasValue ? $"{res.Forensics.SloanAccrualsRatioPct:0.00}%" : "N/A")} ({res.Forensics.AccrualsQuality}) · {(res.Forensics.FcfConversionPct.HasValue ? $"{res.Forensics.FcfConversionPct:0}%" : "N/A")} |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.dcf", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = res.Symbol, ["wacc"] = res.Wacc.AppliedWaccPct },
                    $"FV ${res.BlendedFairValue:N2} ({res.UpsidePct:+0.0;-0.0}%), Reverse CAGR {res.ReverseDcfImpliedCagrPct:0.0}%, F-Score {res.Forensics.PiotroskiScore}/9", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.dcf", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 3b. Global Macro Country Scorecard / Comparison (World Bank WDI)
        if (_globalMacroEngine != null && MatchesAny(lower, "gdp", "inflation", "unemployment", "economic stats", "economy of", "macro stats", "debt to gdp", "world bank"))
        {
            var mentionedCountries = ExtractCountries(lower);
            if (mentionedCountries.Count > 0)
            {
                var sw = Stopwatch.StartNew();
                var toolCallId = $"quant-mac-{Guid.NewGuid():N}"[..16];
                try
                {
                    if (mentionedCountries.Count == 1)
                    {
                        var sc = await _globalMacroEngine.GetCountryScorecardAsync(mentionedCountries[0], ct);
                        sw.Stop();
                        var rows = string.Join("\n", sc.Metrics.Where(m => m.LatestValue.HasValue).Select(m =>
                            $"| {m.Name} | {(m.Unit == "USD" ? $"${m.LatestValue / (m.Id == "NY.GDP.MKTP.CD" ? 1e12 : 1):N2}{(m.Id == "NY.GDP.MKTP.CD" ? "T" : "")}" : $"{m.LatestValue:0.00}%")} | {m.LatestYear} |"));
                        toolOutputs.Add($"### Global Macro Scorecard: {sc.CountryName} ({sc.CountryCode})\n| Indicator | Latest | Year |\n|---|---|---|\n{rows}");
                        await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.global_macro", "ok", sw.ElapsedMilliseconds,
                            new Dictionary<string, object?> { ["country"] = sc.CountryCode },
                            $"Fetched {sc.Metrics.Count(m => m.LatestValue.HasValue)} World Bank indicators for {sc.CountryName}", toolRef++, ct);
                    }
                    else
                    {
                        var ind = lower.Contains("inflation") || lower.Contains("cpi") ? "FP.CPI.TOTL.ZG"
                            : lower.Contains("unemployment") ? "SL.UEM.TOTL.ZS"
                            : lower.Contains("debt") ? "GC.DOD.TOTL.GD.ZS"
                            : "NY.GDP.MKTP.KD.ZG";
                        var cmp = await _globalMacroEngine.CompareCountriesAsync(mentionedCountries, ind, ct);
                        sw.Stop();
                        var rows = string.Join("\n", cmp.Countries.Select(c =>
                            $"| {c.Code} · {c.Name} | {(c.LatestValue.HasValue ? $"{c.LatestValue:0.00}{(cmp.Unit == "%" ? "%" : "")}" : "—")} | {c.LatestYear} |"));
                        toolOutputs.Add($"### Global Macro Comparison: {cmp.IndicatorName}\n| Country | Latest | Year |\n|---|---|---|\n{rows}");
                        await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.global_macro", "ok", sw.ElapsedMilliseconds,
                            new Dictionary<string, object?> { ["countries"] = string.Join(",", mentionedCountries), ["indicator"] = cmp.IndicatorId },
                            $"Compared {cmp.Countries.Count} economies on {cmp.IndicatorName}", toolRef++, ct);
                    }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.global_macro", "error", sw.ElapsedMilliseconds,
                        new Dictionary<string, object?> { ["countries"] = string.Join(",", mentionedCountries) }, ex.Message, toolRef++, ct);
                }
            }
        }

        // 3c. BQuant Cross-Sectional Factor IC Lab
        if (_crossSectionalEngine != null && MatchesAny(lower, "rank ic", "factor ic", "information coefficient", "cross-sectional", "quantile spread", "q5", "alpha factor"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-ic-{Guid.NewGuid():N}"[..16];
            try
            {
                var factor = lower.Contains("low vol") || lower.Contains("volatility") ? "low_volatility"
                    : lower.Contains("reversal") ? "short_reversal"
                    : lower.Contains("trend") ? "trend_strength"
                    : "momentum_12_1";
                var res = await _crossSectionalEngine.RunFactorResearchAsync(new FactorIcRequest { Factor = factor, Symbols = tickers.Count >= 5 ? tickers : null }, ct);
                sw.Stop();
                var rows = string.Join("\n", res.AllFactors.Select(f =>
                    $"| {f.FactorName} | {f.MeanRankIc:0.0000} | {f.Icir:0.00} | {f.TStat:0.00} | {f.LongShortAnnPct:+0.0;-0.0}% |"));
                var longs = string.Join(", ", res.LatestRankings.Where(r => r.Quintile == 5).Select(r => r.Symbol));
                var shorts = string.Join(", ", res.LatestRankings.Where(r => r.Quintile == 1).Select(r => r.Symbol));
                toolOutputs.Add($"### BQuant Cross-Sectional Factor IC ({res.UniverseSize} Stocks, {res.RebalancePeriods} Rebalance Periods)\n" +
                                $"| Factor | Mean Rank IC | ICIR | t-Stat | Q5−Q1 Ann% |\n|---|---|---|---|---|\n{rows}\n\n" +
                                $"**Live {res.SelectedFactorName} Basket** — Long Q5: `{longs}` | Short Q1: `{shorts}`");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.factor_ic", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["factor"] = res.SelectedFactor, ["universe"] = res.UniverseSize },
                    $"IC={res.MeanRankIc:0.000}, ICIR={res.Icir:0.00}, Q5−Q1={res.LongShortTotalPct:+0.0;-0.0}%", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.factor_ic", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3d. Cross-Asset Correlation Matrix & Market Regimes
        if (_regimeMcEngine != null && MatchesAny(lower, "correlation matrix", "cross-asset", "market regime", "regimes for", "macro shock"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-reg-{Guid.NewGuid():N}"[..16];
            try
            {
                var syms = tickers.Count >= 2 ? tickers : null;
                var res = await _regimeMcEngine.RunRegimeAndCorrelationAsync(new RegimeCorrelationRequest { Symbols = syms }, ct);
                sw.Stop();
                var rows = string.Join("\n", res.Regimes.Select(r =>
                    $"| {r.Symbol} | ${r.LastPrice:N2} | {r.Ret63dPct:+0.0;-0.0}% | {r.AnnVolPct:0.0}% | {r.BetaToSpy:0.00} | {r.Regime} | {r.ShockImpactPct:+0.0;-0.0}% |"));
                toolOutputs.Add($"### Cross-Asset Regimes & Shock Sensitivity (Avg Pairwise ρ={res.AvgPairwiseCorrelation:0.00}, Shock: {res.ShockName})\n" +
                                $"| Asset | Last | 63D% | Vol% | β(SPY) | Regime | Shock Impact |\n|---|---|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.regime_corr", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["assets"] = res.Symbols.Count },
                    $"Avg ρ={res.AvgPairwiseCorrelation:0.00} across {res.Symbols.Count} assets", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.regime_corr", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3e. Credit Spreads & Treasury Curve (FRED OAS)
        if (_marketsCreditEngine != null && MatchesAny(lower, "credit spread", "high yield oas", "hy oas", "ig oas", "2s10s", "yield curve", "sofr", "tips real yield"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-crd-{Guid.NewGuid():N}"[..16];
            try
            {
                var brd = await _marketsCreditEngine.GetCreditAndRatesAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", brd.Indicators.Where(i => i.Latest.HasValue).Select(i =>
                    $"| {i.SeriesId} | {i.Name} | {i.Latest:0.00}% | {(i.Percentile5Y.HasValue ? $"{i.Percentile5Y:0}th" : "—")} |"));
                toolOutputs.Add($"### Live Credit Spreads & Rates ({brd.CreditRegime} · Curve: {brd.CurveRegime})\n| Series | Indicator | Latest | 5Y Pctl |\n|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.credit_rates", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["creditRegime"] = brd.CreditRegime },
                    $"{brd.CreditRegime} · {brd.CurveRegime}", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.credit_rates", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3f. SEC EDGAR Insider Form 4 & XBRL Intelligence
        if (_marketsCreditEngine != null && MatchesAny(lower, "form 4", "insider filing", "insider trading", "sec xbrl", "xbrl revenue", "13d", "13g"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-sec-{Guid.NewGuid():N}"[..16];
            try
            {
                var sec = await _marketsCreditEngine.GetSecIntelligenceAsync(primaryTicker, ct);
                sw.Stop();
                var xRows = string.Join("\n", sec.XbrlFinancials.Select(x =>
                    $"| FY{x.FiscalYear} | ${(x.RevenueBillions ?? 0):0.00}B | ${(x.OperatingIncomeBillions ?? 0):0.00}B | ${(x.NetIncomeBillions ?? 0):0.00}B |"));
                toolOutputs.Add($"### SEC EDGAR Intelligence: {sec.Symbol} ({sec.EntityName}, CIK {sec.Cik})\n" +
                                $"- **90D Form 4 Insider Filings**: {sec.Form4Count90d} · **Form 144**: {sec.Form144Count90d} · **13D/G**: {sec.Activist13DGCount}\n\n" +
                                $"| FY | XBRL Revenue | Op Income | Net Income |\n|---|---|---|---|\n{xRows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.sec_intel", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = sec.Symbol, ["cik"] = sec.Cik },
                    $"Form 4 (90d): {sec.Form4Count90d}, XBRL years: {sec.XbrlFinancials.Count}", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.sec_intel", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 3g. CFTC Commitments of Traders (COT) Crowded Positioning
        if (_positioningEngine != null && MatchesAny(lower, "cot ", "cftc", "commitments of traders", "leveraged funds", "managed money", "crowded positioning", "speculator positioning"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-cot-{Guid.NewGuid():N}"[..16];
            try
            {
                var cot = await _positioningEngine.GetCotPositioningAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", cot.Contracts.Take(12).Select(c =>
                    $"| {c.Code} ({c.AssetClass}) | {c.SpecNet:+#,##0;-#,##0;0} | {c.WowNetChange:+#,##0;-#,##0;0} | {c.Percentile52w:0}% | {c.ZScore52w:+0.00;-0.00}σ | {c.Signal} |"));
                toolOutputs.Add($"### CFTC Commitments of Traders (As of {cot.LatestReportDate})\n" +
                                $"- **Extreme Longs**: {cot.ExtremeLongCount} · **Extreme Shorts**: {cot.ExtremeShortCount}\n\n" +
                                $"| Contract | Spec Net | WoW Δ | 52W %ile | 52W Z | Signal |\n|---|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.cot", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["reportDate"] = cot.LatestReportDate },
                    $"{cot.Contracts.Count} contracts, {cot.ExtremeLongCount} extreme long / {cot.ExtremeShortCount} extreme short", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.cot", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3h. G10 Sovereign Yield Curves & Carry Spreads
        if (_positioningEngine != null && MatchesAny(lower, "g10 yield", "sovereign yield", "jgb", "bund", "gilt", "carry spread", "global yield curve", "ecb yield"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-g10-{Guid.NewGuid():N}"[..16];
            try
            {
                var g10 = await _positioningEngine.GetG10YieldCurvesAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", g10.Curves.Select(c =>
                    $"| {c.CountryCode} ({c.Currency}) | {(c.Yield2Y?.ToString("0.00") ?? c.YieldShort?.ToString("0.00") ?? "—")}% | {(c.Yield10Y?.ToString("0.00") ?? "—")}% | {(c.Slope10s2sBps.HasValue ? $"{c.Slope10s2sBps:+0;-0}bp" : "—")} | {(c.SpreadVsUs10YBps.HasValue ? $"{c.SpreadVsUs10YBps:+0;-0}bp" : "—")} |"));
                toolOutputs.Add($"### G10 Sovereign Yield Curves (US 10Y: {g10.Us10Y:0.00}%, Inverted: {g10.InvertedCount})\n" +
                                $"| Market | Short/2Y | 10Y | Slope | vs US 10Y |\n|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.g10_yields", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["us10y"] = g10.Us10Y },
                    $"{g10.Curves.Count} sovereign curves, {g10.InvertedCount} inverted", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.g10_yields", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3i. Live SEC 8-K Material Event Wire & Fed Net Liquidity
        if (_positioningEngine != null && MatchesAny(lower, "8-k", "8k ", "material event", "sec wire"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-8k-{Guid.NewGuid():N}"[..16];
            try
            {
                var wire = await _positioningEngine.GetSec8KEventWireAsync(12, "HIGH", ct);
                sw.Stop();
                var rows = string.Join("\n", wire.Events.Select(e =>
                    $"| {e.Ticker} | {e.CompanyName} | {string.Join(",", e.ItemCodes)} | {e.PrimaryCategory} | {e.FiledDate} |"));
                toolOutputs.Add($"### Live SEC Form 8-K Material Event Wire ({wire.HighMaterialityCount} High-Materiality)\n" +
                                $"| Ticker | Company | Items | Category | Filed |\n|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.sec_8k", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["count"] = wire.TotalCount },
                    $"{wire.TotalCount} filings ({wire.HighMaterialityCount} high-materiality)", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.sec_8k", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_positioningEngine != null && MatchesAny(lower, "net liquidity", "tga", "reverse repo", "rrp", "fear and greed", "fear & greed", "financial stress", "nfci", "stlfsi"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-liq-{Guid.NewGuid():N}"[..16];
            try
            {
                var liq = await _positioningEngine.GetSentimentLiquidityAsync(ct);
                sw.Stop();
                toolOutputs.Add($"### Sentiment, Financial Stress & Fed Net Liquidity\n" +
                                $"- **Fear & Greed**: {liq.FearGreedScore:0.0}/100 ({liq.FearGreedRating}) — _{liq.FearGreedSource}_\n" +
                                $"- **Fed Net Liquidity**: ${liq.NetLiquidityTrillions:0.000}T (4W Δ: {liq.NetLiquidity4WChangeBillions:+0.0;-0.0}B · **{liq.LiquidityRegime}**)\n" +
                                $"- **Fed Assets (WALCL)**: ${liq.FedAssetsTrillions:0.00}T · **TGA**: ${liq.TreasuryTgaBillions:0.0}B · **ON RRP**: ${liq.ReverseRepoBillions:0.0}B\n" +
                                $"- **STLFSI4**: {liq.StlFinancialStress:0.000} · **Chicago NFCI**: {liq.ChicagoNfci:0.000}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.net_liquidity", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["regime"] = liq.LiquidityRegime },
                    $"F&G {liq.FearGreedScore:0}, NetLiq ${liq.NetLiquidityTrillions:0.00}T", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.net_liquidity", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3j. Global Intel Wire, Country Risk (CII), OFAC & Polymarket Odds
        if (_globalIntelEngine != null && MatchesAny(lower, "country risk", "instability index", "cii ", "geopolitical risk", "gdelt", "sovereign risk"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-cii-{Guid.NewGuid():N}"[..16];
            try
            {
                var cii = await _globalIntelEngine.GetCountryRiskAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", cii.Countries.Take(10).Select(c =>
                    $"| {c.CountryCode} ({c.CountryName}) | {c.CompositeScore:0.0} | {c.Tier} | {c.GdeltArticleCount24h} | {(c.EtfAnnVolPct.HasValue ? $"{c.EtfAnnVolPct:0.0}%" : "—")} | {c.OfacEntityCount} |"));
                toolOutputs.Add($"### Global Country Instability Index (CII) — Critical: {cii.CriticalCount}, Elevated: {cii.ElevatedCount}\n" +
                                $"| Country | Score | Tier | GDELT 24h | ETF Vol | OFAC Hits |\n|---|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.country_risk", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["critical"] = cii.CriticalCount },
                    $"Top risk: {cii.HighestRiskCountry}", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.country_risk", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_globalIntelEngine != null && MatchesAny(lower, "ofac", "sanction", "sdn list", "sanctioned"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-ofac-{Guid.NewGuid():N}"[..16];
            try
            {
                var ofacQuery = Regex.Replace(request.Input, @"\b(check|search|screen|ofac|sanctions?|sdn|list|for|is|are)\b", "", RegexOptions.IgnoreCase).Trim();
                var ofac = await _globalIntelEngine.SearchOfacAsync(ofacQuery.Length >= 2 ? ofacQuery : null, null, 12, ct);
                sw.Stop();
                var rows = string.Join("\n", ofac.Matches.Take(10).Select(m => $"| {m.Name} | {m.SdnType} | {m.Program} |"));
                toolOutputs.Add($"### US Treasury OFAC SDN Screener ({ofac.MatchCount:N0} matches of {ofac.TotalIndexedEntities:N0} entities)\n" +
                                $"| Entity / Individual | Type | Program |\n|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.ofac", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["query"] = ofacQuery },
                    $"{ofac.MatchCount} matches", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.ofac", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_globalIntelEngine != null && MatchesAny(lower, "polymarket", "prediction market", "betting odds", "event odds", "fed cut odds", "recession odds"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-poly-{Guid.NewGuid():N}"[..16];
            try
            {
                var poly = await _globalIntelEngine.GetPolymarketOddsAsync(null, 12, ct);
                sw.Stop();
                var rows = string.Join("\n", poly.Markets.Take(10).Select(m =>
                    $"| {m.Question} | {m.Category} | **{m.YesProbabilityPct:0.0}%** | ${m.Volume24hUsd / 1e6:0.00}M |"));
                toolOutputs.Add($"### Live Polymarket Macro & Event Odds (24h Vol: ${poly.TotalVolume24hMillions:0.0}M)\n" +
                                $"| Contract | Category | Yes Odds | 24h Vol |\n|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.polymarket", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["markets"] = poly.TotalMarkets },
                    $"{poly.TotalMarkets} live markets, ${poly.TotalVolume24hMillions:0.1}M 24h vol", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.polymarket", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3k. Supply Chain Chokepoints (IMF PortWatch), FAO/Gold & USASpending/Fiscal
        if (_supplyGovEngine != null && MatchesAny(lower, "chokepoint", "hormuz", "suez", "bab el-mandeb", "panama canal", "malacca", "portwatch", "shipping", "tanker"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-chk-{Guid.NewGuid():N}"[..16];
            try
            {
                var chk = await _supplyGovEngine.GetMaritimeChokepointsAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", chk.Chokepoints.Select(c =>
                    $"| {c.Name} | {c.Transits7dAvg:0.0}/d | {c.AnomalyPct:+0.0;-0.0}% | {c.OilFlowMbd:0.0} mb/d | {c.Status} |"));
                toolOutputs.Add($"### Maritime Chokepoints (IMF PortWatch) — {chk.EnergyShockRegime} ({chk.GlobalOilFlowAtRiskMbd:0.0} mb/d at risk)\n" +
                                $"| Chokepoint | 7D Avg | vs 30D | Oil Flow | Status |\n|---|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.chokepoints", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["regime"] = chk.EnergyShockRegime },
                    $"{chk.DisruptedCount} disrupted, {chk.StressedCount} stressed", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.chokepoints", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_supplyGovEngine != null && MatchesAny(lower, "fao", "food price", "gold silver ratio", "gold oil ratio", "copper gold", "spr inventory", "crude inventory"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-cmd-{Guid.NewGuid():N}"[..16];
            try
            {
                var cmd = await _supplyGovEngine.GetCommoditiesGoldIntelAsync(ct);
                sw.Stop();
                var ratioRows = string.Join("\n", cmd.MacroRatios.Select(r => $"| {r.Name} | {r.Value:0.00} | {r.Signal} |"));
                toolOutputs.Add($"### Physical Commodities, FAO Food & Gold Macro Ratios\n" +
                                $"- **FAO Global Food Index**: {(cmd.LatestFao != null ? $"{cmd.LatestFao.FoodIndex:0.0} ({cmd.LatestFao.Month}, YoY {cmd.FaoYoYPct:+0.0;-0.0}%)" : "N/A")}\n" +
                                $"- **US Crude Comm / SPR**: {cmd.UsCommercialCrudeMbbl:0.0}M / {cmd.UsSprCrudeMbbl:0.0}M bbl · **10Y TIPS Real**: {cmd.RealYield10YPct:0.00}%\n\n" +
                                $"| Ratio | Value | Signal |\n|---|---|---|\n{ratioRows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.commodities_gold", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["fao"] = cmd.LatestFao?.FoodIndex },
                    $"FAO {cmd.LatestFao?.FoodIndex:0.0}, {cmd.MacroRatios.Count} physical ratios", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.commodities_gold", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_supplyGovEngine != null && MatchesAny(lower, "usaspending", "defense contract", "federal contract", "government contract", "public debt", "national debt", "tariff revenue", "customs duties"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-gov-{Guid.NewGuid():N}"[..16];
            try
            {
                var gov = await _supplyGovEngine.GetGovContractsFiscalAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", gov.TopAwards.Take(8).Select(a =>
                    $"| {a.MatchedTicker} | {a.RecipientName} | ${a.AwardAmountMillions:0.0}M | {a.Agency} |"));
                toolOutputs.Add($"### US Federal Contracts & Treasury Fiscal Tracker\n" +
                                $"- **US Public Debt**: ${gov.TotalPublicDebtTrillions:0.000}T ({gov.DebtAsOfDate}, 30D Δ: {gov.Debt30dChangeBillions:+0.0;-0.0}B)\n" +
                                $"- **Customs / Tariff Revenue**: ${gov.LatestMonthlyTariffsBillions:0.00}B/mo · **FYTD**: ${gov.FytdTariffsBillions:0.00}B ({gov.LatestTariffMonth})\n\n" +
                                $"| Ticker | Prime Contractor | Award ($M) | Agency |\n|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.gov_fiscal", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["debtTril"] = gov.TotalPublicDebtTrillions },
                    $"Debt ${gov.TotalPublicDebtTrillions:0.00}T, {gov.TopAwards.Count} federal awards", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.gov_fiscal", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3l. Morning Desk Brief & Cross-Stream Signal Convergence
        if (_morningBriefEngine != null && MatchesAny(lower, "morning brief", "desk brief", "daily brief", "signal convergence", "cross-stream", "macro briefing"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-brief-{Guid.NewGuid():N}"[..16];
            try
            {
                var brief = await _morningBriefEngine.GenerateMorningBriefAsync(useLlm: false, ct);
                sw.Stop();
                toolOutputs.Add(brief.Markdown);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.morning_brief", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["posture"] = brief.DeskPosture, ["riskScore"] = brief.RiskScore },
                    $"{brief.DeskPosture} ({brief.RiskScore}/100), {brief.Convergence.Signals.Count} convergences", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.morning_brief", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 3m. Tech/Cyber Outages, CISA KEV, Ransomware, Natural Hazards & Market Breadth/WSB
        if (_extendedIntelEngine != null && MatchesAny(lower, "outage", "cloud status", "cisa", "kev", "ransomware", "cyberattack", "github trending"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-cyb-{Guid.NewGuid():N}"[..16];
            try
            {
                var tc = await _extendedIntelEngine.GetTechCyberAsync(ct);
                sw.Stop();
                var svc = string.Join(", ", tc.Services.Select(s => $"{s.Name}:{s.Indicator}"));
                var kevs = string.Join("\n", tc.RecentKev.Take(5).Select(k => $"| {k.CveId} | {k.Vendor} {k.Product} | {k.DateAdded} |"));
                toolOutputs.Add($"### Tech, Cloud Status & Cyber Intel (Degraded: {tc.DegradedServicesCount}, CISA KEV: {tc.CisaKevTotalCount:N0})\n" +
                                $"- **Cloud/AI Status:** {svc}\n\n" +
                                $"| CVE | Vendor / Product | Added |\n|---|---|---|\n{kevs}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.tech_cyber", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["degraded"] = tc.DegradedServicesCount },
                    $"{tc.Services.Count} statuspages, {tc.RecentKev.Count} KEVs, {tc.RansomwareVictims.Count} ransomware", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.tech_cyber", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_extendedIntelEngine != null && MatchesAny(lower, "earthquake", "wildfire", "volcano", "hurricane", "natural hazard", "usgs", "eonet"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-haz-{Guid.NewGuid():N}"[..16];
            try
            {
                var haz = await _extendedIntelEngine.GetLiveHazardsAsync(ct);
                sw.Stop();
                var rows = string.Join("\n", haz.Events.Take(8).Select(e => $"| {e.Kind} | {e.Title} | {e.Severity} | {e.TimeUtc} |"));
                toolOutputs.Add($"### Live Natural Hazards (USGS M4.5+ Quakes: {haz.QuakeCount24h}, Wildfires: {haz.ActiveWildfiresCount}, Storms/Volcanoes: {haz.ActiveStormsVolcanoesCount})\n" +
                                $"| Type | Event | Severity | Time |\n|---|---|---|---|\n{rows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.hazards", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["quakes"] = haz.QuakeCount24h },
                    $"{haz.Events.Count} live hazards", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.hazards", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        if (_extendedIntelEngine != null && MatchesAny(lower, "market breadth", "wallstreetbets", "wsb", "reddit ticker", "china activity", "gulf economies", "airline"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-alt-{Guid.NewGuid():N}"[..16];
            try
            {
                var alt = await _extendedIntelEngine.GetAltPulseAsync(ct);
                sw.Stop();
                var bRows = string.Join("\n", alt.BreadthSpreads.Select(b => $"| {b.Pair} | {b.Change5dPct:+0.0;-0.0}% | {b.Change21dPct:+0.0;-0.0}% | {b.Signal} |"));
                var wsb = string.Join(", ", alt.WsbTrending.Take(8).Select(w => $"{w.Ticker} ({w.Mentions}×)"));
                toolOutputs.Add($"### Market Breadth, WSB Social Velocity & Regional Pulse ({alt.BreadthRegime})\n" +
                                $"- **Reddit WSB/Stocks Trending:** {(string.IsNullOrEmpty(wsb) ? "None" : wsb)}\n\n" +
                                $"| Breadth Ratio | 5D Δ | 21D Δ | Signal |\n|---|---|---|---|\n{bRows}");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.alt_pulse", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["regime"] = alt.BreadthRegime },
                    $"{alt.BreadthRegime}, {alt.WsbTrending.Count} WSB tickers", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.alt_pulse", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?>(), ex.Message, toolRef++, ct);
            }
        }

        // 4. Fama-French / Carhart Factor Model
        if (_factorModelService != null && MatchesAny(lower, "fama", "french", "carhart", "ff3", "ff4", "ff5", "factor model", "factor exposure", "factor attribution"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-fac-{Guid.NewGuid():N}"[..16];
            try
            {
                var start = DateTime.UtcNow.AddYears(-3);
                var end = DateTime.UtcNow;
                var model = await _factorModelService.AnalyzeCarhart4FactorAsync(primaryTicker, start, end);
                sw.Stop();
                var md = $"### Carhart 4-Factor Regression: {primaryTicker} (3Y)\n" +
                         $"| Factor / Stat | Value |\n|---|---|\n" +
                         $"| Alpha (α) | {model.Alpha * 100:+0.00;-0.00}% |\n" +
                         $"| R-Squared (R²) | {model.R2 * 100:0.0}% |\n" +
                         $"| Market Beta (MKT) | {model.MarketBeta:0.000} |\n" +
                         $"| Size Beta (SMB) | {model.SizeBeta:0.000} |\n" +
                         $"| Value Beta (HML) | {model.ValueBeta:0.000} |\n" +
                         $"| Momentum Beta (MOM) | {model.MomentumBeta:0.000} |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.factor_model", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker, ["model"] = "Carhart-4" },
                    $"α={model.Alpha * 100:+0.00;-0.00}%, β_MKT={model.MarketBeta:0.00}, R²={model.R2 * 100:0.0}%", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.factor_model", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 4. Cointegration & Pairs Trading
        if (_cointegrationService != null && MatchesAny(lower, "cointegrat", "pairs trading", "pair test", "engle-granger", "hedge ratio", "half-life", "spread z"))
        {
            var sym1 = tickers.Count >= 1 ? tickers[0] : "XOM";
            var sym2 = tickers.Count >= 2 ? tickers[1] : (sym1 == "XOM" ? "CVX" : "SPY");
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-pair-{Guid.NewGuid():N}"[..16];
            try
            {
                var res = await _cointegrationService.ComprehensiveCointegrationAnalysisAsync(sym1, sym2, 252);
                sw.Stop();
                var json = JsonSerializer.Serialize(res);
                toolOutputs.Add($"### Cointegration Analysis: {sym1} vs {sym2} (252D)\n```json\n{Truncate(json, 1800)}\n```");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.cointegration", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol1"] = sym1, ["symbol2"] = sym2 },
                    $"Completed cointegration test for {sym1}/{sym2}", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.cointegration", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol1"] = sym1, ["symbol2"] = sym2 }, ex.Message, toolRef++, ct);
            }
        }

        // 5. VaR / CVaR Risk Engine
        if (_riskService != null && MatchesAny(lower, "value at risk", "monte carlo var", "calculate var", "cvar", "expected shortfall", " var "))
        {
            var basket = tickers.Count >= 2 ? tickers.Take(6).ToList() : new List<string> { primaryTicker, "SPY", "GLD" }.Distinct().ToList();
            var w = Math.Round(1.0 / basket.Count, 4);
            var weights = basket.ToDictionary(s => s, _ => w);
            double conf = lower.Contains("99") ? 0.99 : 0.95;
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-var-{Guid.NewGuid():N}"[..16];
            try
            {
                var res = await _riskService.CalculateVaRAsync(weights, conf, "montecarlo", DateTime.UtcNow.AddYears(-1), DateTime.UtcNow, 5000);
                sw.Stop();
                var md = $"### Portfolio VaR / CVaR ({Math.Round(conf * 100)}% Monte Carlo, Equal Weight: {string.Join(", ", basket)})\n" +
                         $"| Metric | Value |\n|---|---|\n" +
                         $"| VaR ({Math.Round(conf * 100)}%) | {res.VaR * 100:0.00}% |\n" +
                         $"| Expected Shortfall (CVaR) | {res.ExpectedShortfall * 100:0.00}% |\n" +
                         $"| Diversification Ratio | {res.DiversificationRatio:0.00} |";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.risk_var", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["assets"] = string.Join(",", basket), ["confidence"] = conf },
                    $"VaR={res.VaR * 100:0.00}%, CVaR={res.ExpectedShortfall * 100:0.00}%", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.risk_var", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["assets"] = string.Join(",", basket) }, ex.Message, toolRef++, ct);
            }
        }

        // 6. Portfolio Optimization (Risk Parity / HRP)
        if (_optimizationService != null && MatchesAny(lower, "risk parity", "hrp", "hierarchical risk", "optimize portfolio", "optimal weights", "black-litterman", "minimum variance"))
        {
            var basket = tickers.Count >= 2 ? tickers.Take(6).ToList() : new List<string> { primaryTicker, "MSFT", "GLD", "TLT" }.Distinct().ToList();
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-opt-{Guid.NewGuid():N}"[..16];
            try
            {
                var constraints = new QuantResearchAgent.Core.OptimizationConstraints { AllowShortSelling = false, MaxRisk = 0.35, TurnoverLimit = 0.5 };
                foreach (var a in basket) { constraints.MinWeights[a] = 0; constraints.MaxWeights[a] = 0.45; }
                object res = lower.Contains("hrp") || lower.Contains("hierarchical")
                    ? await _optimizationService.OptimizeHierarchicalRiskParityAsync(basket, constraints, DateTime.UtcNow.AddYears(-2), DateTime.UtcNow)
                    : await _optimizationService.OptimizeRiskParityAsync(basket, constraints, DateTime.UtcNow.AddYears(-2), DateTime.UtcNow);
                sw.Stop();
                var json = JsonSerializer.Serialize(res);
                toolOutputs.Add($"### Portfolio Optimization ({string.Join(", ", basket)})\n```json\n{Truncate(json, 1800)}\n```");
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.optimize", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["assets"] = string.Join(",", basket) },
                    $"Solved allocation for {basket.Count} assets", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.optimize", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["assets"] = string.Join(",", basket) }, ex.Message, toolRef++, ct);
            }
        }

        // 7. Technical Analysis Scan
        if (_technicalService != null && toolOutputs.Count == 0 && MatchesAny(lower, "technical analysis", "technical scan", "technical momentum", "indicators for", "overbought", "oversold"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-ta-{Guid.NewGuid():N}"[..16];
            try
            {
                var ta = await _technicalService.PerformFullAnalysisAsync(primaryTicker, 200);
                sw.Stop();
                var md = $"### Technical Analysis Scan: {ta.Symbol}\n" +
                         $"- **Current Price**: ${ta.CurrentPrice:N2}\n" +
                         $"- **Composite Signal**: {ta.OverallSignal} (Strength: {ta.SignalStrength:0.00})\n" +
                         $"- **Reasoning**: {ta.Reasoning}";
                toolOutputs.Add(md);
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.technical", "ok", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = ta.Symbol },
                    $"{ta.OverallSignal} (strength {ta.SignalStrength:0.00})", toolRef++, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.technical", "error", sw.ElapsedMilliseconds,
                    new Dictionary<string, object?> { ["symbol"] = primaryTicker }, ex.Message, toolRef++, ct);
            }
        }

        // 8. Persisted Research Notes & Investment Theses
        if (_researchStore != null && MatchesAny(lower, "my notes", "research note", "research notes", "my thesis", "saved thesis", "saved notes", "investment thesis"))
        {
            var sw = Stopwatch.StartNew();
            var toolCallId = $"quant-note-{Guid.NewGuid():N}"[..16];
            var matchedNotes = tickers.Count > 0
                ? _researchStore.ListNotes(tickers[0])
                : _researchStore.ListNotes();
            if (matchedNotes.Count == 0 && tickers.Count > 0)
                matchedNotes = _researchStore.ListNotes();
            sw.Stop();
            if (matchedNotes.Count > 0)
            {
                var sbNotes = new StringBuilder("### Persisted Research Notes & Investment Theses\n");
                foreach (var n in matchedNotes.Take(5))
                {
                    var tgt = n.TargetPrice.HasValue ? $" · Target ${n.TargetPrice:N2}" : "";
                    sbNotes.AppendLine($"- **[{n.Symbol} | {n.Stance} | {n.Conviction}{tgt}] {n.Title}** ({n.UpdatedAt:yyyy-MM-dd}): {Truncate(n.BodyMarkdown.Replace("\n", " "), 240)}");
                }
                toolOutputs.Add(sbNotes.ToString());
            }
            await EmitServerToolAsync(seq++, turnId, toolCallId, "quant.research_notes", "ok", sw.ElapsedMilliseconds,
                new Dictionary<string, object?> { ["symbol"] = tickers.FirstOrDefault() ?? "ALL" },
                $"Loaded {matchedNotes.Count} saved research notes", toolRef++, ct);
        }

        var promptBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(activeSymbol) && !request.Input.Contains(activeSymbol, StringComparison.OrdinalIgnoreCase))
        {
            promptBuilder.AppendLine($"[Active workspace ticker: {activeSymbol}]");
        }
        if (toolOutputs.Count > 0)
        {
            promptBuilder.AppendLine("[VERIFIED QUANT ENGINE RESULTS — USE THESE EXACT COMPUTED NUMBERS IN YOUR RESPONSE AND INCLUDE THE KEY METRICS TABLE]:");
            foreach (var block in toolOutputs)
            {
                promptBuilder.AppendLine(block);
                promptBuilder.AppendLine();
            }
            promptBuilder.AppendLine("[USER QUESTION]:");
        }
        promptBuilder.Append(request.Input);

        string answer;
        try
        {
            if (_feenService != null)
            {
                var chatResponse = await _feenService.ChatAsync(promptBuilder.ToString(), "openai", null);
                answer = string.IsNullOrWhiteSpace(chatResponse?.Message)
                    ? (toolOutputs.Count > 0 ? string.Join("\n\n", toolOutputs) : "I didn't receive a response from FeenBot. Please try again.")
                    : chatResponse.Message;
            }
            else
            {
                answer = toolOutputs.Count > 0
                    ? string.Join("\n\n", toolOutputs)
                    : "FeenRAGenticService is not registered in this server instance.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FeenBot turn failed");
            answer = toolOutputs.Count > 0
                ? string.Join("\n\n", toolOutputs) + $"\n\n*(LLM synthesis unavailable: {ex.Message})*"
                : $"FeenBot encountered an error: {ex.Message}";
        }

        if (_researchStore != null)
        {
            await _researchStore.AppendMessageAsync(conversationId, titleFallback, "assistant", answer, ct);
        }
        else if (FallbackConversations.TryGetValue(conversationId, out var fallbackConv))
        {
            fallbackConv.Messages.Add(new PersistedChatMessage { Role = "assistant", Text = answer, Timestamp = DateTime.UtcNow });
            fallbackConv.UpdatedAt = DateTime.UtcNow;
        }

        await WriteSseEventAsync("text-delta", new
        {
            seq = seq++,
            type = "text-delta",
            turnId,
            delta = answer
        }, ct);

        var followUps = BuildFollowUpQuestions(primaryTicker, request.Input);
        await WriteSseEventAsync("follow-ups", new
        {
            seq = seq++,
            type = "follow-ups",
            turnId,
            questions = followUps
        }, ct);

        await WriteSseEventAsync("done", new
        {
            seq = seq++,
            type = "done",
            turnId,
            reason = "complete"
        }, ct);
    }

    private async Task EmitServerToolAsync(
        int seq,
        string turnId,
        string toolCallId,
        string name,
        string status,
        long elapsedMs,
        Dictionary<string, object?> args,
        string note,
        int refNum,
        CancellationToken ct)
    {
        await WriteSseEventAsync("tool-executed", new
        {
            seq,
            type = "tool-executed",
            turnId,
            toolCallId,
            name,
            source = "server",
            status,
            args,
            @ref = refNum,
            summary = new
            {
                elapsedMs,
                truncated = false,
                note
            }
        }, ct);
    }

    private static bool MatchesAny(string lower, params string[] terms) =>
        terms.Any(t => lower.Contains(t, StringComparison.Ordinal));

    private static List<string> ExtractCountries(string lower)
    {
        var map = new (string Term, string Code)[]
        {
            ("united states", "US"), ("china", "CN"), ("eurozone", "EMU"), ("europe", "EUU"),
            ("germany", "DE"), ("france", "FR"), ("japan", "JP"), ("united kingdom", "GB"),
            ("britain", "GB"), ("india", "IN"), ("canada", "CA"), ("australia", "AU"),
            ("switzerland", "CH"), ("brazil", "BR"), ("korea", "KR"), ("singapore", "SG"),
            ("kenya", "KE"), ("south africa", "ZA"), ("nigeria", "NG"), ("mexico", "MX"),
            ("saudi", "SA"), ("indonesia", "ID"), ("italy", "IT"), ("spain", "ES"),
        };
        var found = new List<string>();
        foreach (var (term, code) in map)
        {
            if (lower.Contains(term, StringComparison.Ordinal) && !found.Contains(code))
                found.Add(code);
        }
        return found;
    }

    private static List<string> ExtractTickers(string input, string? activeSymbol)
    {
        var found = new List<string>();
        foreach (Match m in Regex.Matches(input ?? "", @"(?:\$([A-Za-z]{1,5})|\b([A-Z]{2,5})\b)"))
        {
            var raw = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToUpperInvariant();
            if (!StopWords.Contains(raw) && !found.Contains(raw))
                found.Add(raw);
        }
        if (found.Count == 0 && !string.IsNullOrWhiteSpace(activeSymbol))
            found.Add(activeSymbol);
        return found;
    }

    private static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen] + "...";

    private static string[] BuildFollowUpQuestions(string? symbol, string input)
    {
        var sym = string.IsNullOrWhiteSpace(symbol) ? "NVDA" : symbol;
        return new[]
        {
            $"Run a Carhart 4-factor regression on {sym}",
            $"Backtest RSI mean reversion below 30 above 70 on {sym}",
            $"Show live options GEX, Max Pain, and IV skew for {sym}"
        };
    }

    [HttpPut("/api/askg/turns/{turnId}/feedback")]
    public IActionResult RateTurn(string turnId) => Ok(new { ok = true, shared = false });

    [HttpPost("/api/askg/session/{sessionId}/cancel")]
    public IActionResult CancelTurn(string sessionId) => Ok(new { ok = true });

    [HttpGet("/api/askg/conversations")]
    public IActionResult ListConversations()
    {
        var source = _researchStore != null
            ? _researchStore.ListConversations()
            : FallbackConversations.Values.OrderByDescending(c => c.UpdatedAt).ToList();

        var list = source
            .Select(c => new
            {
                id = c.Id,
                title = c.Title,
                messageCount = c.Messages.Count,
                lastMessageAt = c.UpdatedAt.ToString("O"),
                createdAt = c.CreatedAt.ToString("O"),
                updatedAt = c.UpdatedAt.ToString("O")
            })
            .ToArray();

        return Ok(new { conversations = list });
    }

    [HttpGet("/api/askg/conversations/{id}")]
    public IActionResult GetConversation(string id)
    {
        var conv = _researchStore != null
            ? _researchStore.GetConversation(id)
            : (FallbackConversations.TryGetValue(id, out var fc) ? fc : null);

        if (conv == null)
            return NotFound(new { error = "Conversation not found" });

        return Ok(new
        {
            id = conv.Id,
            title = conv.Title,
            createdAt = conv.CreatedAt.ToString("O"),
            updatedAt = conv.UpdatedAt.ToString("O"),
            messages = conv.Messages.Select(m => new
            {
                role = m.Role,
                text = m.Text,
                createdAt = m.Timestamp.ToString("O")
            }).ToArray()
        });
    }

    [HttpDelete("/api/askg/conversations/{id}")]
    public async Task<IActionResult> DeleteConversation(string id, CancellationToken ct)
    {
        if (_researchStore != null)
        {
            await _researchStore.DeleteConversationAsync(id, ct);
        }
        else
        {
            FallbackConversations.TryRemove(id, out _);
        }
        return NoContent();
    }

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        var chunk = $"event: {eventName}\ndata: {json}\n\n";
        await Response.WriteAsync(chunk, Encoding.UTF8, ct);
        await Response.Body.FlushAsync(ct);
    }
}
