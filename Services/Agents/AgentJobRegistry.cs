#nullable enable

namespace QuantResearchAgent.Services.Agents;

public enum AgentJobStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
    TimedOut
}

public sealed record AgentJobSnapshot(
    string JobId,
    string Owner,
    string ToolName,
    AgentJobStatus Status,
    long ElapsedMs,
    long TimeoutMs,
    string? ResultJson,
    string? ErrorMessage,
    bool Collected);

/// <summary>
/// Long-polling async job receipt registry modeled on Fincept's mcp/JobRegistry.h:
/// - Fast calls complete inline within inlineWait (<= 25s)
/// - Slow calls return a Running job_id and support long-polling WaitForStatusAsync (<= 30s)
/// - Reports both ElapsedMs and TimeoutMs so LLM callers distinguish slow from wedged
/// - Strictly enforces caller Owner isolation
/// - TTL cleanup (15m finished, 60s collected, max 128 jobs)
/// </summary>
public sealed class AgentJobRegistry
{
    public const int MaxJobs = 128;
    public const int MaxInlineWaitSeconds = 25;
    public const int MaxPollWaitSeconds = 30;

    private static readonly TimeSpan FinishedTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CollectedTtl = TimeSpan.FromSeconds(60);

    private sealed class JobEntry
    {
        public string JobId { get; init; } = string.Empty;
        public string Owner { get; init; } = string.Empty;
        public string ToolName { get; init; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; init; }
        public long TimeoutMs { get; init; }
        public AgentJobStatus Status { get; set; } = AgentJobStatus.Running;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public DateTimeOffset? CollectedAtUtc { get; set; }
        public string? ResultJson { get; set; }
        public string? ErrorMessage { get; set; }
        public CancellationTokenSource Cts { get; init; } = new();
        public TaskCompletionSource DoneTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _sync = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);

    public AgentJobRegistry(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<AgentJobSnapshot> SubmitAsync(
        string owner,
        string toolName,
        Func<CancellationToken, Task<string>> work,
        TimeSpan? inlineWait = null,
        TimeSpan? timeout = null)
    {
        var now = _time.GetUtcNow();
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(120);
        if (effectiveTimeout <= TimeSpan.Zero) effectiveTimeout = TimeSpan.FromSeconds(1);

        var job = new JobEntry
        {
            JobId = $"job_{Guid.NewGuid():N}"[..12],
            Owner = string.IsNullOrWhiteSpace(owner) ? "default" : owner,
            ToolName = toolName,
            CreatedAtUtc = now,
            TimeoutMs = (long)effectiveTimeout.TotalMilliseconds,
            Cts = new CancellationTokenSource(effectiveTimeout),
        };

        lock (_sync)
        {
            SweepExpiredUnsafe(now);
            EnforceCapacityUnsafe();
            _jobs[job.JobId] = job;
        }

        _ = ExecuteJobAsync(job, work);

        var clampedInline = inlineWait.HasValue
            ? TimeSpan.FromMilliseconds(Math.Clamp(inlineWait.Value.TotalMilliseconds, 0, MaxInlineWaitSeconds * 1000.0))
            : TimeSpan.Zero;

        if (clampedInline > TimeSpan.Zero)
        {
            try
            {
                await job.DoneTcs.Task.WaitAsync(clampedInline);
            }
            catch (TimeoutException)
            {
                // Still running; fall through to Running snapshot
            }
        }

        return SnapshotFor(job, markCollectedIfTerminal: true);
    }

    private async Task ExecuteJobAsync(JobEntry job, Func<CancellationToken, Task<string>> work)
    {
        try
        {
            string res = await work(job.Cts.Token);
            lock (_sync)
            {
                if (job.Status == AgentJobStatus.Running)
                {
                    job.Status = AgentJobStatus.Succeeded;
                    job.ResultJson = res;
                    job.FinishedAtUtc = _time.GetUtcNow();
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (job.Status == AgentJobStatus.Running)
                {
                    job.Status = job.Cts.IsCancellationRequested &&
                                 (_time.GetUtcNow() - job.CreatedAtUtc).TotalMilliseconds >= job.TimeoutMs - 50
                        ? AgentJobStatus.TimedOut
                        : AgentJobStatus.Cancelled;
                    job.ErrorMessage = job.Status == AgentJobStatus.TimedOut ? "Job timed out" : "Job cancelled";
                    job.FinishedAtUtc = _time.GetUtcNow();
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (job.Status == AgentJobStatus.Running)
                {
                    job.Status = AgentJobStatus.Failed;
                    job.ErrorMessage = ex.Message;
                    job.FinishedAtUtc = _time.GetUtcNow();
                }
            }
        }
        finally
        {
            job.DoneTcs.TrySetResult();
            try { job.Cts.Dispose(); } catch { }
        }
    }

    public async Task<AgentJobSnapshot?> WaitForStatusAsync(
        string jobId,
        string owner,
        TimeSpan? wait = null,
        CancellationToken ct = default)
    {
        JobEntry? job;
        bool isRunning;
        lock (_sync)
        {
            SweepExpiredUnsafe(_time.GetUtcNow());
            if (!_jobs.TryGetValue(jobId, out job)) return null;
            if (!string.Equals(job.Owner, string.IsNullOrWhiteSpace(owner) ? "default" : owner, StringComparison.Ordinal))
                return null;
            isRunning = job.Status == AgentJobStatus.Running;
        }

        if (isRunning && wait.HasValue && wait.Value > TimeSpan.Zero)
        {
            var clampedWait = TimeSpan.FromMilliseconds(Math.Clamp(wait.Value.TotalMilliseconds, 0, MaxPollWaitSeconds * 1000.0));
            try
            {
                await job.DoneTcs.Task.WaitAsync(clampedWait, ct);
            }
            catch (TimeoutException)
            {
                // Still running after long-poll slice
            }
        }

        return SnapshotFor(job, markCollectedIfTerminal: true);
    }

    public bool Cancel(string jobId, string owner)
    {
        JobEntry? job;
        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out job)) return false;
            if (!string.Equals(job.Owner, string.IsNullOrWhiteSpace(owner) ? "default" : owner, StringComparison.Ordinal))
                return false;
            if (job.Status != AgentJobStatus.Running) return false;

            job.Status = AgentJobStatus.Cancelled;
            job.ErrorMessage = "Cancelled by caller";
            job.FinishedAtUtc = _time.GetUtcNow();
        }

        try { job.Cts.Cancel(); } catch { }
        job.DoneTcs.TrySetResult();
        return true;
    }

    public IReadOnlyList<AgentJobSnapshot> ListJobs(string? owner = null)
    {
        lock (_sync)
        {
            SweepExpiredUnsafe(_time.GetUtcNow());
            return _jobs.Values
                .Where(j => string.IsNullOrEmpty(owner) || string.Equals(j.Owner, owner, StringComparison.Ordinal))
                .OrderByDescending(j => j.CreatedAtUtc)
                .Select(j => SnapshotFor(j, markCollectedIfTerminal: false))
                .ToList();
        }
    }

    private AgentJobSnapshot SnapshotFor(JobEntry job, bool markCollectedIfTerminal)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            bool isTerminal = job.Status != AgentJobStatus.Running;
            if (isTerminal && markCollectedIfTerminal && job.CollectedAtUtc == null)
            {
                job.CollectedAtUtc = now;
            }

            long elapsedMs = (long)Math.Max(0, ((job.FinishedAtUtc ?? now) - job.CreatedAtUtc).TotalMilliseconds);
            return new AgentJobSnapshot(
                JobId: job.JobId,
                Owner: job.Owner,
                ToolName: job.ToolName,
                Status: job.Status,
                ElapsedMs: elapsedMs,
                TimeoutMs: job.TimeoutMs,
                ResultJson: job.ResultJson,
                ErrorMessage: job.ErrorMessage,
                Collected: job.CollectedAtUtc.HasValue);
        }
    }

    private void SweepExpiredUnsafe(DateTimeOffset now)
    {
        var removeIds = new List<string>();
        foreach (var kv in _jobs)
        {
            var j = kv.Value;
            if (j.Status == AgentJobStatus.Running) continue;
            if (j.CollectedAtUtc.HasValue && (now - j.CollectedAtUtc.Value) >= CollectedTtl)
            {
                removeIds.Add(kv.Key);
            }
            else if (j.FinishedAtUtc.HasValue && (now - j.FinishedAtUtc.Value) >= FinishedTtl)
            {
                removeIds.Add(kv.Key);
            }
        }
        foreach (var id in removeIds) _jobs.Remove(id);
    }

    private void EnforceCapacityUnsafe()
    {
        while (_jobs.Count >= MaxJobs)
        {
            var victim = _jobs.Values
                .OrderBy(j => j.Status == AgentJobStatus.Running ? 1 : 0)
                .ThenBy(j => j.CreatedAtUtc)
                .FirstOrDefault();
            if (victim == null) break;
            _jobs.Remove(victim.JobId);
        }
    }
}
