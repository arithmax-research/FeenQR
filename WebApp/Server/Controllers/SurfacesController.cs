using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/surfaces")]
public sealed class SurfacesController : ControllerBase
{
    private readonly QuantSurfaceEngine _engine;

    public SurfacesController(QuantSurfaceEngine engine)
    {
        _engine = engine;
    }

    [HttpGet("catalog")]
    public ActionResult<IReadOnlyList<SurfaceCategorySpec>> GetCatalog() =>
        Ok(_engine.GetCatalog());

    [HttpPost("compute")]
    public async Task<ActionResult<SurfaceGridResult>> ComputeSurface(
        [FromBody] SurfaceRequest request,
        CancellationToken ct)
    {
        var result = await _engine.ComputeSurfaceAsync(request ?? new SurfaceRequest(), ct);
        return Ok(result);
    }

    [HttpGet("deriv-chain")]
    public async Task<ActionResult<DerivChainSnapshot>> GetDerivChain(
        [FromQuery] string symbol = "SPY",
        [FromQuery] long? expiration = null,
        CancellationToken ct = default)
    {
        var result = await _engine.GetDerivativesChainAsync(symbol, expiration, ct);
        return Ok(result);
    }
}
