#nullable enable

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace QuantResearchAgent.Services.Agents;

public sealed record BudgetConfig(
    int MaxTokens = 100_000,
    double MaxCostUsd = 2.0,
    double MaxWallSeconds = 300.0,
    int MaxSteps = 12);

public sealed record BudgetStatus(
    int UsedTokens,
    double UsedCostUsd,
    double ElapsedSeconds,
    int UsedSteps,
    bool Exhausted,
    string? ExhaustedReason);

/// <summary>
/// 4-way execution budget guard modeled on Fincept's finagent_core/budget.py.
/// </summary>
public sealed class BudgetGuard
{
    private static readonly Dictionary<string, double> ModelCostPer1KTokensUsd = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-4o"] = 0.005,
        ["gpt-4o-mini"] = 0.0003,
        ["deepseek-chat"] = 0.00028,
        ["deepseek-reasoner"] = 0.001,
        ["claude-3-5-sonnet"] = 0.006,
    };

    private readonly BudgetConfig _config;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedAt;
    private int _usedTokens;
    private double _usedCostUsd;
    private int _usedSteps;
    private string? _exhaustedReason;

    public BudgetGuard(BudgetConfig config, TimeProvider? timeProvider = null)
    {
        _config = config;
        _time = timeProvider ?? TimeProvider.System;
        _startedAt = _time.GetUtcNow();
    }

    public static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);

    public (bool Allowed, string? Reason) TryConsume(int tokens, double? costUsd = null, string? model = null, int steps = 1)
    {
        double elapsed = (_time.GetUtcNow() - _startedAt).TotalSeconds;
        if (elapsed > _config.MaxWallSeconds)
        {
            _exhaustedReason = $"MaxWallSeconds ({_config.MaxWallSeconds:F1}s) exceeded";
            return (false, _exhaustedReason);
        }

        if (_usedSteps + steps > _config.MaxSteps)
        {
            _exhaustedReason = $"MaxSteps ({_config.MaxSteps}) exceeded";
            return (false, _exhaustedReason);
        }

        if (_usedTokens + tokens > _config.MaxTokens)
        {
            _exhaustedReason = $"MaxTokens ({_config.MaxTokens}) exceeded";
            return (false, _exhaustedReason);
        }

        double rate = !string.IsNullOrEmpty(model) && ModelCostPer1KTokensUsd.TryGetValue(model, out double r) ? r : 0.002;
        double stepCost = costUsd ?? (Math.Max(0, tokens) / 1000.0) * rate;

        if (_usedCostUsd + stepCost > _config.MaxCostUsd + 1e-9)
        {
            _exhaustedReason = $"MaxCostUsd (${_config.MaxCostUsd:F4}) exceeded";
            return (false, _exhaustedReason);
        }

        _usedTokens += Math.Max(0, tokens);
        _usedCostUsd += Math.Max(0, stepCost);
        _usedSteps += Math.Max(0, steps);
        return (true, null);
    }

    public BudgetStatus GetStatus()
    {
        double elapsed = Math.Max(0, (_time.GetUtcNow() - _startedAt).TotalSeconds);
        string? reason = _exhaustedReason;
        if (reason == null && elapsed > _config.MaxWallSeconds)
            reason = $"MaxWallSeconds ({_config.MaxWallSeconds:F1}s) exceeded";

        return new BudgetStatus(_usedTokens, _usedCostUsd, elapsed, _usedSteps, reason != null, reason);
    }
}

public enum AgenticTaskStatus
{
    Pending,
    Running,
    Paused,
    WaitingInput,
    Completed,
    Failed,
    BudgetExceeded
}

public sealed class AgenticStepRecord
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public string? OutputSummary { get; set; }
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
}

public sealed class AgenticTaskState
{
    public string TaskId { get; set; } = $"tsk_{Guid.NewGuid():N}"[..12];
    public string PersonaId { get; set; } = "default";
    public string Goal { get; set; } = string.Empty;
    public AgenticTaskStatus Status { get; set; } = AgenticTaskStatus.Pending;
    public int CurrentStepIndex { get; set; }
    public int ConsecutiveFailures { get; set; }
    public List<AgenticStepRecord> Steps { get; set; } = new();
    public Dictionary<string, string> SafeConfig { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? PendingQuestion { get; set; }
    public string? PendingAnswer { get; set; }
    public string? FinalAnswer { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Atomic JSON checkpoint store for resumable Plan-and-Solve agent runs modeled on TaskStateManager:
/// - Strips secret keys (token/secret/key/password/auth) before persistence
/// - RecoverInterrupted() transitions orphaned Running runs -> Paused on startup
/// - Atomic ProvideAnswer / ConsumeAnswer for HITL questions
/// </summary>
public sealed class TaskStateStore
{
    private static readonly Regex SecretKeyRegex = new(@"(token|secret|key|password|passwd|auth)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _sync = new();
    private readonly string _filePath;
    private Dictionary<string, AgenticTaskState> _tasks = new(StringComparer.Ordinal);

    public TaskStateStore(string? storeDir = null)
    {
        var dir = !string.IsNullOrWhiteSpace(storeDir)
            ? storeDir
            : Environment.GetEnvironmentVariable("FEENQR_STORE_DIR")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "agentic_tasks.json");
        LoadUnsafe();
    }

    public static Dictionary<string, string> SanitizeConfig(IReadOnlyDictionary<string, string> raw)
    {
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in raw)
        {
            if (!SecretKeyRegex.IsMatch(kv.Key))
            {
                clean[kv.Key] = kv.Value;
            }
        }
        return clean;
    }

    public void Save(AgenticTaskState state)
    {
        lock (_sync)
        {
            state.SafeConfig = SanitizeConfig(state.SafeConfig);
            state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            _tasks[state.TaskId] = state;
            PersistUnsafe();
        }
    }

    public AgenticTaskState? Get(string taskId)
    {
        lock (_sync)
        {
            return _tasks.TryGetValue(taskId, out var t) ? t : null;
        }
    }

    public IReadOnlyList<AgenticTaskState> List(string? personaId = null)
    {
        lock (_sync)
        {
            return _tasks.Values
                .Where(t => string.IsNullOrEmpty(personaId) || string.Equals(t.PersonaId, personaId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => t.UpdatedAtUtc)
                .ToList();
        }
    }

    public int RecoverInterrupted()
    {
        lock (_sync)
        {
            int recovered = 0;
            foreach (var t in _tasks.Values)
            {
                if (t.Status == AgenticTaskStatus.Running)
                {
                    t.Status = AgenticTaskStatus.Paused;
                    t.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    recovered++;
                }
            }
            if (recovered > 0) PersistUnsafe();
            return recovered;
        }
    }

    public bool ProvideAnswer(string taskId, string answer)
    {
        lock (_sync)
        {
            if (!_tasks.TryGetValue(taskId, out var t)) return false;
            t.PendingAnswer = answer;
            t.PendingQuestion = null;
            if (t.Status == AgenticTaskStatus.WaitingInput)
            {
                t.Status = AgenticTaskStatus.Paused;
            }
            t.UpdatedAtUtc = DateTimeOffset.UtcNow;
            PersistUnsafe();
            return true;
        }
    }

    public string? ConsumeAnswer(string taskId)
    {
        lock (_sync)
        {
            if (!_tasks.TryGetValue(taskId, out var t)) return null;
            var ans = t.PendingAnswer;
            if (ans != null)
            {
                t.PendingAnswer = null;
                t.UpdatedAtUtc = DateTimeOffset.UtcNow;
                PersistUnsafe();
            }
            return ans;
        }
    }

    private void LoadUnsafe()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var list = JsonSerializer.Deserialize<List<AgenticTaskState>>(File.ReadAllText(_filePath), JsonOpts);
                if (list != null)
                {
                    _tasks = list.ToDictionary(t => t.TaskId, StringComparer.Ordinal);
                }
            }
        }
        catch
        {
            _tasks = new(StringComparer.Ordinal);
        }
    }

    private void PersistUnsafe()
    {
        var tmp = _filePath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks.Values.ToList(), JsonOpts));
        File.Move(tmp, _filePath, overwrite: true);
    }
}

public enum ReflectionAction
{
    Continue,
    Replan,
    Question,
    Done,
    Fail
}

public sealed record ReflectionDecision(
    ReflectionAction Action,
    string Reason,
    int LayerUsed,
    string? QuestionText = null,
    List<AgenticStepRecord>? RevisedSteps = null);

/// <summary>
/// 3-layer step reflector modeled on finagent_core/reflector.py:
/// Layer 1: deterministic structural cues (budget exhausted, failure streak, NEED_USER_INPUT)
/// Layer 2: cheap heuristic fast-path (non-ambiguous success -> Continue/Done with 0 LLM calls)
/// Layer 3: optional LLM critic when output is flagged AMBIGUOUS
/// </summary>
public sealed class StepReflector
{
    public async Task<ReflectionDecision> EvaluateAsync(
        AgenticTaskState state,
        AgenticStepRecord lastStep,
        BudgetStatus budget,
        Func<AgenticTaskState, AgenticStepRecord, CancellationToken, Task<ReflectionDecision>>? llmCritic = null,
        CancellationToken ct = default)
    {
        // Layer 1: Deterministic structural cues (0 LLM calls)
        if (budget.Exhausted)
        {
            return new ReflectionDecision(ReflectionAction.Fail, budget.ExhaustedReason ?? "Budget exhausted", LayerUsed: 1);
        }

        if (!lastStep.Succeeded)
        {
            if (state.ConsecutiveFailures >= 3)
            {
                return new ReflectionDecision(ReflectionAction.Fail,
                    $"Step '{lastStep.Name}' failed {state.ConsecutiveFailures} consecutive times.", LayerUsed: 1);
            }
            return new ReflectionDecision(ReflectionAction.Replan,
                lastStep.Error ?? $"Step '{lastStep.Name}' failed.", LayerUsed: 1);
        }

        if (!string.IsNullOrEmpty(lastStep.OutputSummary) &&
            lastStep.OutputSummary.StartsWith("NEED_USER_INPUT:", StringComparison.OrdinalIgnoreCase))
        {
            var q = lastStep.OutputSummary["NEED_USER_INPUT:".Length..].Trim();
            return new ReflectionDecision(ReflectionAction.Question, "Step requested human clarification.", LayerUsed: 1, QuestionText: q);
        }

        bool isLastStep = state.CurrentStepIndex >= state.Steps.Count - 1;

        // Layer 2: Heuristic fast-path (0 LLM calls)
        if (!string.IsNullOrWhiteSpace(lastStep.OutputSummary) &&
            !lastStep.OutputSummary.Contains("AMBIGUOUS", StringComparison.OrdinalIgnoreCase))
        {
            return new ReflectionDecision(
                isLastStep ? ReflectionAction.Done : ReflectionAction.Continue,
                "Step completed cleanly via heuristic fast-path.",
                LayerUsed: 2);
        }

        // Layer 3: Optional LLM critic
        if (llmCritic != null)
        {
            var criticDecision = await llmCritic(state, lastStep, ct);
            return criticDecision with { LayerUsed = 3 };
        }

        return new ReflectionDecision(
            isLastStep ? ReflectionAction.Done : ReflectionAction.Continue,
            "No LLM critic attached; advancing.",
            LayerUsed: 2);
    }
}

public sealed record ReflexionEntry(string Id, string Goal, string Critique, DateTimeOffset CreatedAtUtc);
public sealed record SkillRecipe(string Id, string Name, string GoalPattern, List<string> StepNames, DateTimeOffset CreatedAtUtc);
public sealed record ArchivalFact(string Id, string Fact, List<string> Tags, DateTimeOffset CreatedAtUtc);

/// <summary>
/// 3-tier per-persona agentic memory store (ReflexionStore + SkillLibrary + ArchivalMemory)
/// modeled on finagent_core/{reflexion_store,skill_library,archival_memory}.py with strict persona isolation.
/// </summary>
public sealed class AgenticMemoryStore
{
    private static readonly Regex TokRegex = new(@"[a-z0-9]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private sealed class PersonaBucket
    {
        public List<ReflexionEntry> Reflexions { get; set; } = new();
        public List<SkillRecipe> Skills { get; set; } = new();
        public List<ArchivalFact> Facts { get; set; } = new();
    }

    private readonly object _sync = new();
    private readonly string _storeDir;
    private readonly Dictionary<string, PersonaBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

    public AgenticMemoryStore(string? storeDir = null)
    {
        _storeDir = !string.IsNullOrWhiteSpace(storeDir)
            ? storeDir
            : Environment.GetEnvironmentVariable("FEENQR_STORE_DIR")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store");
        Directory.CreateDirectory(_storeDir);
    }

    public void AddReflexion(string personaId, string goal, string critique)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            b.Reflexions.Add(new ReflexionEntry($"ref_{Guid.NewGuid():N}"[..10], goal, critique, DateTimeOffset.UtcNow));
            SaveBucketUnsafe(personaId, b);
        }
    }

    public IReadOnlyList<ReflexionEntry> SearchReflexions(string personaId, string query, int topK = 3)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            return RankByOverlap(b.Reflexions, r => $"{r.Goal} {r.Critique}", query, topK);
        }
    }

    public void SaveSkill(string personaId, string name, string goalPattern, IReadOnlyList<string> stepNames)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            b.Skills.Add(new SkillRecipe($"skl_{Guid.NewGuid():N}"[..10], name, goalPattern, stepNames.ToList(), DateTimeOffset.UtcNow));
            SaveBucketUnsafe(personaId, b);
        }
    }

    public IReadOnlyList<SkillRecipe> SearchSkills(string personaId, string query, int topK = 3)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            return RankByOverlap(b.Skills, s => $"{s.Name} {s.GoalPattern} {string.Join(' ', s.StepNames)}", query, topK);
        }
    }

    public void AddFact(string personaId, string fact, IReadOnlyList<string>? tags = null)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            b.Facts.Add(new ArchivalFact($"fct_{Guid.NewGuid():N}"[..10], fact, tags?.ToList() ?? new(), DateTimeOffset.UtcNow));
            SaveBucketUnsafe(personaId, b);
        }
    }

    public IReadOnlyList<ArchivalFact> SearchFacts(string personaId, string query, int topK = 5)
    {
        lock (_sync)
        {
            var b = GetOrLoadBucketUnsafe(personaId);
            return RankByOverlap(b.Facts, f => $"{f.Fact} {string.Join(' ', f.Tags)}", query, topK);
        }
    }

    private PersonaBucket GetOrLoadBucketUnsafe(string personaId)
    {
        string key = string.IsNullOrWhiteSpace(personaId) ? "default" : personaId.Trim();
        if (_buckets.TryGetValue(key, out var existing)) return existing;

        string path = GetBucketPath(key);
        PersonaBucket loaded;
        try
        {
            loaded = File.Exists(path)
                ? JsonSerializer.Deserialize<PersonaBucket>(File.ReadAllText(path), JsonOpts) ?? new()
                : new();
        }
        catch
        {
            loaded = new();
        }
        _buckets[key] = loaded;
        return loaded;
    }

    private void SaveBucketUnsafe(string personaId, PersonaBucket bucket)
    {
        string key = string.IsNullOrWhiteSpace(personaId) ? "default" : personaId.Trim();
        string path = GetBucketPath(key);
        string tmp = path + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tmp, JsonSerializer.Serialize(bucket, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    private string GetBucketPath(string personaId)
    {
        string safe = Regex.Replace(personaId.ToLowerInvariant(), @"[^a-z0-9_-]", "_");
        string hash8 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(personaId)))[..8].ToLowerInvariant();
        return Path.Combine(_storeDir, $"memory_{safe}_{hash8}.json");
    }

    private static List<T> RankByOverlap<T>(List<T> items, Func<T, string> textSelector, string query, int topK)
    {
        if (items.Count == 0) return new();
        var qTokens = TokRegex.Matches(query ?? "").Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        if (qTokens.Count == 0) return items.TakeLast(topK).Reverse().ToList();

        return items
            .Select(item =>
            {
                var docTokens = TokRegex.Matches(textSelector(item)).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
                int hits = qTokens.Count(t => docTokens.Contains(t));
                return (Item: item, Score: hits);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(topK)
            .Select(x => x.Item)
            .ToList();
    }
}

/// <summary>
/// Crash-resumable Plan-and-Solve orchestrator uniting TaskStateStore, BudgetGuard, StepReflector,
/// and 3-tier per-persona AgenticMemoryStore.
/// </summary>
public sealed class AgenticTaskRunner
{
    private readonly TaskStateStore _stateStore;
    private readonly AgenticMemoryStore _memoryStore;
    private readonly StepReflector _reflector;
    private readonly TimeProvider _time;

    public AgenticTaskRunner(
        TaskStateStore stateStore,
        AgenticMemoryStore memoryStore,
        StepReflector reflector,
        TimeProvider? timeProvider = null)
    {
        _stateStore = stateStore;
        _memoryStore = memoryStore;
        _reflector = reflector;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<AgenticTaskState> RunTaskAsync(
        AgenticTaskState task,
        BudgetConfig budgetConfig,
        Func<AgenticStepRecord, string?, CancellationToken, Task<(bool Ok, string Output, int Tokens)>> stepExecutor,
        Func<AgenticTaskState, AgenticStepRecord, CancellationToken, Task<ReflectionDecision>>? llmCritic = null,
        CancellationToken ct = default)
    {
        var guard = new BudgetGuard(budgetConfig, _time);
        task.Status = AgenticTaskStatus.Running;
        _stateStore.Save(task);

        while (task.CurrentStepIndex < task.Steps.Count)
        {
            ct.ThrowIfCancellationRequested();

            var step = task.Steps[task.CurrentStepIndex];
            string? humanAnswer = _stateStore.ConsumeAnswer(task.TaskId);

            var preBudget = guard.GetStatus();
            if (preBudget.Exhausted)
            {
                task.Status = AgenticTaskStatus.BudgetExceeded;
                task.FinalAnswer = preBudget.ExhaustedReason;
                _stateStore.Save(task);
                return task;
            }

            (bool Ok, string Output, int Tokens) exec;
            try
            {
                exec = await stepExecutor(step, humanAnswer, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                exec = (false, ex.Message, 0);
            }

            var (budgetOk, budgetReason) = guard.TryConsume(exec.Tokens, steps: 1);
            step.Succeeded = exec.Ok;
            if (exec.Ok)
            {
                step.OutputSummary = exec.Output;
                step.Error = null;
                task.ConsecutiveFailures = 0;
            }
            else
            {
                step.Error = exec.Output;
                task.ConsecutiveFailures++;
            }

            if (!budgetOk)
            {
                task.Status = AgenticTaskStatus.BudgetExceeded;
                task.FinalAnswer = budgetReason;
                _stateStore.Save(task);
                return task;
            }

            var decision = await _reflector.EvaluateAsync(task, step, guard.GetStatus(), llmCritic, ct);

            switch (decision.Action)
            {
                case ReflectionAction.Question:
                    task.Status = AgenticTaskStatus.WaitingInput;
                    task.PendingQuestion = decision.QuestionText ?? "Input required to continue.";
                    _stateStore.Save(task);
                    return task;

                case ReflectionAction.Replan:
                    _memoryStore.AddReflexion(task.PersonaId, task.Goal, $"Step '{step.Name}' failed: {decision.Reason}");
                    if (decision.RevisedSteps is { Count: > 0 })
                    {
                        task.Steps = decision.RevisedSteps;
                        task.CurrentStepIndex = 0;
                    }
                    _stateStore.Save(task);
                    continue;

                case ReflectionAction.Fail:
                    task.Status = AgenticTaskStatus.Failed;
                    task.FinalAnswer = decision.Reason;
                    _memoryStore.AddReflexion(task.PersonaId, task.Goal, decision.Reason);
                    _stateStore.Save(task);
                    return task;

                case ReflectionAction.Done:
                    task.CurrentStepIndex = task.Steps.Count;
                    task.Status = AgenticTaskStatus.Completed;
                    task.FinalAnswer = step.OutputSummary;
                    _memoryStore.SaveSkill(task.PersonaId, task.Goal, task.Goal, task.Steps.Select(s => s.Name).ToList());
                    _stateStore.Save(task);
                    return task;

                case ReflectionAction.Continue:
                default:
                    task.CurrentStepIndex++;
                    _stateStore.Save(task);
                    break;
            }
        }

        task.Status = AgenticTaskStatus.Completed;
        task.FinalAnswer ??= task.Steps.LastOrDefault()?.OutputSummary;
        _memoryStore.SaveSkill(task.PersonaId, task.Goal, task.Goal, task.Steps.Select(s => s.Name).ToList());
        _stateStore.Save(task);
        return task;
    }
}
