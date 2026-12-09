#nullable enable

using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Services.Agents;

namespace Server.Controllers;

[ApiController]
[Route("api/agent-runtime")]
public sealed class AgentRuntimeController : ControllerBase
{
    private readonly ToolResultStore _resultStore;
    private readonly AgentJobRegistry _jobRegistry;
    private readonly TaskStateStore _taskStore;
    private readonly AgenticMemoryStore _memoryStore;

    public AgentRuntimeController(
        ToolResultStore resultStore,
        AgentJobRegistry jobRegistry,
        TaskStateStore taskStore,
        AgenticMemoryStore memoryStore)
    {
        _resultStore = resultStore;
        _jobRegistry = jobRegistry;
        _taskStore = taskStore;
        _memoryStore = memoryStore;
    }

    [HttpGet("results/{refId}")]
    public ActionResult<ResultPage> ReadResultPage(string refId, [FromQuery] int offset = 0, [FromQuery] int limit = 8192)
    {
        var page = _resultStore.ReadPage(refId, offset, limit);
        return page != null ? Ok(page) : NotFound(new { error = $"Result ref '{refId}' not found or expired." });
    }

    [HttpGet("jobs/{jobId}")]
    public async Task<ActionResult<AgentJobSnapshot>> GetJobStatus(
        string jobId,
        [FromQuery] string owner = "default",
        [FromQuery] int waitSeconds = 0,
        CancellationToken ct = default)
    {
        var snap = await _jobRegistry.WaitForStatusAsync(jobId, owner, TimeSpan.FromSeconds(waitSeconds), ct);
        return snap != null ? Ok(snap) : NotFound(new { error = $"Job '{jobId}' not found for owner '{owner}'." });
    }

    [HttpPost("jobs/{jobId}/cancel")]
    public ActionResult<object> CancelJob(string jobId, [FromQuery] string owner = "default")
    {
        bool ok = _jobRegistry.Cancel(jobId, owner);
        return ok ? Ok(new { cancelled = true, jobId }) : NotFound(new { error = $"Running job '{jobId}' not found for owner '{owner}'." });
    }

    [HttpGet("tasks")]
    public ActionResult<IReadOnlyList<AgenticTaskState>> ListTasks([FromQuery] string? personaId = null) =>
        Ok(_taskStore.List(personaId));

    [HttpGet("tasks/{id}")]
    public ActionResult<AgenticTaskState> GetTask(string id)
    {
        var task = _taskStore.Get(id);
        return task != null ? Ok(task) : NotFound(new { error = $"Task '{id}' not found." });
    }

    public sealed record ProvideAnswerRequest(string Answer);

    [HttpPost("tasks/{id}/answer")]
    public ActionResult<object> AnswerTaskQuestion(string id, [FromBody] ProvideAnswerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Answer))
            return BadRequest(new { error = "Answer is required." });

        bool ok = _taskStore.ProvideAnswer(id, request.Answer);
        return ok ? Ok(new { accepted = true, id }) : NotFound(new { error = $"Task '{id}' not found." });
    }

    [HttpGet("memory/{personaId}/search")]
    public ActionResult<object> SearchMemory(string personaId, [FromQuery] string q = "", [FromQuery] int topK = 5) => Ok(new
    {
        personaId,
        query = q,
        reflexions = _memoryStore.SearchReflexions(personaId, q, topK),
        skills = _memoryStore.SearchSkills(personaId, q, topK),
        facts = _memoryStore.SearchFacts(personaId, q, topK),
    });
}
