using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace WebApp.Server.Controllers;

/// <summary>
/// Serves FeenQR Terminal's Hiring (JOBS) and Hiring Momentum (HIRE) endpoints
/// backed by live official ATS portals (Workday, Greenhouse, Lever, Ashby,
/// SmartRecruiters, Microsoft Careers, Amazon Jobs).
/// Uses explicit DefaultIgnoreCondition = Never so strict client validators
/// always see required nullable keys.
/// </summary>
[ApiController]
public sealed class HiringIntelController : ControllerBase
{
    private readonly QuantHiringIntelEngine _engine;

    private static readonly JsonSerializerOptions StrictJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public HiringIntelController(QuantHiringIntelEngine engine)
    {
        _engine = engine;
    }

    private IActionResult JsonWithNulls(object payload) =>
        Content(JsonSerializer.Serialize(payload, StrictJsonOpts), "application/json");

    // ── /api/cloud/jobs (JOBS pane & People -> Hiring tab) ───────────────────

    [HttpGet("/api/cloud/jobs")]
    public async Task<IActionResult> GetJobsMovers([FromQuery] int limit = 20, [FromQuery] int offset = 0, CancellationToken ct = default)
    {
        var snaps = await _engine.GetBoardSnapshotsAsync(Math.Clamp(limit + offset, 8, 20), ct);
        var now = DateTime.UtcNow;
        var movers = snaps.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 50)).Select(s =>
        {
            var scale = s.TotalOpenCount > s.Postings.Count && s.Postings.Count > 0 ? (double)s.TotalOpenCount / s.Postings.Count : 1.0;
            var new7d = (int)Math.Round(s.Postings.Count(p => p.PostedAt.HasValue && p.PostedAt >= now.AddDays(-7)) * scale);
            var new30d = (int)Math.Round(s.Postings.Count(p => p.PostedAt.HasValue && p.PostedAt >= now.AddDays(-30)) * scale);
            var topFn = s.Postings
                .GroupBy(p => QuantHiringIntelEngine.ClassifyFunction(p.Title, p.Department).Label)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault()?.Key;
            var ctryList = s.Postings.Where(p => !string.IsNullOrEmpty(p.Country)).ToList();
            var topCtry = ctryList
                .GroupBy(p => p.Country!)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();

            return new
            {
                ticker = s.Symbol,
                companyName = s.CompanyName,
                openCount = s.TotalOpenCount,
                employeeCount = s.EmployeeCount,
                change30d = new30d > 0 ? (object)new { count = new30d, percent = Math.Round(new30d * 100.0 / Math.Max(1, s.TotalOpenCount - new30d), 1) } : null,
                posted30d = new30d > 0 ? (int?)new30d : null,
                new7d,
                topFunction = topFn,
                topCountry = topCtry != null ? (object)new { code = topCtry.Key, share = Math.Round((double)topCtry.Count() / Math.Max(1, ctryList.Count), 4) } : null
            };
        }).ToArray();

        return JsonWithNulls(new
        {
            asOf = now.ToString("O"),
            covered = snaps.Count,
            total = snaps.Count,
            movers
        });
    }

    [HttpGet("/api/cloud/jobs/{ticker}")]
    public async Task<IActionResult> GetCompanyJobs(string ticker, [FromQuery] string? name = null, CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(ticker, name, ct);
        if (!snap.Covered)
        {
            return NotFound(new { error = $"No public careers ATS feed found for {snap.Symbol}." });
        }
        return JsonWithNulls(_engine.BuildJobsSummaryPayload(snap));
    }

    [HttpGet("/api/cloud/jobs/{ticker}/postings")]
    public async Task<IActionResult> GetCompanyJobPostings(
        string ticker,
        [FromQuery] string? function = null,
        [FromQuery] string? q = null,
        [FromQuery] int limit = 50,
        [FromQuery] int offset = 0,
        CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(ticker, null, ct);
        IEnumerable<QuantHiringIntelEngine.RawPosting> filtered = snap.Postings;

        if (!string.IsNullOrWhiteSpace(function))
        {
            var f = function.Trim();
            filtered = filtered.Where(p =>
            {
                var cls = QuantHiringIntelEngine.ClassifyFunction(p.Title, p.Department);
                return cls.Id.Equals(f, StringComparison.OrdinalIgnoreCase) || cls.Label.Equals(f, StringComparison.OrdinalIgnoreCase);
            });
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var needle = q.Trim();
            filtered = filtered.Where(p =>
                p.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                (p.Location?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.Department?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var list = filtered.OrderByDescending(p => p.PostedAt ?? DateTime.MinValue).ToList();
        var page = list.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200))
            .Select(p => _engine.MapCloudJobsPosting(p, snap.CollectedAtUtc))
            .ToArray();

        return JsonWithNulls(new { postings = page, total = list.Count });
    }

    [HttpGet("/api/cloud/jobs/{ticker}/posting")]
    public async Task<IActionResult> GetCompanyJobPostingDetail(
        string ticker,
        [FromQuery] int? id = null,
        [FromQuery] string? externalId = null,
        CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(ticker, null, ct);
        var match = snap.Postings.FirstOrDefault(p =>
            (id.HasValue && p.Id == id.Value) ||
            (!string.IsNullOrWhiteSpace(externalId) && p.ExternalId.Equals(externalId, StringComparison.OrdinalIgnoreCase)))
            ?? snap.Postings.FirstOrDefault();

        if (match == null)
            return NotFound(new { error = "Posting not found" });

        return JsonWithNulls(_engine.MapCloudJobsPostingDetail(match, snap.CollectedAtUtc));
    }

    // ── /api/cloud/hiring (HIRE pane & People -> Hiring momentum tab) ────────

    [HttpGet("/api/cloud/hiring")]
    public async Task<IActionResult> GetHiringBoard([FromQuery] int limit = 20, [FromQuery] int offset = 0, CancellationToken ct = default)
    {
        var snaps = await _engine.GetBoardSnapshotsAsync(Math.Clamp(limit + offset, 8, 20), ct);
        var companies = snaps.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 50))
            .Select(_engine.BuildHiringSummary)
            .ToArray();

        return JsonWithNulls(new
        {
            generatedAt = DateTime.UtcNow.ToString("O"),
            proRequired = true,
            preview = false,
            total = snaps.Count,
            locked = 0,
            companies
        });
    }

    [HttpGet("/api/cloud/hiring/{symbol}")]
    public async Task<IActionResult> GetCompanyHiring(string symbol, CancellationToken ct = default)
    {
        var snapTask = _engine.GetCompanySnapshotAsync(symbol, null, ct);
        var peersTask = _engine.GetBoardSnapshotsAsync(8, ct);
        await Task.WhenAll(snapTask, peersTask);

        return JsonWithNulls(_engine.BuildHiringPayload(snapTask.Result, peersTask.Result, symbol));
    }

    [HttpGet("/api/cloud/hiring/moves")]
    public async Task<IActionResult> GetHiringMovesBoard(
        [FromQuery] int limit = 20,
        [FromQuery] int offset = 0,
        [FromQuery] string signal = "moves",
        CancellationToken ct = default)
    {
        var snaps = await _engine.GetBoardSnapshotsAsync(Math.Clamp(limit + offset, 8, 20), ct);
        var now = DateTime.UtcNow;
        var moves = snaps.Select(_engine.BuildHiringMove).Where(m => m != null).ToList();

        return JsonWithNulls(new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            week = now.Date.AddDays(-((7 + (now.DayOfWeek - DayOfWeek.Monday)) % 7)).ToString("yyyy-MM-dd'T'00:00:00Z"),
            filter = signal,
            total = moves.Count,
            locked = 0,
            coverage = new
            {
                measured = snaps.Count,
                signals = new { accelerating = moves.Count, slowing = 0, withPeers = 0 },
                unmeasured = 0,
                unmeasuredReasons = new { },
                computedAt = now.ToString("O"),
                baselineWeeks = 3
            },
            moves = moves.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 50)).ToArray()
        });
    }

    [HttpGet("/api/cloud/hiring/moves/{symbol}")]
    public async Task<IActionResult> GetCompanyHiringMoves(string symbol, CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(symbol, null, ct);
        return JsonWithNulls(_engine.BuildCompanyMovesPayload(snap, symbol));
    }

    [HttpGet("/api/cloud/hiring/signals/{group}")]
    public async Task<IActionResult> GetHiringSignalsBoard(string group, [FromQuery] string kind = "all", CancellationToken ct = default)
    {
        var snaps = await _engine.GetBoardSnapshotsAsync(8, ct);
        var now = DateTime.UtcNow;
        var g = group.Equals("anomalies", StringComparison.OrdinalIgnoreCase) ? "anomalies" : "expansion";

        return JsonWithNulls(new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            group = g,
            filter = kind,
            week = now.Date.AddDays(-((7 + (now.DayOfWeek - DayOfWeek.Monday)) % 7)).ToString("yyyy-MM-dd'T'00:00:00Z"),
            total = 0,
            locked = 0,
            coverage = new
            {
                measured = snaps.Count,
                counts = new { },
                held = new { },
                skipped = new { },
                watchedFrom = now.AddDays(-28).ToString("O"),
                watchedTo = now.ToString("O"),
                computedAt = now.ToString("O")
            },
            signals = Array.Empty<object>()
        });
    }

    [HttpGet("/api/cloud/hiring/signals/company/{symbol}")]
    public async Task<IActionResult> GetCompanyHiringSignals(string symbol, CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(symbol, null, ct);
        return JsonWithNulls(_engine.BuildCompanySignalsPayload(snap, symbol));
    }

    [HttpGet("/api/cloud/hiring/building")]
    public async Task<IActionResult> GetHiringBuildingBoard([FromQuery] string dimension = "all", CancellationToken ct = default)
    {
        var snaps = await _engine.GetBoardSnapshotsAsync(8, ct);
        var now = DateTime.UtcNow;

        return JsonWithNulls(new
        {
            generatedAt = now.ToString("O"),
            proRequired = true,
            preview = false,
            filter = dimension,
            week = now.Date.AddDays(-((7 + (now.DayOfWeek - DayOfWeek.Monday)) % 7)).ToString("yyyy-MM-dd'T'00:00:00Z"),
            total = 0,
            locked = 0,
            coverage = new
            {
                measured = snaps.Count,
                counts = new { },
                held = new { },
                skipped = new { },
                themeTitles = new { titles = 0, read = 0 },
                computedAt = now.ToString("O")
            },
            shifts = Array.Empty<object>()
        });
    }

    [HttpGet("/api/cloud/hiring/building/{symbol}")]
    public async Task<IActionResult> GetCompanyHiringBuilding(string symbol, CancellationToken ct = default)
    {
        var snap = await _engine.GetCompanySnapshotAsync(symbol, null, ct);
        return JsonWithNulls(_engine.BuildCompanyBuildingPayload(snap, symbol));
    }
}
