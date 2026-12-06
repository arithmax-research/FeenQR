using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BQuantController : ControllerBase
{
    private readonly QuantCrossSectionalEngine _crossSectional;
    private readonly QuantPortfolioBacktestEngine _portfolioBacktest;
    private readonly QuantRegimeMonteCarloEngine _regimeMc;
    private readonly ILogger<BQuantController> _logger;

    public BQuantController(
        QuantCrossSectionalEngine crossSectional,
        QuantPortfolioBacktestEngine portfolioBacktest,
        QuantRegimeMonteCarloEngine regimeMc,
        ILogger<BQuantController> logger)
    {
        _crossSectional = crossSectional;
        _portfolioBacktest = portfolioBacktest;
        _regimeMc = regimeMc;
        _logger = logger;
    }

    /// <summary>
    /// Cross-Sectional Factor Research: Spearman Rank IC, ICIR, t-stat, Factor Decay & Q5-Q1 Spread.
    /// </summary>
    [HttpPost("factor-ic")]
    public async Task<IActionResult> RunFactorIc([FromBody] FactorIcRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _crossSectional.RunFactorResearchAsync(request, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Factor IC research failed");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Multi-Asset Portfolio & Pairs Stat-Arb Walk-Forward Backtester.
    /// </summary>
    [HttpPost("portfolio-backtest")]
    public async Task<IActionResult> RunPortfolioBacktest([FromBody] PortfolioBacktestRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _portfolioBacktest.RunAsync(request, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Multi-asset portfolio backtest failed");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Cross-Asset Rolling Correlation Matrix, Market Regimes & Macro Shock Beta-Implied Impact.
    /// </summary>
    [HttpPost("regime-correlation")]
    public async Task<IActionResult> RunRegimeCorrelation([FromBody] RegimeCorrelationRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _regimeMc.RunRegimeAndCorrelationAsync(request, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Regime & correlation analysis failed");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Cholesky-Correlated Stochastic Monte Carlo Portfolio Simulator (P5/P25/P50/P75/P95 Fan Chart).
    /// </summary>
    [HttpPost("monte-carlo")]
    public async Task<IActionResult> RunMonteCarlo([FromBody] MonteCarloFanRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _regimeMc.RunMonteCarloFanAsync(request, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Monte Carlo fan simulation failed");
            return BadRequest(new { error = ex.Message });
        }
    }
}
