using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuantResearchAgent.Services.Quant;
using QuantResearchAgent.Services.Storage;

namespace Server.Services;

public sealed class BacktestRequest
{
    public string Symbol { get; set; } = "NVDA";
    public string Strategy { get; set; } = "sma_crossover"; // sma_crossover | ema_crossover | rsi_mean_reversion | bollinger_breakout | macd_momentum | buy_and_hold
    public string? Prompt { get; set; } // Optional natural-language strategy description
    public string Range { get; set; } = "2y"; // 6mo | 1y | 2y | 5y | 10y
    public double InitialCapital { get; set; } = 100_000;
    public int FastPeriod { get; set; } = 20;
    public int SlowPeriod { get; set; } = 50;
    public int RsiPeriod { get; set; } = 14;
    public double RsiOversold { get; set; } = 30;
    public double RsiOverbought { get; set; } = 70;
    public double BollingerStd { get; set; } = 2.0;
    public double CommissionBps { get; set; } = 5.0;
    public double SlippageBps { get; set; } = 5.0;
    public double? StopLossPct { get; set; }
    public double? TakeProfitPct { get; set; }
    public bool AllowShort { get; set; } = false;
    public double? TrailingStopPct { get; set; }
    public double LotSize { get; set; } = 0;
    public double AtrSlippageFraction { get; set; } = 0;
    public double ShortBorrowPctAnnual { get; set; } = 1.0;
}

public sealed record OhlcvBar(DateTime Date, double Open, double High, double Low, double Close, long Volume);

public sealed record BacktestEquityPoint(string Date, double Strategy, double Benchmark, double DrawdownPct);

public sealed record BacktestTrade(
    string EntryDate,
    string ExitDate,
    double EntryPrice,
    double ExitPrice,
    double ReturnPct,
    double Pnl,
    int HoldingDays,
    string Reason);

public sealed record MonthlyReturnCell(int Year, int Month, double ReturnPct);

public sealed class BacktestTearsheet
{
    public string Symbol { get; set; } = string.Empty;
    public string Strategy { get; set; } = string.Empty;
    public string StrategySummary { get; set; } = string.Empty;
    public string Range { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public int TradingDays { get; set; }
    public double InitialCapital { get; set; }
    public double FinalEquity { get; set; }
    public double TotalReturnPct { get; set; }
    public double CagrPct { get; set; }
    public double BenchmarkReturnPct { get; set; }
    public double ExcessReturnPct { get; set; }
    public double AnnualizedVolPct { get; set; }
    public double SharpeRatio { get; set; }
    public double SortinoRatio { get; set; }
    public double CalmarRatio { get; set; }
    public double MaxDrawdownPct { get; set; }
    public int MaxDrawdownDurationDays { get; set; }
    public int TotalTrades { get; set; }
    public double WinRatePct { get; set; }
    public double ProfitFactor { get; set; }
    public double AvgTradeReturnPct { get; set; }
    public double ExposurePct { get; set; }
    public double TotalCosts { get; set; }
    public int SkippedEntries { get; set; }
    public double TotalBorrowCosts { get; set; }
    public string ExecutionModelSummary { get; set; } = string.Empty;
    public List<BacktestEquityPoint> EquityCurve { get; set; } = new();
    public List<MonthlyReturnCell> MonthlyReturns { get; set; } = new();
    public List<BacktestTrade> Trades { get; set; } = new();
}

public sealed class QuantBacktestEngine
{
    private static readonly HttpClient YahooClient = CreateYahooClient();
    private static readonly ConcurrentDictionary<string, (DateTime Expires, List<OhlcvBar> Bars)> BarCache = new();
    private readonly ILogger<QuantBacktestEngine> _logger;
    private readonly SqliteCacheStore? _cacheStore;

    public QuantBacktestEngine(ILogger<QuantBacktestEngine> logger, SqliteCacheStore? cacheStore = null)
    {
        _logger = logger;
        _cacheStore = cacheStore;
    }

    private static HttpClient CreateYahooClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36");
        return client;
    }

    public BacktestRequest ParseNaturalLanguage(BacktestRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Prompt)) return req;
        var text = req.Prompt.Trim();
        var lower = text.ToLowerInvariant();

        // Extract ticker if mentioned explicitly like "on NVDA" or "for SPY"
        var symMatch = Regex.Match(text, @"\b(?:on|for|ticker|symbol)\s+\$?([A-Z]{1,5}(?:\.[A-Z])?)\b", RegexOptions.IgnoreCase);
        if (symMatch.Success)
        {
            req.Symbol = symMatch.Groups[1].Value.ToUpperInvariant();
        }

        if (lower.Contains("rsi") || lower.Contains("mean reversion") || lower.Contains("oversold"))
        {
            req.Strategy = "rsi_mean_reversion";
            var lt = Regex.Match(lower, @"(?:below|<|under)\s*(\d{2})");
            var gt = Regex.Match(lower, @"(?:above|>|over)\s*(\d{2})");
            if (lt.Success && double.TryParse(lt.Groups[1].Value, out var os)) req.RsiOversold = Math.Clamp(os, 10, 45);
            if (gt.Success && double.TryParse(gt.Groups[1].Value, out var ob)) req.RsiOverbought = Math.Clamp(ob, 55, 90);
        }
        else if (lower.Contains("bollinger") || lower.Contains("bb ") || lower.Contains("breakout"))
        {
            req.Strategy = "bollinger_breakout";
        }
        else if (lower.Contains("macd"))
        {
            req.Strategy = "macd_momentum";
        }
        else if (lower.Contains("ema"))
        {
            req.Strategy = "ema_crossover";
        }
        else if (lower.Contains("buy and hold") || lower.Contains("benchmark"))
        {
            req.Strategy = "buy_and_hold";
        }
        else if (lower.Contains("sma") || lower.Contains("moving average") || lower.Contains("crossover") || lower.Contains("golden cross"))
        {
            req.Strategy = "sma_crossover";
            if (lower.Contains("golden cross")) { req.FastPeriod = 50; req.SlowPeriod = 200; }
        }

        // Extract fast/slow periods like "10/30" or "20 and 50"
        var pairMatch = Regex.Match(lower, @"\b(\d{1,3})\s*(?:/|and|,|vs)\s*(\d{1,3})\b");
        if (pairMatch.Success && int.TryParse(pairMatch.Groups[1].Value, out var p1) && int.TryParse(pairMatch.Groups[2].Value, out var p2) && p1 < p2)
        {
            req.FastPeriod = Math.Clamp(p1, 2, 100);
            req.SlowPeriod = Math.Clamp(p2, req.FastPeriod + 1, 300);
        }

        var slMatch = Regex.Match(lower, @"stop\s*-?\s*loss\s*(\d+(?:\.\d+)?)\s*%?");
        if (slMatch.Success && double.TryParse(slMatch.Groups[1].Value, out var sl)) req.StopLossPct = Math.Clamp(sl, 1, 50);

        var tpMatch = Regex.Match(lower, @"take\s*-?\s*profit\s*(\d+(?:\.\d+)?)\s*%?");
        if (tpMatch.Success && double.TryParse(tpMatch.Groups[1].Value, out var tp)) req.TakeProfitPct = Math.Clamp(tp, 1, 200);

        if (lower.Contains("5y") || lower.Contains("5 year")) req.Range = "5y";
        else if (lower.Contains("3y") || lower.Contains("3 year")) req.Range = "5y";
        else if (lower.Contains("1y") || lower.Contains("1 year")) req.Range = "1y";
        else if (lower.Contains("6m") || lower.Contains("6 month")) req.Range = "6mo";

        return req;
    }

    public async Task<BacktestTearsheet> RunAsync(BacktestRequest rawRequest, CancellationToken ct = default)
    {
        var req = ParseNaturalLanguage(rawRequest);
        var symbol = (req.Symbol ?? "NVDA").Trim().ToUpperInvariant();
        var range = NormalizeRange(req.Range);
        var bars = await FetchDailyBarsAsync(symbol, range, ct);
        return RunOnBars(req, bars, ct);
    }

    public BacktestTearsheet RunOnBars(BacktestRequest rawRequest, IReadOnlyList<OhlcvBar> bars, CancellationToken ct = default)
    {
        var req = ParseNaturalLanguage(rawRequest);
        var symbol = (req.Symbol ?? "NVDA").Trim().ToUpperInvariant();
        var range = NormalizeRange(req.Range);
        if (bars.Count < 40)
        {
            throw new InvalidOperationException($"Insufficient historical bars ({bars.Count}) for {symbol} over range {range}.");
        }

        var closes = bars.Select(b => b.Close).ToArray();
        var atr14 = ComputeAtr(bars, 14);
        var n = bars.Count;
        var strategy = (req.Strategy ?? "sma_crossover").Trim().ToLowerInvariant();
        var fast = Math.Clamp(req.FastPeriod, 2, Math.Max(5, n / 4));
        var slow = Math.Clamp(req.SlowPeriod, fast + 1, Math.Max(fast + 2, n / 2));

        // Precompute indicators
        var fastSma = ComputeSma(closes, fast);
        var slowSma = ComputeSma(closes, slow);
        var fastEma = ComputeEma(closes, fast);
        var slowEma = ComputeEma(closes, slow);
        var rsi = ComputeRsi(closes, Math.Clamp(req.RsiPeriod, 2, 50));
        var (bbMid, bbUpper, bbLower) = ComputeBollinger(closes, fast, req.BollingerStd > 0 ? req.BollingerStd : 2.0);
        var (macdLine, macdSig) = ComputeMacd(closes);

        var warmup = strategy switch
        {
            "sma_crossover" => slow,
            "ema_crossover" => slow,
            "rsi_mean_reversion" => Math.Clamp(req.RsiPeriod, 2, 50) + 2,
            "bollinger_breakout" => fast + 1,
            "macd_momentum" => 35,
            _ => 1,
        };
        warmup = Math.Min(warmup, n - 10);

        var costModel = new ExecutionCostModel(
            CommissionPct: Math.Max(0, req.CommissionBps) / 10_000.0,
            SlippageBps: Math.Max(0, req.SlippageBps),
            AtrSlippageFraction: Math.Max(0, req.AtrSlippageFraction),
            BorrowPctAnnual: Math.Max(0, req.ShortBorrowPctAnnual),
            LotSize: Math.Max(0, req.LotSize));

        // Walk-forward execution: signal evaluated at close[i-1], executed at open[i] (no lookahead!)
        // Intrabar resting SL/TrailingStop/TP evaluated conservatively against bar[i] H/L using prior-bar peak/trough.
        double capital = req.InitialCapital > 0 ? req.InitialCapital : 100_000;
        double cash = capital;
        double shares = 0;
        int posDir = 0; // 0 = flat, +1 = long, -1 = short
        double entryPrice = 0;
        double entryFeesPaid = 0;
        double peakPriorToBar = 0;
        double troughPriorToBar = double.MaxValue;
        int entryIndex = 0;
        double totalCosts = 0;
        double totalBorrowCosts = 0;
        int skippedEntries = 0;

        var trades = new List<BacktestTrade>();
        var rawEquity = new List<(DateTime Date, double Strat, double Bench)>(n - warmup);
        double benchStart = bars[warmup].Close;
        int daysInMarket = 0;

        for (int i = warmup; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bar = bars[i];
            int prev = i - 1;
            double barAtr = atr14[prev];

            // 1. Intrabar resting Stop-Loss / Trailing-Stop / Take-Profit check (before signal reversal)
            bool exitedIntrabar = false;
            if (posDir == 1 && shares > 0)
            {
                double stopTrigger = double.MinValue;
                string stopLabel = "StopLoss";
                if (req.StopLossPct.HasValue)
                {
                    double fixedSl = entryPrice * (1.0 - Math.Abs(req.StopLossPct.Value) / 100.0);
                    if (fixedSl > stopTrigger) { stopTrigger = fixedSl; stopLabel = $"StopLoss -{Math.Abs(req.StopLossPct.Value):F1}%"; }
                }
                if (req.TrailingStopPct.HasValue && peakPriorToBar > 0)
                {
                    double trailSl = peakPriorToBar * (1.0 - Math.Abs(req.TrailingStopPct.Value) / 100.0);
                    if (trailSl > stopTrigger) { stopTrigger = trailSl; stopLabel = $"TrailingStop -{Math.Abs(req.TrailingStopPct.Value):F1}%"; }
                }

                double tpTrigger = req.TakeProfitPct.HasValue
                    ? entryPrice * (1.0 + Math.Abs(req.TakeProfitPct.Value) / 100.0)
                    : double.MaxValue;

                // Conservative ordering: Stop beats Take-Profit if both levels lie within the same bar
                if (stopTrigger > double.MinValue && bar.Low <= stopTrigger)
                {
                    double rawExit = bar.Open > 0 && bar.Open <= stopTrigger ? bar.Open : stopTrigger;
                    double sellFill = costModel.ComputeFillPrice(rawExit, isBuy: false, isLimitOrder: false, barAtr);
                    double exitFees = costModel.ComputeTotalFees(shares, sellFill, isBuy: false);
                    totalCosts += exitFees;
                    double proceeds = (shares * sellFill) - exitFees;
                    double pnl = proceeds - (shares * entryPrice) - entryFeesPaid;
                    double retPct = entryPrice > 0 ? ((sellFill / entryPrice) - 1.0) * 100.0 : 0;
                    trades.Add(new BacktestTrade(
                        bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                        bar.Date.ToString("yyyy-MM-dd"),
                        Math.Round(entryPrice, 2),
                        Math.Round(sellFill, 2),
                        Math.Round(retPct, 2),
                        Math.Round(pnl, 2),
                        Math.Max(1, i - entryIndex),
                        stopLabel));
                    cash += proceeds;
                    shares = 0;
                    posDir = 0;
                    exitedIntrabar = true;
                }
                else if (tpTrigger < double.MaxValue && bar.High >= tpTrigger)
                {
                    double rawExit = bar.Open > 0 && bar.Open >= tpTrigger ? bar.Open : tpTrigger;
                    double sellFill = costModel.ComputeFillPrice(rawExit, isBuy: false, isLimitOrder: true, barAtr);
                    double exitFees = costModel.ComputeTotalFees(shares, sellFill, isBuy: false);
                    totalCosts += exitFees;
                    double proceeds = (shares * sellFill) - exitFees;
                    double pnl = proceeds - (shares * entryPrice) - entryFeesPaid;
                    double retPct = entryPrice > 0 ? ((sellFill / entryPrice) - 1.0) * 100.0 : 0;
                    trades.Add(new BacktestTrade(
                        bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                        bar.Date.ToString("yyyy-MM-dd"),
                        Math.Round(entryPrice, 2),
                        Math.Round(sellFill, 2),
                        Math.Round(retPct, 2),
                        Math.Round(pnl, 2),
                        Math.Max(1, i - entryIndex),
                        $"TakeProfit +{Math.Abs(req.TakeProfitPct!.Value):F1}%"));
                    cash += proceeds;
                    shares = 0;
                    posDir = 0;
                    exitedIntrabar = true;
                }
            }
            else if (posDir == -1 && shares > 0)
            {
                double stopTrigger = double.MaxValue;
                string stopLabel = "ShortStopLoss";
                if (req.StopLossPct.HasValue)
                {
                    double fixedSl = entryPrice * (1.0 + Math.Abs(req.StopLossPct.Value) / 100.0);
                    if (fixedSl < stopTrigger) { stopTrigger = fixedSl; stopLabel = $"StopLoss -{Math.Abs(req.StopLossPct.Value):F1}%"; }
                }
                if (req.TrailingStopPct.HasValue && troughPriorToBar < double.MaxValue)
                {
                    double trailSl = troughPriorToBar * (1.0 + Math.Abs(req.TrailingStopPct.Value) / 100.0);
                    if (trailSl < stopTrigger) { stopTrigger = trailSl; stopLabel = $"TrailingStop -{Math.Abs(req.TrailingStopPct.Value):F1}%"; }
                }

                double tpTrigger = req.TakeProfitPct.HasValue
                    ? entryPrice * (1.0 - Math.Abs(req.TakeProfitPct.Value) / 100.0)
                    : double.MinValue;

                if (stopTrigger < double.MaxValue && bar.High >= stopTrigger)
                {
                    double rawExit = bar.Open > 0 && bar.Open >= stopTrigger ? bar.Open : stopTrigger;
                    double buyFill = costModel.ComputeFillPrice(rawExit, isBuy: true, isLimitOrder: false, barAtr);
                    double exitFees = costModel.ComputeTotalFees(shares, buyFill, isBuy: true);
                    totalCosts += exitFees;
                    double coverCost = (shares * buyFill) + exitFees;
                    double pnl = (shares * (entryPrice - buyFill)) - entryFeesPaid - exitFees;
                    double retPct = entryPrice > 0 ? ((entryPrice - buyFill) / entryPrice) * 100.0 : 0;
                    trades.Add(new BacktestTrade(
                        bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                        bar.Date.ToString("yyyy-MM-dd"),
                        Math.Round(entryPrice, 2),
                        Math.Round(buyFill, 2),
                        Math.Round(retPct, 2),
                        Math.Round(pnl, 2),
                        Math.Max(1, i - entryIndex),
                        stopLabel));
                    cash -= coverCost;
                    shares = 0;
                    posDir = 0;
                    exitedIntrabar = true;
                }
                else if (tpTrigger > double.MinValue && bar.Low <= tpTrigger)
                {
                    double rawExit = bar.Open > 0 && bar.Open <= tpTrigger ? bar.Open : tpTrigger;
                    double buyFill = costModel.ComputeFillPrice(rawExit, isBuy: true, isLimitOrder: true, barAtr);
                    double exitFees = costModel.ComputeTotalFees(shares, buyFill, isBuy: true);
                    totalCosts += exitFees;
                    double coverCost = (shares * buyFill) + exitFees;
                    double pnl = (shares * (entryPrice - buyFill)) - entryFeesPaid - exitFees;
                    double retPct = entryPrice > 0 ? ((entryPrice - buyFill) / entryPrice) * 100.0 : 0;
                    trades.Add(new BacktestTrade(
                        bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                        bar.Date.ToString("yyyy-MM-dd"),
                        Math.Round(entryPrice, 2),
                        Math.Round(buyFill, 2),
                        Math.Round(retPct, 2),
                        Math.Round(pnl, 2),
                        Math.Max(1, i - entryIndex),
                        $"TakeProfit +{Math.Abs(req.TakeProfitPct!.Value):F1}%"));
                    cash -= coverCost;
                    shares = 0;
                    posDir = 0;
                    exitedIntrabar = true;
                }
            }

            // 2. Evaluate signal at close[prev]
            bool bullSignal = false;
            bool bearSignal = false;
            switch (strategy)
            {
                case "buy_and_hold":
                    bullSignal = true;
                    break;
                case "ema_crossover":
                    bullSignal = fastEma[prev] > slowEma[prev];
                    bearSignal = fastEma[prev] < slowEma[prev];
                    break;
                case "rsi_mean_reversion":
                    bullSignal = rsi[prev] <= req.RsiOversold;
                    bearSignal = rsi[prev] >= req.RsiOverbought;
                    break;
                case "bollinger_breakout":
                    bullSignal = closes[prev] <= bbLower[prev];
                    bearSignal = closes[prev] >= bbMid[prev];
                    break;
                case "macd_momentum":
                    bullSignal = macdLine[prev] > macdSig[prev];
                    bearSignal = macdLine[prev] < macdSig[prev];
                    break;
                default: // sma_crossover
                    bullSignal = fastSma[prev] > slowSma[prev];
                    bearSignal = fastSma[prev] < slowSma[prev];
                    break;
            }

            double execPrice = bar.Open > 0 ? bar.Open : bar.Close;

            // Signal-driven exit
            if (!exitedIntrabar && posDir == 1 && bearSignal && execPrice > 0)
            {
                double sellFill = costModel.ComputeFillPrice(execPrice, isBuy: false, isLimitOrder: false, barAtr);
                double exitFees = costModel.ComputeTotalFees(shares, sellFill, isBuy: false);
                totalCosts += exitFees;
                double proceeds = (shares * sellFill) - exitFees;
                double pnl = proceeds - (shares * entryPrice) - entryFeesPaid;
                double retPct = entryPrice > 0 ? ((sellFill / entryPrice) - 1.0) * 100.0 : 0;
                trades.Add(new BacktestTrade(
                    bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                    bar.Date.ToString("yyyy-MM-dd"),
                    Math.Round(entryPrice, 2),
                    Math.Round(sellFill, 2),
                    Math.Round(retPct, 2),
                    Math.Round(pnl, 2),
                    Math.Max(1, i - entryIndex),
                    "Signal"));
                cash += proceeds;
                shares = 0;
                posDir = 0;
            }
            else if (!exitedIntrabar && posDir == -1 && bullSignal && execPrice > 0)
            {
                double buyFill = costModel.ComputeFillPrice(execPrice, isBuy: true, isLimitOrder: false, barAtr);
                double exitFees = costModel.ComputeTotalFees(shares, buyFill, isBuy: true);
                totalCosts += exitFees;
                double coverCost = (shares * buyFill) + exitFees;
                double pnl = (shares * (entryPrice - buyFill)) - entryFeesPaid - exitFees;
                double retPct = entryPrice > 0 ? ((entryPrice - buyFill) / entryPrice) * 100.0 : 0;
                trades.Add(new BacktestTrade(
                    bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                    bar.Date.ToString("yyyy-MM-dd"),
                    Math.Round(entryPrice, 2),
                    Math.Round(buyFill, 2),
                    Math.Round(retPct, 2),
                    Math.Round(pnl, 2),
                    Math.Max(1, i - entryIndex),
                    "Signal"));
                cash -= coverCost;
                shares = 0;
                posDir = 0;
            }

            // Signal-driven entry (do not re-enter on the same bar that just stopped out intrabar)
            if (!exitedIntrabar && posDir == 0 && execPrice > 0)
            {
                if (bullSignal)
                {
                    double qty = costModel.MaxAffordableQty(cash, execPrice, barAtr, isBuy: true);
                    if (qty > 0)
                    {
                        double buyFill = costModel.ComputeFillPrice(execPrice, isBuy: true, isLimitOrder: false, barAtr);
                        double fees = costModel.ComputeTotalFees(qty, buyFill, isBuy: true);
                        totalCosts += fees;
                        cash -= (qty * buyFill) + fees;
                        shares = qty;
                        posDir = 1;
                        entryPrice = buyFill;
                        entryFeesPaid = fees;
                        entryIndex = i;
                        peakPriorToBar = buyFill;
                        troughPriorToBar = double.MaxValue;
                    }
                    else
                    {
                        skippedEntries++;
                    }
                }
                else if (req.AllowShort && bearSignal)
                {
                    double qty = costModel.MaxAffordableQty(cash, execPrice, barAtr, isBuy: false);
                    if (qty > 0)
                    {
                        double shortFill = costModel.ComputeFillPrice(execPrice, isBuy: false, isLimitOrder: false, barAtr);
                        double fees = costModel.ComputeTotalFees(qty, shortFill, isBuy: false);
                        totalCosts += fees;
                        cash += (qty * shortFill) - fees;
                        shares = qty;
                        posDir = -1;
                        entryPrice = shortFill;
                        entryFeesPaid = fees;
                        entryIndex = i;
                        troughPriorToBar = shortFill;
                        peakPriorToBar = 0;
                    }
                    else
                    {
                        skippedEntries++;
                    }
                }
            }

            // Update prior-bar peak/trough AFTER intrabar checks for conservative next-bar trailing stops,
            // and accrue short borrow cost for bars held short.
            if (posDir == 1)
            {
                daysInMarket++;
                peakPriorToBar = Math.Max(peakPriorToBar, bar.High);
            }
            else if (posDir == -1)
            {
                daysInMarket++;
                troughPriorToBar = Math.Min(troughPriorToBar, bar.Low);
                double borrowCost = costModel.ComputeBorrowCost(shares * bar.Close, 1);
                if (borrowCost > 0)
                {
                    cash -= borrowCost;
                    totalBorrowCosts += borrowCost;
                    totalCosts += borrowCost;
                }
            }

            double equity = cash + (posDir * shares * bar.Close);
            double benchEquity = capital * (bar.Close / benchStart);
            rawEquity.Add((bar.Date, equity, benchEquity));
        }

        // Close open position in blotter as Mark-to-Market if still holding at end
        if (posDir != 0 && shares > 0)
        {
            var last = bars[^1];
            double pnl = posDir == 1
                ? (shares * last.Close) - (shares * entryPrice) - entryFeesPaid
                : (shares * (entryPrice - last.Close)) - entryFeesPaid;
            double retPct = entryPrice > 0
                ? (posDir == 1 ? ((last.Close / entryPrice) - 1.0) : ((entryPrice - last.Close) / entryPrice)) * 100.0
                : 0;
            trades.Add(new BacktestTrade(
                bars[entryIndex].Date.ToString("yyyy-MM-dd"),
                last.Date.ToString("yyyy-MM-dd"),
                Math.Round(entryPrice, 2),
                Math.Round(last.Close, 2),
                Math.Round(retPct, 2),
                Math.Round(pnl, 2),
                Math.Max(1, (n - 1) - entryIndex),
                "Open (MTM)"));
        }

        // Compute tearsheet metrics
        double finalEquity = rawEquity[^1].Strat;
        double finalBench = rawEquity[^1].Bench;
        double totalReturnPct = ((finalEquity / capital) - 1.0) * 100.0;
        double benchReturnPct = ((finalBench / capital) - 1.0) * 100.0;
        double years = Math.Max(1.0 / 252.0, (rawEquity[^1].Date - rawEquity[0].Date).TotalDays / 365.25);
        double cagrPct = (Math.Pow(Math.Max(0.01, finalEquity / capital), 1.0 / years) - 1.0) * 100.0;

        var dailyRets = new List<double>(rawEquity.Count);
        double peak = rawEquity[0].Strat;
        double maxDdPct = 0;
        int curDdDays = 0;
        int maxDdDays = 0;
        var fullCurve = new List<BacktestEquityPoint>(rawEquity.Count);

        for (int i = 0; i < rawEquity.Count; i++)
        {
            var pt = rawEquity[i];
            if (i > 0 && rawEquity[i - 1].Strat > 0)
            {
                dailyRets.Add((pt.Strat / rawEquity[i - 1].Strat) - 1.0);
            }
            if (pt.Strat >= peak)
            {
                peak = pt.Strat;
                curDdDays = 0;
            }
            else
            {
                curDdDays++;
                if (curDdDays > maxDdDays) maxDdDays = curDdDays;
            }
            double ddPct = peak > 0 ? ((pt.Strat - peak) / peak) * 100.0 : 0;
            if (ddPct < maxDdPct) maxDdPct = ddPct;
            fullCurve.Add(new BacktestEquityPoint(pt.Date.ToString("yyyy-MM-dd"), Math.Round(pt.Strat, 2), Math.Round(pt.Bench, 2), Math.Round(ddPct, 2)));
        }

        double meanRet = dailyRets.Count > 0 ? dailyRets.Average() : 0;
        double variance = dailyRets.Count > 1 ? dailyRets.Sum(r => Math.Pow(r - meanRet, 2)) / (dailyRets.Count - 1) : 0;
        double stdDaily = Math.Sqrt(variance);
        double annVolPct = stdDaily * Math.Sqrt(252.0) * 100.0;
        double rfDaily = 0.04 / 252.0;
        double sharpe = stdDaily > 1e-10 ? ((meanRet - rfDaily) / stdDaily) * Math.Sqrt(252.0) : 0;

        var negRets = dailyRets.Where(r => r < 0).ToList();
        double downDev = negRets.Count > 0 ? Math.Sqrt(negRets.Average(r => r * r)) : 0;
        double sortino = downDev > 1e-10 ? ((meanRet - rfDaily) / downDev) * Math.Sqrt(252.0) : sharpe;
        double calmar = Math.Abs(maxDdPct) > 0.01 ? cagrPct / Math.Abs(maxDdPct) : 0;

        int winners = trades.Count(t => t.Pnl > 0);
        double grossProfit = trades.Where(t => t.Pnl > 0).Sum(t => t.Pnl);
        double grossLoss = Math.Abs(trades.Where(t => t.Pnl < 0).Sum(t => t.Pnl));
        double profitFactor = grossLoss > 0 ? grossProfit / grossLoss : (grossProfit > 0 ? 99.0 : 0);

        // Monthly returns
        var monthlyReturns = rawEquity
            .GroupBy(p => (p.Date.Year, p.Date.Month))
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .Select(g =>
            {
                var first = g.First().Strat;
                var last = g.Last().Strat;
                var ret = first > 0 ? ((last / first) - 1.0) * 100.0 : 0;
                return new MonthlyReturnCell(g.Key.Year, g.Key.Month, Math.Round(ret, 2));
            })
            .ToList();

        // Downsample equity curve to at most 180 points for fast UI rendering
        var sampledCurve = Downsample(fullCurve, 180);

        string summary = strategy switch
        {
            "sma_crossover" => $"SMA({fast}/{slow}) Crossover on {symbol}",
            "ema_crossover" => $"EMA({fast}/{slow}) Crossover on {symbol}",
            "rsi_mean_reversion" => $"RSI({req.RsiPeriod}) Mean Reversion (Buy ≤ {req.RsiOversold:F0}, Sell ≥ {req.RsiOverbought:F0}) on {symbol}",
            "bollinger_breakout" => $"Bollinger({fast}, {req.BollingerStd:F1}σ) Mean Reversion on {symbol}",
            "macd_momentum" => $"MACD(12/26/9) Momentum on {symbol}",
            _ => $"Buy & Hold Benchmark on {symbol}",
        };

        return new BacktestTearsheet
        {
            Symbol = symbol,
            Strategy = strategy,
            StrategySummary = summary,
            Range = range,
            StartDate = rawEquity[0].Date.ToString("yyyy-MM-dd"),
            EndDate = rawEquity[^1].Date.ToString("yyyy-MM-dd"),
            TradingDays = rawEquity.Count,
            InitialCapital = Math.Round(capital, 2),
            FinalEquity = Math.Round(finalEquity, 2),
            TotalReturnPct = Math.Round(totalReturnPct, 2),
            CagrPct = Math.Round(cagrPct, 2),
            BenchmarkReturnPct = Math.Round(benchReturnPct, 2),
            ExcessReturnPct = Math.Round(totalReturnPct - benchReturnPct, 2),
            AnnualizedVolPct = Math.Round(annVolPct, 2),
            SharpeRatio = Math.Round(sharpe, 2),
            SortinoRatio = Math.Round(sortino, 2),
            CalmarRatio = Math.Round(calmar, 2),
            MaxDrawdownPct = Math.Round(maxDdPct, 2),
            MaxDrawdownDurationDays = maxDdDays,
            TotalTrades = trades.Count,
            WinRatePct = trades.Count > 0 ? Math.Round((winners * 100.0) / trades.Count, 1) : 0,
            ProfitFactor = Math.Round(profitFactor, 2),
            AvgTradeReturnPct = trades.Count > 0 ? Math.Round(trades.Average(t => t.ReturnPct), 2) : 0,
            ExposurePct = rawEquity.Count > 0 ? Math.Round((daysInMarket * 100.0) / rawEquity.Count, 1) : 0,
            TotalCosts = Math.Round(totalCosts, 2),
            SkippedEntries = skippedEntries,
            TotalBorrowCosts = Math.Round(totalBorrowCosts, 2),
            ExecutionModelSummary = $"Comm={req.CommissionBps:F1}bps Slip={req.SlippageBps:F1}bps+ATR*{req.AtrSlippageFraction:F2} Lot={req.LotSize:F0} Short={req.AllowShort}",
            EquityCurve = sampledCurve,
            MonthlyReturns = monthlyReturns,
            Trades = trades.TakeLast(60).ToList(),
        };
    }

    public async Task<List<OhlcvBar>> FetchDailyBarsAsync(string symbol, string range, CancellationToken ct)
    {
        var yahooSym = symbol.Replace('.', '-');
        var cacheKey = $"{yahooSym}:{range}";
        if (BarCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow)
        {
            return cached.Bars;
        }

        if (_cacheStore != null && _cacheStore.TryGet($"bars:{cacheKey}", 1, out var persistedJson, out _, allowStale: false))
        {
            try
            {
                var persistedBars = JsonSerializer.Deserialize<List<OhlcvBar>>(persistedJson);
                if (persistedBars is { Count: > 0 })
                {
                    BarCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), persistedBars);
                    return persistedBars;
                }
            }
            catch { }
        }

        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSym)}?range={range}&interval=1d";
        using var resp = await YahooClient.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Yahoo Finance returned HTTP {(int)resp.StatusCode} for {symbol}.");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];
        var timestamps = result.GetProperty("timestamp");
        var quote = result.GetProperty("indicators").GetProperty("quote")[0];
        var opens = quote.GetProperty("open");
        var highs = quote.GetProperty("high");
        var lows = quote.GetProperty("low");
        var closes = quote.GetProperty("close");
        var vols = quote.GetProperty("volume");

        var bars = new List<OhlcvBar>();
        int len = timestamps.GetArrayLength();
        for (int i = 0; i < len; i++)
        {
            if (closes[i].ValueKind != JsonValueKind.Number) continue;
            double c = closes[i].GetDouble();
            double o = opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDouble() : c;
            double h = highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDouble() : Math.Max(o, c);
            double l = lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDouble() : Math.Min(o, c);
            long v = vols[i].ValueKind == JsonValueKind.Number ? vols[i].GetInt64() : 0;
            if (c <= 0) continue;
            var dt = DateTimeOffset.FromUnixTimeSeconds(timestamps[i].GetInt64()).UtcDateTime.Date;
            bars.Add(new OhlcvBar(dt, o, h, l, c, v));
        }

        BarCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), bars);
        _cacheStore?.Set($"bars:{cacheKey}", JsonSerializer.Serialize(bars), TimeSpan.FromMinutes(5), 1);
        return bars;
    }

    private static string NormalizeRange(string? range) => (range ?? "2y").Trim().ToLowerInvariant() switch
    {
        "6mo" or "6m" => "6mo",
        "1y" => "1y",
        "2y" => "2y",
        "5y" => "5y",
        "10y" => "10y",
        "max" => "max",
        _ => "2y",
    };

    private static double[] ComputeSma(double[] values, int period)
    {
        var res = new double[values.Length];
        double sum = 0;
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
            if (i >= period) sum -= values[i - period];
            res[i] = i >= period - 1 ? sum / period : values[i];
        }
        return res;
    }

    private static double[] ComputeEma(double[] values, int period)
    {
        var res = new double[values.Length];
        double k = 2.0 / (period + 1.0);
        res[0] = values[0];
        for (int i = 1; i < values.Length; i++)
            res[i] = (values[i] * k) + (res[i - 1] * (1.0 - k));
        return res;
    }

    private static double[] ComputeRsi(double[] values, int period)
    {
        var res = new double[values.Length];
        Array.Fill(res, 50.0);
        if (values.Length <= period) return res;
        double avgGain = 0, avgLoss = 0;
        for (int i = 1; i <= period; i++)
        {
            double diff = values[i] - values[i - 1];
            if (diff > 0) avgGain += diff; else avgLoss += -diff;
        }
        avgGain /= period;
        avgLoss /= period;
        res[period] = avgLoss == 0 ? 100 : 100 - (100 / (1 + (avgGain / avgLoss)));
        for (int i = period + 1; i < values.Length; i++)
        {
            double diff = values[i] - values[i - 1];
            double g = diff > 0 ? diff : 0;
            double l = diff < 0 ? -diff : 0;
            avgGain = ((avgGain * (period - 1)) + g) / period;
            avgLoss = ((avgLoss * (period - 1)) + l) / period;
            res[i] = avgLoss == 0 ? 100 : 100 - (100 / (1 + (avgGain / avgLoss)));
        }
        return res;
    }

    private static (double[] Mid, double[] Upper, double[] Lower) ComputeBollinger(double[] values, int period, double mult)
    {
        var mid = ComputeSma(values, period);
        var upper = new double[values.Length];
        var lower = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            int start = Math.Max(0, i - period + 1);
            int count = i - start + 1;
            double varSum = 0;
            for (int j = start; j <= i; j++) varSum += Math.Pow(values[j] - mid[i], 2);
            double sd = Math.Sqrt(varSum / Math.Max(1, count));
            upper[i] = mid[i] + (mult * sd);
            lower[i] = mid[i] - (mult * sd);
        }
        return (mid, upper, lower);
    }

    private static (double[] Macd, double[] Signal) ComputeMacd(double[] values)
    {
        var ema12 = ComputeEma(values, 12);
        var ema26 = ComputeEma(values, 26);
        var macd = new double[values.Length];
        for (int i = 0; i < values.Length; i++) macd[i] = ema12[i] - ema26[i];
        var sig = ComputeEma(macd, 9);
        return (macd, sig);
    }

    private static double[] ComputeAtr(IReadOnlyList<OhlcvBar> bars, int period)
    {
        var atr = new double[bars.Count];
        if (bars.Count == 0) return atr;
        double sum = bars[0].High - bars[0].Low;
        atr[0] = sum;
        for (int i = 1; i < bars.Count; i++)
        {
            double tr = Math.Max(
                bars[i].High - bars[i].Low,
                Math.Max(Math.Abs(bars[i].High - bars[i - 1].Close), Math.Abs(bars[i].Low - bars[i - 1].Close)));
            if (i < period)
            {
                sum += tr;
                atr[i] = sum / (i + 1);
            }
            else
            {
                atr[i] = ((atr[i - 1] * (period - 1)) + tr) / period;
            }
        }
        return atr;
    }

    private static List<T> Downsample<T>(List<T> items, int maxCount)
    {
        if (items.Count <= maxCount) return items;
        var res = new List<T>(maxCount);
        double step = (double)(items.Count - 1) / (maxCount - 1);
        for (int i = 0; i < maxCount; i++)
        {
            int idx = (int)Math.Round(i * step);
            res.Add(items[Math.Min(idx, items.Count - 1)]);
        }
        return res;
    }
}
