using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class OptionsDerivativesController : ControllerBase
{
    private readonly QuantOptionsEngine _optionsEngine;
    private readonly ILogger<OptionsDerivativesController> _logger;

    public OptionsDerivativesController(
        QuantOptionsEngine optionsEngine,
        ILogger<OptionsDerivativesController> logger)
    {
        _optionsEngine = optionsEngine;
        _logger = logger;
    }

    /// <summary>
    /// Live Black-Scholes Greeks, Gamma Exposure (GEX), Max Pain, Call/Put Walls & IV Skew.
    /// </summary>
    [HttpGet("analytics")]
    public async Task<IActionResult> GetAnalytics(
        [FromQuery] string symbol = "NVDA",
        [FromQuery] long? expiration = null,
        CancellationToken ct = default)
    {
        try
        {
            var result = await _optionsEngine.AnalyzeChainAsync(symbol, expiration, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error computing options analytics for {Symbol}", symbol);
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Multi-leg strategy payoff curve & net Black-Scholes Greeks.
    /// </summary>
    [HttpPost("payoff")]
    public IActionResult ComputePayoff([FromBody] OptionsPayoffRequest request)
    {
        try
        {
            var result = _optionsEngine.ComputePayoff(request);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error computing options payoff for {Symbol}", request.Symbol);
            return BadRequest(new { error = ex.Message });
        }
    }
}
