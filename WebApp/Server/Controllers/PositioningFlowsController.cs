using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/positioning")]
public sealed class PositioningFlowsController : ControllerBase
{
    private readonly QuantPositioningRatesEngine _engine;

    public PositioningFlowsController(QuantPositioningRatesEngine engine)
    {
        _engine = engine;
    }

    [HttpGet("cot")]
    public async Task<IActionResult> GetCot(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetCotPositioningAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("g10-curves")]
    public async Task<IActionResult> GetG10Curves(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetG10YieldCurvesAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("sec-8k")]
    public async Task<IActionResult> GetSec8K([FromQuery] int limit = 60, [FromQuery] string? item = null, CancellationToken ct = default)
    {
        try
        {
            return Ok(await _engine.GetSec8KEventWireAsync(limit, item, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("sentiment-liquidity")]
    public async Task<IActionResult> GetSentimentLiquidity(CancellationToken ct)
    {
        try
        {
            return Ok(await _engine.GetSentimentLiquidityAsync(ct));
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
