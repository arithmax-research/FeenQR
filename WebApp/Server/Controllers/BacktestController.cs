using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BacktestController : ControllerBase
{
    private readonly QuantBacktestEngine _engine;
    private readonly ILogger<BacktestController> _logger;

    public BacktestController(QuantBacktestEngine engine, ILogger<BacktestController> logger)
    {
        _engine = engine;
        _logger = logger;
    }

    [HttpGet("strategies")]
    public IActionResult ListStrategies()
    {
        return Ok(new[]
        {
            new { id = "sma_crossover", name = "SMA Crossover", description = "Long when Fast SMA > Slow SMA; flat when below." },
            new { id = "ema_crossover", name = "EMA Crossover", description = "Exponential moving average trend-following crossover." },
            new { id = "rsi_mean_reversion", name = "RSI Mean Reversion", description = "Enter when RSI <= oversold, exit when RSI >= overbought." },
            new { id = "bollinger_breakout", name = "Bollinger Mean Reversion", description = "Buy lower Bollinger band touch, exit at moving mean." },
            new { id = "macd_momentum", name = "MACD Momentum", description = "Long when MACD(12,26) crosses above Signal(9)." },
            new { id = "buy_and_hold", name = "Buy & Hold", description = "Passive benchmark comparison." },
        });
    }

    [HttpPost("run")]
    public async Task<IActionResult> Run([FromBody] BacktestRequest request, CancellationToken ct)
    {
        try
        {
            var tearsheet = await _engine.RunAsync(request, ct);
            return Ok(tearsheet);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backtest failed for {Symbol}", request.Symbol);
            return BadRequest(new { error = ex.Message });
        }
    }
}
