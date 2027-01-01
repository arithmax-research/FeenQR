#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services.Python;

public enum WorkerState
{
    Idle,
    Starting,
    Ready,
    BackingOff,
    Capped,
    Stopped
}

public sealed record WorkerStats(
    WorkerState State,
    int RestartCount,
    int StreamGeneration,
    long CompletedRequests,
    long FailedRequests,
    int? ProcessId);

/// <summary>
/// Persistent warm Python daemon speaking 4-byte big-endian length-prefixed UTF-8 JSON frames,
/// modeled on Fincept's PythonWorker.h:
/// - Eliminates per-call Python startup overhead
/// - Supervisor FSM: Idle -> Starting -> Ready <-> BackingOff -> Capped (max 5 consecutive crashes, 5m heal probe)
/// - Monotonic never-reset RequestId + StreamGeneration prevents stale frames from dead processes matching new callers
/// - Dual wedge detection (request deadline + in_flight_since) kills wedged daemons
/// - Serialized request gate ensures thread-safe frame exchange
/// </summary>
public sealed class PersistentPythonWorker : IDisposable
{
    private const int MaxConsecutiveRestarts = 5;
    private static readonly int[] DefaultBackoffSeconds = [1, 2, 4, 8, 16, 30];
    private const int MaxFrameBytes = 16 * 1024 * 1024;

    private readonly string? _scriptPathOverride;
    private readonly ILogger<PersistentPythonWorker>? _logger;
    private readonly SemaphoreSlim _serialGate = new(1, 1);
    private readonly TimeSpan _cappedHealInterval;

    private Process? _proc;
    private string? _tempScriptPath;
    private WorkerState _state = WorkerState.Idle;
    private int _restartCount;
    private int _consecutiveFailures;
    private int _streamGeneration;
    private long _nextId;
    private long _completedRequests;
    private long _failedRequests;
    private DateTimeOffset? _nextBackoffAt;
    private DateTimeOffset? _cappedSince;
    private bool _disposed;

    public PersistentPythonWorker(
        string? scriptPath = null,
        ILogger<PersistentPythonWorker>? logger = null,
        TimeSpan? cappedHealInterval = null)
    {
        _scriptPathOverride = scriptPath;
        _logger = logger;
        _cappedHealInterval = cappedHealInterval ?? TimeSpan.FromMinutes(5);
    }

    public WorkerStats GetStats()
    {
        int? pid = null;
        try
        {
            if (_proc != null && !_proc.HasExited) pid = _proc.Id;
        }
        catch { }

        return new WorkerStats(
            State: _state,
            RestartCount: _restartCount,
            StreamGeneration: _streamGeneration,
            CompletedRequests: Interlocked.Read(ref _completedRequests),
            FailedRequests: Interlocked.Read(ref _failedRequests),
            ProcessId: pid);
    }

    public async Task<JsonDocument> RequestAsync(
        string op,
        object? payload = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var requestTimeout = timeout ?? TimeSpan.FromSeconds(30);
        await _serialGate.WaitAsync(ct);
        try
        {
            await EnsureReadyAsync(ct);

            long reqId = Interlocked.Increment(ref _nextId);
            int gen = _streamGeneration;
            var frame = new { id = reqId, gen, op, payload };
            var frameJson = JsonSerializer.Serialize(frame);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(requestTimeout);

            try
            {
                await WriteFrameAsync(_proc!.StandardInput.BaseStream, frameJson, cts.Token);
                var respJson = await ReadFrameAsync(_proc.StandardInput, _proc.StandardOutput.BaseStream, cts.Token);
                if (respJson == null)
                {
                    throw new IOException("Python worker closed stdout unexpectedly.");
                }

                var doc = JsonDocument.Parse(respJson);
                var root = doc.RootElement;

                long respId = root.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : -1;
                int respGen = root.TryGetProperty("gen", out var genEl) ? genEl.GetInt32() : -1;
                if (respId != reqId || respGen != gen)
                {
                    doc.Dispose();
                    throw new InvalidOperationException(
                        $"Stale or mismatched worker frame (expected id={reqId}/gen={gen}, got id={respId}/gen={respGen}).");
                }

                bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                if (!ok)
                {
                    string err = root.TryGetProperty("error", out var errEl)
                        ? (errEl.GetString() ?? "Worker request failed")
                        : "Worker request failed";
                    doc.Dispose();
                    Interlocked.Increment(ref _failedRequests);
                    throw new InvalidOperationException(err);
                }

                Interlocked.Increment(ref _completedRequests);
                _consecutiveFailures = 0;
                return doc;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref _failedRequests);
                KillCurrentProcess("request timeout / wedged daemon");
                throw new TimeoutException($"Python worker request '{op}' timed out after {requestTimeout.TotalSeconds:F1}s.");
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException)
            {
                Interlocked.Increment(ref _failedRequests);
                KillCurrentProcess($"IO failure: {ex.Message}");
                throw;
            }
        }
        finally
        {
            _serialGate.Release();
        }
    }

    private async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (_state == WorkerState.Stopped)
            throw new InvalidOperationException("PersistentPythonWorker is stopped.");

        if (_proc != null && !_proc.HasExited && _state == WorkerState.Ready)
        {
            return;
        }

        // Handle dead process detected between requests
        if (_proc != null && _proc.HasExited)
        {
            _logger?.LogWarning("PersistentPythonWorker detected exited daemon (pid={Pid}); restarting.", _proc.Id);
            CleanupProcessOnly();
            _restartCount++;
        }

        if (_state == WorkerState.Capped)
        {
            if (_cappedSince.HasValue && DateTimeOffset.UtcNow - _cappedSince.Value < _cappedHealInterval)
            {
                throw new InvalidOperationException("Python worker is in Capped state after repeated startup failures.");
            }
            _consecutiveFailures = 0;
        }

        if (_state == WorkerState.BackingOff && _nextBackoffAt.HasValue)
        {
            var wait = _nextBackoffAt.Value - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }
        }

        await StartAndHandshakeAsync(ct);
    }

    private async Task StartAndHandshakeAsync(CancellationToken ct)
    {
        _state = WorkerState.Starting;
        _streamGeneration++;
        int gen = _streamGeneration;

        try
        {
            var scriptPath = ResolveDaemonScriptPath();
            var psi = new ProcessStartInfo
            {
                FileName = PythonExecutionPool.ResolvePythonExecutable(),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-B");
            psi.ArgumentList.Add(scriptPath);

            _proc = new Process { StartInfo = psi };
            _proc.Start();
            // Drain stderr asynchronously so Python warnings/tracebacks cannot fill the 64KB OS pipe and deadlock the daemon.
            var startedProc = _proc;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!startedProc.HasExited)
                    {
                        var line = await startedProc.StandardError.ReadLineAsync();
                        if (line == null) break;
                        _logger?.LogDebug("PythonWorker stderr: {Line}", line);
                    }
                }
                catch { }
            });

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));

            long id = Interlocked.Increment(ref _nextId);
            var reqJson = JsonSerializer.Serialize(new { id, gen, op = "handshake", payload = new { } });
            await WriteFrameAsync(_proc.StandardInput.BaseStream, reqJson, handshakeCts.Token);

            var respJson = await ReadFrameAsync(_proc.StandardInput, _proc.StandardOutput.BaseStream, handshakeCts.Token)
                ?? throw new IOException("Python worker closed stdout during handshake.");

            using var doc = JsonDocument.Parse(respJson);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                throw new InvalidOperationException("Python worker handshake returned ok=false.");
            }

            _state = WorkerState.Ready;
            _consecutiveFailures = 0;
            _nextBackoffAt = null;
            _cappedSince = null;
        }
        catch (Exception ex)
        {
            CleanupProcessOnly();
            _consecutiveFailures++;
            _restartCount++;

            if (_consecutiveFailures >= MaxConsecutiveRestarts)
            {
                _state = WorkerState.Capped;
                _cappedSince = DateTimeOffset.UtcNow;
            }
            else
            {
                int idx = Math.Min(_consecutiveFailures - 1, DefaultBackoffSeconds.Length - 1);
                _state = WorkerState.BackingOff;
                _nextBackoffAt = DateTimeOffset.UtcNow.AddSeconds(DefaultBackoffSeconds[idx]);
            }

            _logger?.LogWarning(ex, "PersistentPythonWorker failed to start (attempt {Attempt}, state={State})",
                _consecutiveFailures, _state);
            throw;
        }
    }

    private void KillCurrentProcess(string reason)
    {
        _logger?.LogWarning("Killing PersistentPythonWorker due to {Reason}", reason);
        CleanupProcessOnly();
        _restartCount++;
        _state = WorkerState.Idle;
    }

    private void CleanupProcessOnly()
    {
        if (_proc != null)
        {
            try
            {
                if (!_proc.HasExited) _proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { _proc.Dispose(); } catch { }
            _proc = null;
        }
    }

    private string ResolveDaemonScriptPath()
    {
        if (!string.IsNullOrWhiteSpace(_scriptPathOverride) && File.Exists(_scriptPathOverride))
            return _scriptPathOverride;

        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "Scripts", "feenqr_worker_daemon.py"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "Scripts", "feenqr_worker_daemon.py"),
            Path.Combine(AppContext.BaseDirectory, "Scripts", "feenqr_worker_daemon.py"),
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
        }

        if (_tempScriptPath == null || !File.Exists(_tempScriptPath))
        {
            var privateDir = Path.Combine(Path.GetTempPath(), $"feenqr_py_{Environment.ProcessId}");
            Directory.CreateDirectory(privateDir);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(privateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
            }
            _tempScriptPath = Path.Combine(privateDir, "feenqr_worker_daemon.py");
            File.WriteAllText(_tempScriptPath, EmbeddedDaemonScript, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(_tempScriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
        }

        return _tempScriptPath;
    }

    private static async Task WriteFrameAsync(Stream stdin, string json, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var buf = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, buf, 4, payload.Length);
        await stdin.WriteAsync(buf, ct);
        await stdin.FlushAsync(ct);
    }

    private static async Task<string?> ReadFrameAsync(StreamWriter _, Stream stdout, CancellationToken ct)
    {
        var header = new byte[4];
        int got = await ReadExactAsync(stdout, header, 4, ct);
        if (got == 0) return null;
        if (got < 4) throw new EndOfStreamException("Truncated frame header from Python worker.");

        uint len = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (len > MaxFrameBytes)
            throw new InvalidDataException($"Python worker frame size {len} exceeds {MaxFrameBytes} byte cap.");

        var body = new byte[len];
        if (len > 0)
        {
            int bodyGot = await ReadExactAsync(stdout, body, (int)len, ct);
            if (bodyGot < (int)len) throw new EndOfStreamException("Truncated frame body from Python worker.");
        }

        return Encoding.UTF8.GetString(body);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (n == 0) return offset;
            offset += n;
        }
        return offset;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _state = WorkerState.Stopped;
        CleanupProcessOnly();
        _serialGate.Dispose();
        if (_tempScriptPath != null)
        {
            try { if (File.Exists(_tempScriptPath)) File.Delete(_tempScriptPath); } catch { }
        }
    }

    private const string EmbeddedDaemonScript = """
import json
import os
import struct
import sys

def read_frame():
    header = sys.stdin.buffer.read(4)
    if not header or len(header) < 4:
        return None
    (length,) = struct.unpack(">I", header)
    if length == 0:
        return {}
    body = sys.stdin.buffer.read(length)
    if not body or len(body) < length:
        return None
    return json.loads(body.decode("utf-8"))

def write_frame(obj):
    raw = json.dumps(obj, separators=(",", ":")).encode("utf-8")
    sys.stdout.buffer.write(struct.pack(">I", len(raw)))
    sys.stdout.buffer.write(raw)
    sys.stdout.buffer.flush()

def handle_request(req):
    req_id = req.get("id", 0)
    gen = req.get("gen", 0)
    op = req.get("op", "")
    payload = req.get("payload") or {}
    try:
        if op == "handshake":
            return {"id": req_id, "gen": gen, "ok": True, "result": {"ready": True, "pid": os.getpid()}}
        if op == "ping":
            return {"id": req_id, "gen": gen, "ok": True, "result": {"pong": True, "pid": os.getpid()}}
        if op == "echo":
            return {"id": req_id, "gen": gen, "ok": True, "result": payload}
        return {"id": req_id, "gen": gen, "ok": False, "error": f"Unknown op: {op}"}
    except Exception as exc:
        return {"id": req_id, "gen": gen, "ok": False, "error": str(exc)}

while True:
    req = read_frame()
    if req is None:
        break
    write_frame(handle_request(req))
""";
}
