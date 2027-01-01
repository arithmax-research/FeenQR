using Microsoft.AspNetCore.Mvc;
using Server.Services;

namespace WebApp.Server.Controllers;

[ApiController]
[Route("api/notebook")]
public sealed class QuantNotebookController : ControllerBase
{
    private readonly QuantNotebookEngine _notebookEngine;
    private readonly QuantResearchStore _store;

    public QuantNotebookController(QuantNotebookEngine notebookEngine, QuantResearchStore store)
    {
        _notebookEngine = notebookEngine;
        _store = store;
    }

    [HttpPost("run")]
    public async Task<IActionResult> Run([FromBody] NotebookRunRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Code))
            return BadRequest(new { error = "Code is required." });

        // Server-side Python execution is disabled by default; enable explicitly (and keep behind auth / loopback).
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var enabled = cfg.GetValue<bool>("Notebook:EnableCodeExecution", false);
        var remote = HttpContext.Connection.RemoteIpAddress;
        var isLoopback = remote != null && System.Net.IPAddress.IsLoopback(remote);
        if (!enabled && !isLoopback)
            return StatusCode(403, new { error = "Notebook code execution is disabled." });
        var apiKey = cfg["Auth:ApiKey"];
        if (!string.IsNullOrEmpty(apiKey))
        {
            var supplied = Request.Headers["X-Api-Key"].ToString();
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(supplied), System.Text.Encoding.UTF8.GetBytes(apiKey)))
                return Unauthorized(new { error = "API key required." });
        }

        var result = await _notebookEngine.RunAsync(request, ct);
        return Ok(result);
    }

    [HttpGet("list")]
    public IActionResult ListNotebooks()
    {
        return Ok(new
        {
            notebooks = _store.ListNotebooks(),
            templates = _store.GetBuiltInTemplates(),
        });
    }

    [HttpPost("save")]
    public async Task<IActionResult> SaveNotebook([FromBody] SavedQuantNotebook request, CancellationToken ct)
    {
        if (request == null)
            return BadRequest(new { error = "Notebook payload is required." });

        var saved = await _store.SaveNotebookAsync(request, ct);
        return Ok(saved);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteNotebook(string id, CancellationToken ct)
    {
        var deleted = await _store.DeleteNotebookAsync(id, ct);
        return deleted ? NoContent() : NotFound(new { error = "Notebook not found." });
    }

    [HttpGet("notes")]
    public IActionResult ListNotes([FromQuery] string? symbol = null, [FromQuery] string? q = null)
    {
        return Ok(new
        {
            notes = _store.ListNotes(symbol, q),
        });
    }

    [HttpPost("notes")]
    public async Task<IActionResult> SaveNote([FromBody] ResearchNoteRecord request, CancellationToken ct)
    {
        if (request == null)
            return BadRequest(new { error = "Note payload is required." });

        var saved = await _store.SaveNoteAsync(request, ct);
        return Ok(saved);
    }

    [HttpDelete("notes/{id}")]
    public async Task<IActionResult> DeleteNote(string id, CancellationToken ct)
    {
        var deleted = await _store.DeleteNoteAsync(id, ct);
        return deleted ? NoContent() : NotFound(new { error = "Note not found." });
    }
}
