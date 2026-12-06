using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/supplygov")]
public sealed class SupplyChainGovController : ControllerBase
{
    private readonly QuantSupplyChainGovEngine _engine;

    public SupplyChainGovController(QuantSupplyChainGovEngine engine)
    {
        _engine = engine;
    }

    [HttpGet("chokepoints")]
    public async Task<IActionResult> GetChokepoints(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetMaritimeChokepointsAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("commodities-gold")]
    public async Task<IActionResult> GetCommoditiesGold(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetCommoditiesGoldIntelAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("gov-fiscal")]
    public async Task<IActionResult> GetGovFiscal(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetGovContractsFiscalAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
