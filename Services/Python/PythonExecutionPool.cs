#nullable enable

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuantResearchAgent.Services.Security;

namespace QuantResearchAgent.Services.Python;

public sealed class PythonRunOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public string? WorkingDirectory { get; set; }
    public IReadOnlyList<string>? CredentialAllowlist { get; set; }
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; set; }
    public string? StdinData { get; set; }
    public bool ExpectJson { get; set; }
    public int MaxOutputBytes { get; set; } = 2 * 1024 * 1024;
    public bool IsolatedMode { get; set; } = true;
    public bool StreamStdout { get; set; } = false;
    public Action<string>? OnStderrLine { get; set; }
}

public sealed record PythonRunResult(
    bool Success,
    int ExitCode,
    string Stdout,
    string Stderr,
    long ElapsedMs,
    bool TimedOut,
    bool OutputTruncated,
    string? ErrorMessage = null);

public sealed record PythonPoolStats(
    int MaxConcurrent,
    int ActiveCount,
    int QueuedCount,
    long TotalExecuted,
    long TotalTimedOut);

/// <summary>
/// Bounded-concurrency Python subprocess pool modeled on Fincept's PythonRunner.h:
/// - Concurrency cap via SemaphoreSlim (default 3)
/// - Least-privilege environment: clears inherited env and injects ONLY safe OS vars + CredentialAllowlist
/// - Stdin payload transport (avoids leaking secrets in /proc/&lt;pid&gt;/cmdline)
/// - ExpectJson=true rejects exit-0 {"error": ...} laundering
/// - MaxOutputBytes guard + entire-process-tree cancellation/timeout kill
/// </summary>
public sealed class PythonExecutionPool : IDisposable
{
    private static readonly string[] SafeBaselineEnvKeys =
    [
        "PATH", "HOME", "LANG", "LC_ALL", "LC_CTYPE",
        "TMPDIR", "TEMP", "TMP", "SYSTEMROOT", "WINDIR",
        "PYTHONPATH", "VIRTUAL_ENV"
    ];

    private readonly SecureCredentialVault? _vault;
    private readonly ILogger<PythonExecutionPool>? _logger;
    private readonly SemaphoreSlim _semaphore;
    private readonly int _maxConcurrent;

    private int _activeCount;
    private int _queuedCount;
    private long _totalExecuted;
    private long _totalTimedOut;

    public PythonExecutionPool(
        SecureCredentialVault? vault = null,
        int maxConcurrent = 3,
        ILogger<PythonExecutionPool>? logger = null)
    {
        _vault = vault;
        _maxConcurrent = Math.Max(1, maxConcurrent);
        _semaphore = new SemaphoreSlim(_maxConcurrent, _maxConcurrent);
        _logger = logger;
    }

    public static string ResolvePythonExecutable()
    {
        var envPy = Environment.GetEnvironmentVariable("FEENQR_PYTHON_EXE");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy)) return envPy;
        if (File.Exists("/usr/bin/python3")) return "/usr/bin/python3";
        return "python3";
    }

    public PythonPoolStats GetStats() => new(
        MaxConcurrent: _maxConcurrent,
        ActiveCount: Volatile.Read(ref _activeCount),
        QueuedCount: Volatile.Read(ref _queuedCount),
        TotalExecuted: Interlocked.Read(ref _totalExecuted),
        TotalTimedOut: Interlocked.Read(ref _totalTimedOut));

    public async Task<PythonRunResult> RunAsync(
        IReadOnlyList<string> scriptArgs,
        PythonRunOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new PythonRunOptions();
        var sw = Stopwatch.StartNew();

        Interlocked.Increment(ref _queuedCount);
        try
        {
            await _semaphore.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _queuedCount);
        }

        Interlocked.Increment(ref _activeCount);
        Interlocked.Increment(ref _totalExecuted);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ResolvePythonExecutable(),
                WorkingDirectory = !string.IsNullOrWhiteSpace(options.WorkingDirectory)
                    ? options.WorkingDirectory
                    : Directory.GetCurrentDirectory(),
                RedirectStandardInput = options.StdinData != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            if (options.IsolatedMode)
            {
                psi.ArgumentList.Add("-I");
                psi.ArgumentList.Add("-B");
            }
            else
            {
                psi.ArgumentList.Add("-B");
            }

            foreach (var arg in scriptArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            // Least-privilege environment: strip EVERYTHING, restore baseline OS vars + allowlisted secrets only
            psi.Environment.Clear();
            foreach (var safeKey in SafeBaselineEnvKeys)
            {
                var val = Environment.GetEnvironmentVariable(safeKey);
                if (!string.IsNullOrEmpty(val))
                {
                    psi.Environment[safeKey] = val;
                }
            }

            if (options.CredentialAllowlist is { Count: > 0 })
            {
                if (_vault != null)
                {
                    foreach (var kv in _vault.ResolveAllowlisted(options.CredentialAllowlist))
                    {
                        psi.Environment[kv.Key] = kv.Value;
                    }
                }
                else
                {
                    foreach (var key in options.CredentialAllowlist)
                    {
                        var val = Environment.GetEnvironmentVariable(key);
                        if (!string.IsNullOrEmpty(val)) psi.Environment[key] = val;
                    }
                }
            }

            if (options.ExtraEnvironment != null)
            {
                foreach (var kv in options.ExtraEnvironment)
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }

            using var proc = new Process { StartInfo = psi };
            var stdoutSb = new StringBuilder();
            var stderrSb = new StringBuilder();
            var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long totalOutputBytes = 0;
            int truncated = 0;
            object outLock = new();

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    stdoutDone.TrySetResult();
                    return;
                }
                int bytes = Encoding.UTF8.GetByteCount(e.Data) + 1;
                lock (outLock)
                {
                    if (totalOutputBytes + bytes > options.MaxOutputBytes)
                    {
                        if (Interlocked.Exchange(ref truncated, 1) == 0)
                        {
                            try { proc.Kill(entireProcessTree: true); } catch { }
                        }
                        return;
                    }
                    totalOutputBytes += bytes;
                    stdoutSb.AppendLine(e.Data);
                }
            };

            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    stderrDone.TrySetResult();
                    return;
                }
                if (options.OnStderrLine != null)
                {
                    try { options.OnStderrLine(e.Data); } catch { }
                }
                int bytes = Encoding.UTF8.GetByteCount(e.Data) + 1;
                lock (outLock)
                {
                    if (totalOutputBytes + bytes > options.MaxOutputBytes)
                    {
                        if (Interlocked.Exchange(ref truncated, 1) == 0)
                        {
                            try { proc.Kill(entireProcessTree: true); } catch { }
                        }
                        return;
                    }
                    totalOutputBytes += bytes;
                    stderrSb.AppendLine(e.Data);
                }
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            if (options.StdinData != null)
            {
                await proc.StandardInput.WriteAsync(options.StdinData);
                await proc.StandardInput.FlushAsync();
                proc.StandardInput.Close();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(options.Timeout);

            bool timedOut = false;
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                Interlocked.Increment(ref _totalTimedOut);
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            await Task.WhenAll(
                stdoutDone.Task.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { }),
                stderrDone.Task.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { }));

            sw.Stop();
            var stdout = stdoutSb.ToString().TrimEnd('\r', '\n');
            var stderr = stderrSb.ToString().TrimEnd('\r', '\n');
            bool wasTruncated = Volatile.Read(ref truncated) == 1;

            if (timedOut)
            {
                return new PythonRunResult(false, -1, stdout, stderr, sw.ElapsedMilliseconds, true, wasTruncated,
                    $"Python process timed out after {options.Timeout.TotalSeconds:F1}s");
            }

            if (wasTruncated)
            {
                return new PythonRunResult(false, proc.ExitCode, stdout, stderr, sw.ElapsedMilliseconds, false, true,
                    $"Python output exceeded {options.MaxOutputBytes} bytes limit");
            }

            bool success = proc.ExitCode == 0;
            string? errMsg = success ? null : (string.IsNullOrWhiteSpace(stderr) ? $"Exited with code {proc.ExitCode}" : stderr);

            // ExpectJson invariant: reject exit-0 {"error": ...} responses
            if (success && options.ExpectJson)
            {
                try
                {
                    using var doc = JsonDocument.Parse(stdout);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("error", out var errProp) &&
                        errProp.ValueKind != JsonValueKind.Null)
                    {
                        var errText = errProp.ValueKind == JsonValueKind.String
                            ? errProp.GetString()
                            : errProp.GetRawText();
                        if (!string.IsNullOrWhiteSpace(errText))
                        {
                            success = false;
                            errMsg = errText;
                        }
                    }
                }
                catch (JsonException ex)
                {
                    success = false;
                    errMsg = $"Expected valid JSON output: {ex.Message}";
                }
            }

            return new PythonRunResult(success, proc.ExitCode, stdout, stderr, sw.ElapsedMilliseconds, false, false, errMsg);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.LogWarning(ex, "PythonExecutionPool execution error");
            return new PythonRunResult(false, -1, string.Empty, ex.Message, sw.ElapsedMilliseconds, false, false, ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCount);
            _semaphore.Release();
        }
    }

    public void Dispose()
    {
        _semaphore.Dispose();
    }
}
