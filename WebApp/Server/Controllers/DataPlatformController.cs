#nullable enable

using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Services.DataPlatform;
using QuantResearchAgent.Services.Python;
using QuantResearchAgent.Services.Storage;
using Server.Services;

namespace Server.Controllers;

[ApiController]
[Route("api/platform")]
public sealed class DataPlatformController : ControllerBase
{
    private readonly MarketDataHub _hub;
    private readonly SqliteCacheStore _cacheStore;
    private readonly ConnectorCatalogService _connectors;
    private readonly DataMappingEngine _mapping;
    private readonly PythonExecutionPool _pythonPool;
    private readonly PersistentPythonWorker _pythonWorker;

    public DataPlatformController(
        MarketDataHub hub,
        SqliteCacheStore cacheStore,
        ConnectorCatalogService connectors,
        DataMappingEngine mapping,
        PythonExecutionPool pythonPool,
        PersistentPythonWorker pythonWorker)
    {
        _hub = hub;
        _cacheStore = cacheStore;
        _connectors = connectors;
        _mapping = mapping;
        _pythonPool = pythonPool;
        _pythonWorker = pythonWorker;
    }

    [HttpGet("datahub/diagnostics")]
    public ActionResult<object> GetDataHubDiagnostics() => Ok(new
    {
        hub = _hub.GetDiagnostics(),
        cache = _cacheStore.GetStats(),
    });

    [HttpGet("connectors")]
    public ActionResult<IReadOnlyList<ConnectorStatusRow>> ListConnectors([FromQuery] bool forAgent = false) =>
        Ok(forAgent ? _connectors.ListForAgent() : _connectors.ListAll());

    public sealed record ConnectorRunRequest(
        string Command,
        Dictionary<string, string?>? Args = null,
        bool ForceRefresh = false);

    [HttpPost("connectors/{name}/run")]
    public async Task<ActionResult<TabularResult>> RunConnector(
        string name,
        [FromBody] ConnectorRunRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return BadRequest(TabularResult.Fail(new SourceError(SourceErrorKind.BadArgs, "Command is required.")));
        }

        var result = await _connectors.RunAsync(name, request.Command, request.Args, ct, request.ForceRefresh);
        return result.Success ? Ok(result) : UnprocessableEntity(result);
    }

    public sealed record MappingPreviewRequest(TabularTable Source, MappingSpec Spec);

    [HttpPost("mapping/preview")]
    public ActionResult<MappingResult> PreviewMapping([FromBody] MappingPreviewRequest request)
    {
        if (request?.Source == null || request.Spec == null)
        {
            return BadRequest(new { error = "Source table and MappingSpec are required." });
        }

        return Ok(_mapping.Transform(request.Source, request.Spec));
    }

    [HttpGet("python/status")]
    public ActionResult<object> GetPythonStatus() => Ok(new
    {
        pool = _pythonPool.GetStats(),
        worker = _pythonWorker.GetStats(),
    });
}
