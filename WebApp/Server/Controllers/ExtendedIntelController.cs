using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/extintel")]
public sealed class ExtendedIntelController : ControllerBase
{
    private readonly QuantExtendedIntelEngine _engine;

    public ExtendedIntelController(QuantExtendedIntelEngine engine)
    {
        _engine = engine;
    }

    [HttpGet("tech-cyber")]
    public async Task<IActionResult> GetTechCyber(CancellationToken ct)
    {
        try { return Ok(await _engine.GetTechCyberAsync(ct)); }
        catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
    }

    [HttpGet("energy-minerals")]
    public async Task<IActionResult> GetEnergyMinerals(CancellationToken ct)
    {
        try { return Ok(await _engine.GetEnergyMineralsAsync(ct)); }
        catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
    }

    [HttpGet("hazards")]
    public async Task<IActionResult> GetHazards(CancellationToken ct)
    {
        try { return Ok(await _engine.GetLiveHazardsAsync(ct)); }
        catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
    }

    [HttpGet("alt-pulse")]
    public async Task<IActionResult> GetAltPulse(CancellationToken ct)
    {
        try { return Ok(await _engine.GetAltPulseAsync(ct)); }
        catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
    }

    [HttpGet("progress")]
    public async Task<IActionResult> GetProgress(CancellationToken ct)
    {
        try { return Ok(await _engine.GetProgressGoodNewsAsync(ct)); }
        catch (Exception ex) { return StatusCode(500, new { error = ex.Message }); }
    }
}
