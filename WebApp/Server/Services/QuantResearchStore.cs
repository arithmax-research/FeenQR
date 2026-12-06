using System.Text.Json;
using System.Text.Json.Serialization;

namespace Server.Services;

public sealed class PersistedChatMessage
{
    public string Role { get; set; } = "user";
    public string Text { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public sealed class PersistedConversation
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = "FeenBot Conversation";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<PersistedChatMessage> Messages { get; set; } = new();
}

public sealed class SavedQuantNotebook
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = "Untitled Notebook";
    public string Description { get; set; } = string.Empty;
    public string Symbols { get; set; } = "NVDA, MSFT, AAPL, SPY, QQQ, TLT, GLD";
    public string Range { get; set; } = "2y";
    public string Code { get; set; } = string.Empty;
    public string? LastRunSummary { get; set; }
    public bool IsTemplate { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ResearchNoteRecord
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = "MACRO";
    public string Title { get; set; } = string.Empty;
    public string Stance { get; set; } = "WATCH"; // LONG | SHORT | WATCH | MACRO | QUANT
    public double? TargetPrice { get; set; }
    public string Conviction { get; set; } = "MEDIUM"; // HIGH | MEDIUM | LOW
    public List<string> Tags { get; set; } = new();
    public string BodyMarkdown { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Thread-safe, zero-dependency, atomic JSON persistence store backed by /app/logs/feenqr-store
/// (mounted to ./logs in Docker so FeenBot history, BQuant Python notebooks, and Research Notes
/// survive container restarts).
/// </summary>
public sealed class QuantResearchStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _storeDir;
    private readonly string _conversationsFile;
    private readonly string _notebooksFile;
    private readonly string _notesFile;
    private readonly ILogger<QuantResearchStore> _logger;

    private readonly SemaphoreSlim _convLock = new(1, 1);
    private readonly SemaphoreSlim _nbLock = new(1, 1);
    private readonly SemaphoreSlim _noteLock = new(1, 1);

    private List<PersistedConversation> _conversations = new();
    private List<SavedQuantNotebook> _notebooks = new();
    private List<ResearchNoteRecord> _notes = new();

    public QuantResearchStore(ILogger<QuantResearchStore> logger)
    {
        _logger = logger;
        _storeDir = ResolveStoreDirectory();
        Directory.CreateDirectory(_storeDir);

        _conversationsFile = Path.Combine(_storeDir, "conversations.json");
        _notebooksFile = Path.Combine(_storeDir, "notebooks.json");
        _notesFile = Path.Combine(_storeDir, "notes.json");

        _conversations = LoadFile<List<PersistedConversation>>(_conversationsFile) ?? new();
        _notebooks = LoadFile<List<SavedQuantNotebook>>(_notebooksFile) ?? new();
        _notes = LoadFile<List<ResearchNoteRecord>>(_notesFile) ?? new();

        if (_notebooks.Count == 0)
        {
            _notebooks = BuildDefaultTemplates();
            SaveFileSync(_notebooksFile, _notebooks);
        }

        _logger.LogInformation(
            "QuantResearchStore initialized at {Dir} ({ConvCount} chats, {NbCount} notebooks, {NoteCount} notes)",
            _storeDir, _conversations.Count, _notebooks.Count, _notes.Count);
    }

    public string StoreDirectory => _storeDir;

    private static string ResolveStoreDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable("FEENQR_STORE_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride)) return envOverride;
        return Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store");
    }

    // ── FeenBot Conversations ──────────────────────────────────────────────

    public List<PersistedConversation> ListConversations()
    {
        _convLock.Wait();
        try
        {
            return _conversations
                .OrderByDescending(c => c.UpdatedAt)
                .Select(CloneConversation)
                .ToList();
        }
        finally { _convLock.Release(); }
    }

    public PersistedConversation? GetConversation(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        _convLock.Wait();
        try
        {
            var found = _conversations.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            return found == null ? null : CloneConversation(found);
        }
        finally { _convLock.Release(); }
    }

    public async Task<PersistedConversation> AppendMessageAsync(string conversationId, string titleFallback, string role, string text, CancellationToken ct = default)
    {
        await _convLock.WaitAsync(ct);
        try
        {
            var conv = _conversations.FirstOrDefault(c => string.Equals(c.Id, conversationId, StringComparison.Ordinal));
            if (conv == null)
            {
                conv = new PersistedConversation
                {
                    Id = conversationId,
                    Title = string.IsNullOrWhiteSpace(titleFallback)
                        ? "FeenBot Conversation"
                        : (titleFallback.Length > 52 ? titleFallback[..52] + "..." : titleFallback),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                };
                _conversations.Add(conv);
            }

            conv.Messages.Add(new PersistedChatMessage
            {
                Role = role,
                Text = text,
                Timestamp = DateTime.UtcNow,
            });

            if (conv.Messages.Count > 200)
            {
                conv.Messages = conv.Messages.TakeLast(200).ToList();
            }

            conv.UpdatedAt = DateTime.UtcNow;

            if (_conversations.Count > 200)
            {
                _conversations = _conversations
                    .OrderByDescending(c => c.UpdatedAt)
                    .Take(200)
                    .ToList();
            }

            await SaveFileAsync(_conversationsFile, _conversations, ct);
            return CloneConversation(conv);
        }
        finally { _convLock.Release(); }
    }

    public async Task<bool> DeleteConversationAsync(string id, CancellationToken ct = default)
    {
        await _convLock.WaitAsync(ct);
        try
        {
            int removed = _conversations.RemoveAll(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                await SaveFileAsync(_conversationsFile, _conversations, ct);
            }
            return removed > 0;
        }
        finally { _convLock.Release(); }
    }

    // ── Saved Python Quant Notebooks ───────────────────────────────────────

    public List<SavedQuantNotebook> ListNotebooks()
    {
        _nbLock.Wait();
        try
        {
            return _notebooks
                .OrderByDescending(n => n.UpdatedAt)
                .ToList();
        }
        finally { _nbLock.Release(); }
    }

    public List<SavedQuantNotebook> GetBuiltInTemplates() => BuildDefaultTemplates();

    public async Task<SavedQuantNotebook> SaveNotebookAsync(SavedQuantNotebook input, CancellationToken ct = default)
    {
        await _nbLock.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            var id = string.IsNullOrWhiteSpace(input.Id) ? $"nb-{Guid.NewGuid():N}"[..15] : input.Id.Trim();
            var existing = _notebooks.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.Title = string.IsNullOrWhiteSpace(input.Title) ? existing.Title : input.Title.Trim();
                existing.Description = input.Description?.Trim() ?? string.Empty;
                existing.Symbols = string.IsNullOrWhiteSpace(input.Symbols) ? existing.Symbols : input.Symbols.Trim();
                existing.Range = string.IsNullOrWhiteSpace(input.Range) ? existing.Range : input.Range.Trim();
                existing.Code = input.Code ?? string.Empty;
                existing.LastRunSummary = input.LastRunSummary ?? existing.LastRunSummary;
                existing.IsTemplate = false;
                existing.UpdatedAt = now;
                await SaveFileAsync(_notebooksFile, _notebooks, ct);
                return existing;
            }

            var created = new SavedQuantNotebook
            {
                Id = id,
                Title = string.IsNullOrWhiteSpace(input.Title) ? "Untitled Quant Script" : input.Title.Trim(),
                Description = input.Description?.Trim() ?? string.Empty,
                Symbols = string.IsNullOrWhiteSpace(input.Symbols) ? "NVDA, SPY, QQQ, TLT, GLD" : input.Symbols.Trim(),
                Range = string.IsNullOrWhiteSpace(input.Range) ? "2y" : input.Range.Trim(),
                Code = input.Code ?? string.Empty,
                LastRunSummary = input.LastRunSummary,
                IsTemplate = false,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _notebooks.Insert(0, created);
            await SaveFileAsync(_notebooksFile, _notebooks, ct);
            return created;
        }
        finally { _nbLock.Release(); }
    }

    public async Task<bool> DeleteNotebookAsync(string id, CancellationToken ct = default)
    {
        await _nbLock.WaitAsync(ct);
        try
        {
            int removed = _notebooks.RemoveAll(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                await SaveFileAsync(_notebooksFile, _notebooks, ct);
            }
            return removed > 0;
        }
        finally { _nbLock.Release(); }
    }

    // ── Research Notes & Investment Theses ─────────────────────────────────

    public List<ResearchNoteRecord> ListNotes(string? symbol = null, string? search = null)
    {
        _noteLock.Wait();
        try
        {
            IEnumerable<ResearchNoteRecord> q = _notes;
            if (!string.IsNullOrWhiteSpace(symbol))
            {
                var sym = symbol.Trim().ToUpperInvariant();
                q = q.Where(n => string.Equals(n.Symbol, sym, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                q = q.Where(n =>
                    n.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    n.Symbol.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    n.BodyMarkdown.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    n.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }
            return q.OrderByDescending(n => n.UpdatedAt).ToList();
        }
        finally { _noteLock.Release(); }
    }

    public async Task<ResearchNoteRecord> SaveNoteAsync(ResearchNoteRecord input, CancellationToken ct = default)
    {
        await _noteLock.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            var id = string.IsNullOrWhiteSpace(input.Id) ? $"note-{Guid.NewGuid():N}"[..16] : input.Id.Trim();
            var normalizedSymbol = string.IsNullOrWhiteSpace(input.Symbol) ? "MACRO" : input.Symbol.Trim().ToUpperInvariant();
            var normalizedStance = (input.Stance ?? "WATCH").Trim().ToUpperInvariant() switch
            {
                "LONG" or "SHORT" or "WATCH" or "MACRO" or "QUANT" => (input.Stance ?? "WATCH").Trim().ToUpperInvariant(),
                _ => "WATCH"
            };
            var normalizedConviction = (input.Conviction ?? "MEDIUM").Trim().ToUpperInvariant() switch
            {
                "HIGH" or "MEDIUM" or "LOW" => (input.Conviction ?? "MEDIUM").Trim().ToUpperInvariant(),
                _ => "MEDIUM"
            };
            var cleanTags = (input.Tags ?? new List<string>())
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();

            var existing = _notes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.Symbol = normalizedSymbol;
                existing.Title = string.IsNullOrWhiteSpace(input.Title) ? $"{normalizedSymbol} Research Note" : input.Title.Trim();
                existing.Stance = normalizedStance;
                existing.TargetPrice = input.TargetPrice;
                existing.Conviction = normalizedConviction;
                existing.Tags = cleanTags;
                existing.BodyMarkdown = input.BodyMarkdown ?? string.Empty;
                existing.UpdatedAt = now;
                await SaveFileAsync(_notesFile, _notes, ct);
                return existing;
            }

            var created = new ResearchNoteRecord
            {
                Id = id,
                Symbol = normalizedSymbol,
                Title = string.IsNullOrWhiteSpace(input.Title) ? $"{normalizedSymbol} Investment Thesis" : input.Title.Trim(),
                Stance = normalizedStance,
                TargetPrice = input.TargetPrice,
                Conviction = normalizedConviction,
                Tags = cleanTags,
                BodyMarkdown = input.BodyMarkdown ?? string.Empty,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _notes.Insert(0, created);
            await SaveFileAsync(_notesFile, _notes, ct);
            return created;
        }
        finally { _noteLock.Release(); }
    }

    public async Task<bool> DeleteNoteAsync(string id, CancellationToken ct = default)
    {
        await _noteLock.WaitAsync(ct);
        try
        {
            int removed = _notes.RemoveAll(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                await SaveFileAsync(_notesFile, _notes, ct);
            }
            return removed > 0;
        }
        finally { _noteLock.Release(); }
    }

    // ── Built-in Institutional BQuant Python Templates ─────────────────────

    private static List<SavedQuantNotebook> BuildDefaultTemplates()
    {
        var now = DateTime.UtcNow;
        return new List<SavedQuantNotebook>
        {
            new SavedQuantNotebook
            {
                Id = "tpl-cross-asset-sharpe",
                Title = "Cross-Asset Momentum & Sharpe Table",
                Description = "Compares 1M/3M/6M/12M returns, annualized volatility, Sharpe ratio, Max Drawdown & normalized wealth curves.",
                Symbols = "NVDA, MSFT, AAPL, AMZN, META, GLD, TLT, SPY",
                Range = "2y",
                IsTemplate = true,
                CreatedAt = now,
                UpdatedAt = now,
                Code =
"""
# BQuant Template 1: Cross-Asset Momentum, Volatility & Risk-Adjusted Leaderboard
dates, px = feen.aligned_prices()
syms = list(px.keys())

rows = []
wealth_curves = {}
for s in syms:
    p = px[s]
    r = np.diff(p) / p[:-1]
    ret_1m = (p[-1] / p[-min(22, len(p))] - 1.0) * 100
    ret_3m = (p[-1] / p[-min(64, len(p))] - 1.0) * 100
    ret_1y = (p[-1] / p[-min(252, len(p))] - 1.0) * 100
    ann_vol = float(np.std(r, ddof=1) * np.sqrt(252) * 100)
    sharpe = feen.sharpe(r, rf_annual=0.043)
    mdd = feen.max_drawdown(p) * 100
    rows.append((sharpe, [
        s,
        f"${p[-1]:,.2f}",
        f"{ret_1m:+.1f}%",
        f"{ret_3m:+.1f}%",
        f"{ret_1y:+.1f}%",
        f"{ann_vol:.1f}%",
        f"{sharpe:.2f}",
        f"{mdd:.1f}%",
    ]))
    wealth_curves[s] = (p / p[0]) * 100.0

rows.sort(key=lambda x: x[0], reverse=True)
top = rows[0][1]
feen.kpi("Universe", f"{len(syms)} assets", "accent")
feen.kpi("Top Sharpe", f"{top[0]} ({top[6]})", "positive")
feen.kpi("Common Days", str(len(dates)), "neutral")
feen.kpi("Date Span", f"{dates[0]} → {dates[-1]}", "neutral")

feen.table(
    ["Ticker", "Spot", "1M", "3M", "1Y", "Ann Vol", "Sharpe", "Max DD"],
    [r[1] for r in rows],
    title="Cross-Asset Performance & Risk Leaderboard"
)

# Plot top 3 performers + SPY benchmark normalized to 100
plot_syms = [r[1][0] for r in rows[:3]]
if "SPY" in wealth_curves and "SPY" not in plot_syms:
    plot_syms.append("SPY")
feen.chart(
    {s: wealth_curves[s] for s in plot_syms},
    dates=dates,
    title="Normalized Wealth Index (Base = 100)",
)

feen.bar(
    [(r[1][0], round(r[0], 2)) for r in rows],
    title="Annualized Sharpe Ratio by Asset (Rf = 4.3%)"
)
print(f"Analyzed {len(syms)} symbols over {len(dates)} aligned trading days.")
"""
            },
            new SavedQuantNotebook
            {
                Id = "tpl-pairs-spread-zscore",
                Title = "Pairs Hedge Ratio & Spread Z-Score",
                Description = "OLS log-price hedge ratio, 60-day rolling spread Z-score, mean-reversion signal audit, and half-life estimate.",
                Symbols = "XOM, CVX, SPY",
                Range = "2y",
                IsTemplate = true,
                CreatedAt = now.AddMinutes(-1),
                UpdatedAt = now.AddMinutes(-1),
                Code =
"""
# BQuant Template 2: Statistical Arbitrage Pairs Spread & Z-Score Analysis
dates, px = feen.aligned_prices()
syms = [s for s in px.keys() if s != "SPY"]
if len(syms) < 2:
    syms = list(px.keys())[:2]
a, b = syms[0], syms[1]

la = np.log(px[a])
lb = np.log(px[b])

# OLS hedge ratio: log(A) = alpha + beta * log(B) + eps
beta, alpha = np.polyfit(lb, la, 1)
spread = la - (alpha + beta * lb)

# Estimate AR(1) mean-reversion half-life: dS_t = c + phi * S_{t-1}
ds = np.diff(spread)
phi, _ = np.polyfit(spread[:-1], ds, 1)
half_life = -np.log(2) / phi if phi < 0 else float("inf")

# 60-day rolling Z-score
win = 60
z = np.zeros(len(spread))
for i in range(win, len(spread)):
    w = spread[i - win:i]
    sd = np.std(w, ddof=1)
    z[i] = (spread[i] - np.mean(w)) / sd if sd > 1e-12 else 0.0

cur_z = float(z[-1])
signal = "SHORT SPREAD (Short " + a + " / Long " + b + ")" if cur_z > 2.0 else (
         "LONG SPREAD (Long " + a + " / Short " + b + ")" if cur_z < -2.0 else "NEUTRAL (Inside ±2σ)")
corr = float(np.corrcoef(np.diff(la), np.diff(lb))[0, 1])

feen.kpi("Pair", f"{a} / {b}", "accent")
feen.kpi("OLS Hedge β", f"{beta:.3f}", "neutral")
feen.kpi("Return Corr", f"{corr:.2f}", "positive" if corr > 0.7 else "neutral")
feen.kpi("Current Z (60D)", f"{cur_z:+.2f}σ", "negative" if abs(cur_z) > 2 else "positive")
feen.kpi("Half-Life", f"{half_life:.1f}d" if np.isfinite(half_life) else "Non-stationary", "accent")

feen.chart(
    {
        f"{a}/{b} Spread Z-Score": z[win:],
        "+2σ Upper": np.full(len(z) - win, 2.0),
        "-2σ Lower": np.full(len(z) - win, -2.0),
    },
    dates=dates[win:],
    title=f"60-Day Rolling Pairs Spread Z-Score ({a} vs {b})",
    suffix="σ"
)

feen.table(
    ["Metric", "Value"],
    [
        ["Current Signal", signal],
        ["AR(1) Mean-Reversion φ", f"{phi:.4f}"],
        ["Days > +2.0σ", str(int(np.sum(z[win:] > 2.0)))],
        ["Days < -2.0σ", str(int(np.sum(z[win:] < -2.0)))],
        ["Spread Std (bps)", f"{np.std(spread) * 10000:.1f} bps"],
    ],
    title="Pairs Cointegration Diagnostics"
)
print(f"Pair {a}/{b}: beta={beta:.4f}, corr={corr:.3f}, current Z={cur_z:+.2f}, half-life={half_life:.1f}d")
"""
            },
            new SavedQuantNotebook
            {
                Id = "tpl-vol-tail-risk",
                Title = "Volatility Term Structure & Tail Risk",
                Description = "Realized volatility cones (10D/21D/63D/126D), skewness, excess kurtosis, and empirical Historical VaR / CVaR.",
                Symbols = "NVDA, SPY, QQQ",
                Range = "2y",
                IsTemplate = true,
                CreatedAt = now.AddMinutes(-2),
                UpdatedAt = now.AddMinutes(-2),
                Code =
"""
# BQuant Template 3: Volatility Term Structure & Tail Risk Forensics
dates, px = feen.aligned_prices()
syms = list(px.keys())

rows = []
rolling_vols = {}
for s in syms:
    p = px[s]
    r = np.diff(p) / p[:-1]
    v10 = float(np.std(r[-10:], ddof=1) * np.sqrt(252) * 100)
    v21 = float(np.std(r[-21:], ddof=1) * np.sqrt(252) * 100)
    v63 = float(np.std(r[-63:], ddof=1) * np.sqrt(252) * 100)
    v126 = float(np.std(r[-min(126, len(r)):], ddof=1) * np.sqrt(252) * 100)
    mu = float(np.mean(r))
    sd = float(np.std(r, ddof=1))
    z = (r - mu) / max(sd, 1e-12)
    skew = float(np.mean(z ** 3))
    ex_kurt = float(np.mean(z ** 4) - 3.0)
    var95 = float(np.percentile(r, 5) * 100)
    cvar95 = float(np.mean(r[r <= np.percentile(r, 5)]) * 100)
    rows.append([s, f"{v10:.1f}%", f"{v21:.1f}%", f"{v63:.1f}%", f"{v126:.1f}%", f"{skew:+.2f}", f"{ex_kurt:+.2f}", f"{var95:.2f}%", f"{cvar95:.2f}%"])

    # 21-day rolling annualized volatility
    rv = [float(np.std(r[i-21:i], ddof=1) * np.sqrt(252) * 100) for i in range(21, len(r))]
    rolling_vols[s] = rv

lead = syms[0]
feen.kpi("Primary Asset", lead, "accent")
feen.kpi(f"{lead} 21D Vol", rows[0][2], "neutral")
feen.kpi(f"{lead} 95% 1D VaR", rows[0][7], "negative")
feen.kpi(f"{lead} 95% CVaR", rows[0][8], "negative")

feen.table(
    ["Ticker", "10D Vol", "21D Vol", "63D Vol", "126D Vol", "Skew", "Ex. Kurt", "VaR 95%", "CVaR 95%"],
    rows,
    title="Realized Volatility Term Structure & Fat-Tail Metrics"
)

feen.chart(
    rolling_vols,
    dates=dates[22:],
    title="21-Day Rolling Annualized Volatility (%)",
    suffix="%"
)
print("Tail risk forensics complete. Positive excess kurtosis indicates heavier tails than Gaussian.")
"""
            },
            new SavedQuantNotebook
            {
                Id = "tpl-dual-momentum",
                Title = "Dual-Momentum Regime Rotation Backtest",
                Description = "Walk-forward 21-day rebalanced strategy: allocates to strongest 63D risky asset when > 0, else rotates to TLT/GLD safe haven.",
                Symbols = "QQQ, SPY, NVDA, TLT, GLD",
                Range = "2y",
                IsTemplate = true,
                CreatedAt = now.AddMinutes(-3),
                UpdatedAt = now.AddMinutes(-3),
                Code =
"""
# BQuant Template 4: Custom Dual-Momentum Regime Rotation Backtest (Zero Lookahead)
dates, px = feen.aligned_prices()
risky = [s for s in ["QQQ", "NVDA", "SPY"] if s in px]
defensive = [s for s in ["TLT", "GLD"] if s in px]
bench_sym = "SPY" if "SPY" in px else list(px.keys())[0]

lookback = 63
rebal_step = 21
n = len(dates)

equity = [100_000.0]
bench = [100_000.0]
holding = bench_sym
trades = []

for i in range(lookback, n - 1):
    # Rebalance on schedule using strictly past lookback prices (index i), applied to i -> i+1 return
    if (i - lookback) % rebal_step == 0:
        best_r = max(risky, key=lambda s: px[s][i] / px[s][i - lookback] - 1.0)
        best_r_mom = px[best_r][i] / px[best_r][i - lookback] - 1.0
        if best_r_mom > 0:
            next_hold = best_r
        elif defensive:
            next_hold = max(defensive, key=lambda s: px[s][i] / px[s][i - lookback] - 1.0)
        else:
            next_hold = best_r
        if next_hold != holding:
            trades.append([dates[i], holding, next_hold, f"{best_r_mom*100:+.1f}%"])
            holding = next_hold

    day_ret = (px[holding][i + 1] / px[holding][i]) - 1.0
    bench_ret = (px[bench_sym][i + 1] / px[bench_sym][i]) - 1.0
    equity.append(equity[-1] * (1.0 + day_ret))
    bench.append(bench[-1] * (1.0 + bench_ret))

eq_arr = np.array(equity)
bn_arr = np.array(bench)
eq_rets = np.diff(eq_arr) / eq_arr[:-1]
bn_rets = np.diff(bn_arr) / bn_arr[:-1]

tot_ret = (eq_arr[-1] / eq_arr[0] - 1.0) * 100
bn_ret = (bn_arr[-1] / bn_arr[0] - 1.0) * 100
sh = feen.sharpe(eq_rets)
mdd = feen.max_drawdown(eq_arr) * 100

feen.kpi("Strategy Return", f"{tot_ret:+.1f}%", "positive" if tot_ret > 0 else "negative")
feen.kpi(f"{bench_sym} Benchmark", f"{bn_ret:+.1f}%", "neutral")
feen.kpi("Sharpe Ratio", f"{sh:.2f}", "positive" if sh > 1 else "accent")
feen.kpi("Max Drawdown", f"{mdd:.1f}%", "negative")
feen.kpi("Current Allocation", holding, "accent")

feen.chart(
    {"Dual-Momentum": eq_arr, f"{bench_sym} Buy & Hold": bn_arr},
    dates=dates[lookback:],
    title="Walk-Forward Equity Curve ($100k Initial)",
    prefix="$"
)

if trades:
    feen.table(
        ["Rebalance Date", "From", "To", "Top Risky 63D Mom"],
        trades[-15:],
        title="Recent Allocation Switches"
    )
print(f"Completed {len(eq_rets)} trading days, {len(trades)} regime switches. Final equity: ${eq_arr[-1]:,.0f}")
"""
            }
        };
    }

    // ── Atomic File I/O Helpers ────────────────────────────────────────────

    private T? LoadFile<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return default;
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load persisted store file {Path}", path);
            return default;
        }
    }

    private void SaveFileSync<T>(string path, T data)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(data, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    private async Task SaveFileAsync<T>(string path, T data, CancellationToken ct)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(data, JsonOpts);
        await File.WriteAllTextAsync(tmp, json, ct);
        File.Move(tmp, path, overwrite: true);
    }

    private static PersistedConversation CloneConversation(PersistedConversation c) => new()
    {
        Id = c.Id,
        Title = c.Title,
        CreatedAt = c.CreatedAt,
        UpdatedAt = c.UpdatedAt,
        Messages = c.Messages.Select(m => new PersistedChatMessage
        {
            Role = m.Role,
            Text = m.Text,
            Timestamp = m.Timestamp,
        }).ToList(),
    };
}
