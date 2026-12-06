using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MarketsCreditController : ControllerBase
{
    private readonly QuantMarketsCreditEngine _engine;
    private readonly ILogger<MarketsCreditController> _logger;

    public MarketsCreditController(QuantMarketsCreditEngine engine, ILogger<MarketsCreditController> logger)
    {
        _engine = engine;
        _logger = logger;
    }

    [HttpGet("credit-rates")]
    public async Task<IActionResult> GetCreditRates(CancellationToken ct)
    {
        try { return Ok(await _engine.GetCreditAndRatesAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "Credit & rates fetch failed"); return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("bond-yas")]
    public IActionResult ComputeBondYas([FromBody] BondYasRequest request)
    {
        try { return Ok(_engine.ComputeBondYas(request)); }
        catch (Exception ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("sec-intel")]
    public async Task<IActionResult> GetSecIntel([FromQuery] string symbol = "NVDA", CancellationToken ct = default)
    {
        try { return Ok(await _engine.GetSecIntelligenceAsync(symbol, ct)); }
        catch (Exception ex) { _logger.LogError(ex, "SEC intel failed for {Symbol}", symbol); return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("etf-holdings")]
    public async Task<IActionResult> GetEtfHoldings([FromQuery] string symbol = "SPY", CancellationToken ct = default)
    {
        try { return Ok(await _engine.GetEtfHoldingsAsync(symbol, ct)); }
        catch (Exception ex) { _logger.LogError(ex, "ETF holdings failed for {Symbol}", symbol); return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("futures-commodities")]
    public async Task<IActionResult> GetFuturesBoard(CancellationToken ct)
    {
        try { return Ok(await _engine.GetFuturesBoardAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "Futures board failed"); return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("crypto-defi")]
    public async Task<IActionResult> GetCryptoDefi(CancellationToken ct)
    {
        try { return Ok(await _engine.GetCryptoDefiAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "Crypto DeFi TVL failed"); return BadRequest(new { error = ex.Message }); }
    }
}
