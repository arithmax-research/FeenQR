using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/brief")]
public sealed class MorningBriefController : ControllerBase
{
    private readonly QuantMorningBriefEngine _engine;

    public MorningBriefController(QuantMorningBriefEngine engine)
    {
        _engine = engine;
    }

    public sealed class GenerateBriefRequest
    {
        public bool UseLlm { get; set; } = true;
    }

    public sealed class SaveBriefNoteRequest
    {
        public string Title { get; set; } = string.Empty;
        public string Markdown { get; set; } = string.Empty;
        public string DeskPosture { get; set; } = "BALANCED";
    }

    [HttpGet("convergence")]
    public async Task<IActionResult> GetConvergence([FromQuery] bool refresh = false, CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GetConvergenceAsync(refresh, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("generate")]
    public async Task<IActionResult> GenerateBrief([FromBody] GenerateBriefRequest? req, CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GenerateMorningBriefAsync(req?.UseLlm ?? true, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("save-note")]
    public async Task<IActionResult> SaveBriefNote([FromBody] SaveBriefNoteRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Markdown))
            return BadRequest(new { error = "Brief markdown is required." });

        var note = await _engine.SaveBriefToResearchNotesAsync(req.Title, req.Markdown, req.DeskPosture, ct);
        return Ok(note);
    }
}
