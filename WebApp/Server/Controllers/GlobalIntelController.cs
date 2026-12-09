using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/intel")]
public sealed class GlobalIntelController : ControllerBase
{
    private readonly QuantGlobalIntelEngine _engine;

    public GlobalIntelController(QuantGlobalIntelEngine engine)
    {
        _engine = engine;
    }

    public sealed class AddMonitorRequest
    {
        public string Name { get; set; } = string.Empty;
        public List<string> Keywords { get; set; } = new();
        public string Severity { get; set; } = "HIGH";
    }

    [HttpGet("wire")]
    public async Task<IActionResult> GetWire(
        [FromQuery] string? category = null,
        [FromQuery] string? q = null,
        [FromQuery] int limit = 80,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GetIntelWireAsync(category, q, limit, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("monitors")]
    public IActionResult ListMonitors() => Ok(_engine.ListMonitors());

    [HttpPost("monitors")]
    public IActionResult AddMonitor([FromBody] AddMonitorRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Keywords.Count == 0)
            return BadRequest(new { error = "Name and at least one keyword are required." });

        return Ok(_engine.AddMonitor(req.Name, req.Keywords, req.Severity));
    }

    [HttpDelete("monitors/{id}")]
    public IActionResult DeleteMonitor(string id)
    {
        return _engine.DeleteMonitor(id) ? Ok(new { deleted = true, id }) : NotFound(new { error = "Monitor not found" });
    }

    [HttpGet("country-risk")]
    public async Task<IActionResult> GetCountryRisk(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetCountryRiskAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("global-macro-map")]
    public async Task<IActionResult> GetGlobalMacroMap(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetGlobalMacroMapAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("country/{iso2}")]
    public async Task<IActionResult> GetCountryDossier(string iso2, [FromQuery] string? name = null, CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GetCountryDossierAsync(iso2, name, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("ofac/search")]
    public async Task<IActionResult> SearchOfac(
        [FromQuery] string? q = null,
        [FromQuery] string? type = null,
        [FromQuery] int limit = 80,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.SearchOfacAsync(q, type, limit, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("polymarket")]
    public async Task<IActionResult> GetPolymarket(
        [FromQuery] string? category = null,
        [FromQuery] int limit = 40,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GetPolymarketOddsAsync(category, limit, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
