#nullable enable

using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using QuantResearchAgent.Services.Storage;
using Server.Hubs;

namespace Server.Services;

public sealed record TopicPolicy(
    long TtlMs = 60_000,
    long MinIntervalMs = 1_000,
    long RefreshTimeoutMs = 30_000,
    bool PushOnly = false,
    long CoalesceWithinMs = 0,
    bool DropOnIdle = false,
    bool PauseWhenInactive = true,
    long NegativeCacheRetryMs = 900_000)
{
    public static TopicPolicy Default { get; } = new();
    public static TopicPolicy Quote { get; } = new(TtlMs: 15_000, MinIntervalMs: 500, CoalesceWithinMs: 100);
    public static TopicPolicy Historical { get; } = new(TtlMs: 300_000, MinIntervalMs: 5_000);
    public static TopicPolicy Connector { get; } = new(TtlMs: 300_000, MinIntervalMs: 1_000);
}

public sealed record TopicSnapshot(
    string Topic,
    string PayloadJson,
    long PublishedAtMs,
    long AgeMs,
    bool IsStale,
    string? LastError,
    int ConsecutiveErrors,
    long? NextRetryAtMs);

public interface ITopicProducer
{
    string Name { get; }
    IReadOnlyList<string> TopicPatterns { get; }
    int MaxRequestsPerSec { get; }
    Task RefreshAsync(IReadOnlyList<string> topics, CancellationToken ct);
}

public sealed record DataHubDiagnostics(
    int ActiveTopicCount,
    int RegisteredProducerCount,
    int RegisteredPolicyCount,
    int InProcessSubscriberCount,
    int SignalRClientCount,
    long TotalRefreshes,
    long CoalescedRequests,
    long HiddenSkipCount,
    long WedgedTimeoutCount,
    long EvictedTopicCount);

/// <summary>
/// Central topic-addressed pub/sub data plane modeled on Fincept's DataHub.h + TopicPolicy.h:
/// - Longest-prefix wildcard producer & policy routing
/// - 100 ms producer request coalescing (one upstream refresh for concurrent bursts)
/// - Publish-side CoalesceWithinMs backpressure
/// - PauseWhenInactive (skips automatic refresh when all subscribers are hidden)
/// - Last-known-good preservation on error + jittered backoff ladder (2s -> 300s) + 15m negative cache
/// - O(1) age_ms freshness introspection + TryPeek / TryPeekRaw
/// - Watchdog sweep for wedged in-flight requests + idle eviction
/// </summary>
public sealed class MarketDataHub : IHostedService, IDisposable
{
    private const int CacheSchemaVersion = 1;
    private static readonly long[] BackoffLadderMs = [2_000, 5_000, 15_000, 60_000, 300_000];

    private readonly SqliteCacheStore _cacheStore;
    private readonly IHubContext<DataHubSignalR>? _hubContext;
    private readonly ILogger<MarketDataHub>? _logger;
    private readonly TimeProvider _time;
    private readonly int _coalesceWindowMs;

    private readonly object _sync = new();
    private readonly List<PolicyEntry> _policies = new();
    private readonly List<ProducerPatternEntry> _producers = new();
    private readonly ConcurrentDictionary<string, TopicState> _topics = new(StringComparer.Ordinal);
    private readonly List<InProcessSubscription> _subscriptions = new();

    // SignalR visibility tracking
    private readonly Dictionary<string, SignalRClientState> _signalRClients = new(StringComparer.Ordinal);

    // Producer request coalescing queues
    private readonly Dictionary<ITopicProducer, PendingBatch> _pendingBatches = new();

    private PeriodicTimer? _maintenanceTimer;
    private CancellationTokenSource? _hostCts;
    private Task? _maintenanceLoopTask;
    private long _maintenanceTicks;

    private long _totalRefreshes;
    private long _coalescedRequests;
    private long _hiddenSkipCount;
    private long _wedgedTimeoutCount;
    private long _evictedTopicCount;
    private bool _disposed;

    private sealed record PolicyEntry(string Pattern, string Prefix, bool IsWildcard, TopicPolicy Policy);
    private sealed record ProducerPatternEntry(string Pattern, string Prefix, bool IsWildcard, ITopicProducer Producer);

    private sealed class TopicState
    {
        public string Topic { get; init; } = string.Empty;
        public string? PayloadJson { get; set; }
        public long PublishedAtMs { get; set; }
        public string? LastError { get; set; }
        public int ConsecutiveErrors { get; set; }
        public long? NextRetryAtMs { get; set; }
        public bool InFlight { get; set; }
        public long InFlightSinceMs { get; set; }
        public long LastRequestAttemptMs { get; set; }
        public bool CoalesceNotifyPending { get; set; }
        public string? PendingNotifyPayload { get; set; }
    }

    private sealed class InProcessSubscription : IDisposable
    {
        private readonly MarketDataHub _owner;
        public string Pattern { get; }
        public string Prefix { get; }
        public bool IsWildcard { get; }
        public Action<TopicSnapshot> OnValue { get; }
        public Action<string, string>? OnError { get; }
        public volatile bool IsVisible;
        private int _disposed;

        public InProcessSubscription(
            MarketDataHub owner,
            string pattern,
            Action<TopicSnapshot> onValue,
            Action<string, string>? onError,
            bool isVisible)
        {
            _owner = owner;
            Pattern = pattern;
            (Prefix, IsWildcard) = ParsePattern(pattern);
            OnValue = onValue;
            OnError = onError;
            IsVisible = isVisible;
        }

        public bool Matches(string topic) =>
            IsWildcard ? topic.StartsWith(Prefix, StringComparison.Ordinal) : string.Equals(topic, Pattern, StringComparison.Ordinal);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.RemoveSubscription(this);
            }
        }
    }

    private sealed class SignalRClientState
    {
        public bool Visible { get; set; } = true;
        public HashSet<string> Topics { get; } = new(StringComparer.Ordinal);
    }

    private sealed class PendingBatch
    {
        public HashSet<string> Topics { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource FlushTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public MarketDataHub(
        SqliteCacheStore cacheStore,
        IHubContext<DataHubSignalR>? hubContext = null,
        ILogger<MarketDataHub>? logger = null,
        TimeProvider? timeProvider = null,
        int coalesceWindowMs = 100)
    {
        _cacheStore = cacheStore;
        _hubContext = hubContext;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _coalesceWindowMs = Math.Max(0, coalesceWindowMs);
    }

    public static string SignalRGroupName(string topic) => $"topic:{topic}";

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public void RegisterPolicy(string topicPattern, TopicPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(topicPattern)) return;
        var (prefix, isWildcard) = ParsePattern(topicPattern.Trim());
        lock (_sync)
        {
            _policies.RemoveAll(p => string.Equals(p.Pattern, topicPattern.Trim(), StringComparison.Ordinal));
            _policies.Add(new PolicyEntry(topicPattern.Trim(), prefix, isWildcard, policy));
            // Longest prefix descending; exact matches take precedence over wildcards of equal length
            _policies.Sort((a, b) =>
            {
                int cmp = b.Prefix.Length.CompareTo(a.Prefix.Length);
                return cmp != 0 ? cmp : a.IsWildcard.CompareTo(b.IsWildcard);
            });
        }
    }

    public void RegisterProducer(ITopicProducer producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        lock (_sync)
        {
            foreach (var pat in producer.TopicPatterns)
            {
                if (string.IsNullOrWhiteSpace(pat)) continue;
                var clean = pat.Trim();
                var (prefix, isWildcard) = ParsePattern(clean);
                _producers.RemoveAll(p => string.Equals(p.Pattern, clean, StringComparison.Ordinal));
                _producers.Add(new ProducerPatternEntry(clean, prefix, isWildcard, producer));
            }
            _producers.Sort((a, b) =>
            {
                int cmp = b.Prefix.Length.CompareTo(a.Prefix.Length);
                return cmp != 0 ? cmp : a.IsWildcard.CompareTo(b.IsWildcard);
            });
        }
    }

    public TopicPolicy ResolvePolicy(string topic)
    {
        lock (_sync)
        {
            foreach (var p in _policies)
            {
                if (p.IsWildcard ? topic.StartsWith(p.Prefix, StringComparison.Ordinal) : string.Equals(topic, p.Pattern, StringComparison.Ordinal))
                    return p.Policy;
            }
        }
        return TopicPolicy.Default;
    }

    private ITopicProducer? ResolveProducer(string topic)
    {
        lock (_sync)
        {
            foreach (var p in _producers)
            {
                if (p.IsWildcard ? topic.StartsWith(p.Prefix, StringComparison.Ordinal) : string.Equals(topic, p.Pattern, StringComparison.Ordinal))
                    return p.Producer;
            }
        }
        return null;
    }

    public IDisposable Subscribe(
        string topicPattern,
        Action<TopicSnapshot> onValue,
        Action<string, string>? onError = null,
        bool isVisible = true)
    {
        var sub = new InProcessSubscription(this, topicPattern.Trim(), onValue, onError, isVisible);
        List<TopicSnapshot> replayValues = new();
        List<(string Topic, string Error)> replayErrors = new();

        lock (_sync)
        {
            _subscriptions.Add(sub);
            long now = NowMs();
            foreach (var kv in _topics)
            {
                if (!sub.Matches(kv.Key)) continue;
                var st = kv.Value;
                if (st.PayloadJson != null)
                {
                    var pol = ResolvePolicy(kv.Key);
                    long age = Math.Max(0, now - st.PublishedAtMs);
                    replayValues.Add(new TopicSnapshot(
                        kv.Key, st.PayloadJson, st.PublishedAtMs, age, age >= pol.TtlMs,
                        st.LastError, st.ConsecutiveErrors, st.NextRetryAtMs));
                }
                if (!string.IsNullOrEmpty(st.LastError))
                {
                    replayErrors.Add((kv.Key, st.LastError));
                }
            }
        }

        foreach (var snap in replayValues)
        {
            try { onValue(snap); } catch { }
        }
        if (onError != null)
        {
            foreach (var err in replayErrors)
            {
                try { onError(err.Topic, err.Error); } catch { }
            }
        }

        return sub;
    }

    private void RemoveSubscription(InProcessSubscription sub)
    {
        lock (_sync)
        {
            _subscriptions.Remove(sub);
        }
    }

    public void Publish(string topic, string payloadJson, bool persistToSqlite = true)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        topic = topic.Trim();
        var policy = ResolvePolicy(topic);
        long now = NowMs();

        if (persistToSqlite)
        {
            _cacheStore.Set($"hub:{topic}", payloadJson, TimeSpan.FromMilliseconds(Math.Max(policy.TtlMs, 60_000)), CacheSchemaVersion);
        }

        bool scheduleDelayedNotify = false;
        TopicSnapshot? immediateSnapshot = null;

        var state = _topics.GetOrAdd(topic, t => new TopicState { Topic = t });
        lock (_sync)
        {
            state.PayloadJson = payloadJson;
            state.PublishedAtMs = now;
            state.LastError = null;
            state.ConsecutiveErrors = 0;
            state.NextRetryAtMs = null;
            state.InFlight = false;

            if (policy.CoalesceWithinMs > 0)
            {
                state.PendingNotifyPayload = payloadJson;
                if (!state.CoalesceNotifyPending)
                {
                    state.CoalesceNotifyPending = true;
                    scheduleDelayedNotify = true;
                }
            }
            else
            {
                immediateSnapshot = new TopicSnapshot(topic, payloadJson, now, 0, false, null, 0, null);
            }
        }

        if (immediateSnapshot != null)
        {
            FanOutValue(immediateSnapshot);
        }
        else if (scheduleDelayedNotify)
        {
            _ = FlushCoalescedPublishAsync(topic, policy.CoalesceWithinMs);
        }
    }

    private async Task FlushCoalescedPublishAsync(string topic, long windowMs)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(windowMs), _time);
        }
        catch
        {
            return;
        }

        TopicSnapshot? snapshot = null;
        if (_topics.TryGetValue(topic, out var state))
        {
            lock (_sync)
            {
                state.CoalesceNotifyPending = false;
                if (state.PendingNotifyPayload != null)
                {
                    long now = NowMs();
                    long age = Math.Max(0, now - state.PublishedAtMs);
                    snapshot = new TopicSnapshot(
                        topic,
                        state.PendingNotifyPayload,
                        state.PublishedAtMs,
                        age,
                        false,
                        state.LastError,
                        state.ConsecutiveErrors,
                        state.NextRetryAtMs);
                    state.PendingNotifyPayload = null;
                }
            }
        }

        if (snapshot != null)
        {
            FanOutValue(snapshot);
        }
    }

    public void PublishError(string topic, string errorMessage, bool isPermanent = false, long? retryAfterMs = null)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        topic = topic.Trim();
        var policy = ResolvePolicy(topic);
        long now = NowMs();

        var state = _topics.GetOrAdd(topic, t => new TopicState { Topic = t });
        lock (_sync)
        {
            // Preserve last-known-good PayloadJson!
            state.LastError = errorMessage;
            state.ConsecutiveErrors++;
            state.InFlight = false;

            long delayMs;
            if (isPermanent)
            {
                delayMs = policy.NegativeCacheRetryMs;
            }
            else if (retryAfterMs.HasValue && retryAfterMs.Value > 0)
            {
                delayMs = retryAfterMs.Value;
            }
            else
            {
                int idx = Math.Min(state.ConsecutiveErrors - 1, BackoffLadderMs.Length - 1);
                long baseDelay = BackoffLadderMs[idx];
                // +/-10% deterministic/light jitter
                double jitterFactor = 0.9 + (Random.Shared.NextDouble() * 0.2);
                delayMs = (long)Math.Round(baseDelay * jitterFactor);
            }

            state.NextRetryAtMs = now + delayMs;
        }

        FanOutError(topic, errorMessage);
    }

    public async Task RequestAsync(string topic, bool force = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        topic = topic.Trim();

        var policy = ResolvePolicy(topic);
        if (policy.PushOnly) return;

        var producer = ResolveProducer(topic);
        if (producer == null) return;

        long now = NowMs();
        var state = _topics.GetOrAdd(topic, t => new TopicState { Topic = t });

        PendingBatch? batchToAwait = null;
        bool shouldScheduleFlush = false;

        lock (_sync)
        {
            if (force)
            {
                state.ConsecutiveErrors = 0;
                state.NextRetryAtMs = null;
                state.LastError = null;
            }
            else
            {
                if (state.PayloadJson != null && (now - state.PublishedAtMs) < policy.TtlMs)
                {
                    return; // Fresh
                }
                if (state.NextRetryAtMs.HasValue && now < state.NextRetryAtMs.Value)
                {
                    return; // Backing off or negatively cached
                }
                if (state.LastRequestAttemptMs > 0 && (now - state.LastRequestAttemptMs) < policy.MinIntervalMs)
                {
                    return;
                }
                if (policy.PauseWhenInactive && HasOnlyHiddenSubscribersUnsafe(topic))
                {
                    Interlocked.Increment(ref _hiddenSkipCount);
                    return;
                }
            }

            if (state.InFlight && (now - state.InFlightSinceMs) < policy.RefreshTimeoutMs)
            {
                if (_pendingBatches.TryGetValue(producer, out var existingBatch))
                {
                    Interlocked.Increment(ref _coalescedRequests);
                    batchToAwait = existingBatch;
                }
                else
                {
                    return;
                }
            }
            else
            {
                state.InFlight = true;
                state.InFlightSinceMs = now;
                state.LastRequestAttemptMs = now;

                if (!_pendingBatches.TryGetValue(producer, out batchToAwait))
                {
                    batchToAwait = new PendingBatch();
                    _pendingBatches[producer] = batchToAwait;
                    shouldScheduleFlush = true;
                }
                else
                {
                    Interlocked.Increment(ref _coalescedRequests);
                }

                batchToAwait.Topics.Add(topic);
            }
        }

        if (shouldScheduleFlush)
        {
            _ = FlushProducerBatchAsync(producer, batchToAwait, policy.RefreshTimeoutMs);
        }

        if (batchToAwait != null)
        {
            await batchToAwait.FlushTcs.Task.WaitAsync(ct);
        }
    }

    private async Task FlushProducerBatchAsync(ITopicProducer producer, PendingBatch batch, long timeoutMs)
    {
        try
        {
            if (_coalesceWindowMs > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_coalesceWindowMs), _time);
            }

            List<string> topicsToFetch;
            lock (_sync)
            {
                _pendingBatches.Remove(producer);
                topicsToFetch = batch.Topics.ToList();
            }

            if (topicsToFetch.Count == 0)
            {
                batch.FlushTcs.TrySetResult();
                return;
            }

            Interlocked.Increment(ref _totalRefreshes);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1_000, timeoutMs)));
            try
            {
                await producer.RefreshAsync(topicsToFetch, cts.Token);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Producer {Producer} failed refreshing {Count} topics", producer.Name, topicsToFetch.Count);
                foreach (var t in topicsToFetch)
                {
                    if (_topics.TryGetValue(t, out var st) && st.InFlight)
                    {
                        PublishError(t, ex.Message);
                    }
                }
            }
            finally
            {
                lock (_sync)
                {
                    foreach (var t in topicsToFetch)
                    {
                        if (_topics.TryGetValue(t, out var st))
                        {
                            st.InFlight = false;
                        }
                    }
                }
            }

            batch.FlushTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            batch.FlushTcs.TrySetException(ex);
        }
    }

    public bool TryPeek(string topic, out TopicSnapshot snapshot) =>
        TryPeekInternal(topic, allowStale: false, out snapshot);

    public bool TryPeekRaw(string topic, out TopicSnapshot snapshot) =>
        TryPeekInternal(topic, allowStale: true, out snapshot);

    private bool TryPeekInternal(string topic, bool allowStale, out TopicSnapshot snapshot)
    {
        snapshot = default!;
        if (string.IsNullOrWhiteSpace(topic)) return false;
        topic = topic.Trim();

        var policy = ResolvePolicy(topic);
        long now = NowMs();

        if (_topics.TryGetValue(topic, out var st))
        {
            lock (_sync)
            {
                if (st.PayloadJson != null)
                {
                    long age = Math.Max(0, now - st.PublishedAtMs);
                    bool isStale = age >= policy.TtlMs;
                    if (allowStale || !isStale)
                    {
                        snapshot = new TopicSnapshot(
                            topic, st.PayloadJson, st.PublishedAtMs, age, isStale,
                            st.LastError, st.ConsecutiveErrors, st.NextRetryAtMs);
                        return true;
                    }
                }
            }
        }

        if (_cacheStore.TryGet($"hub:{topic}", CacheSchemaVersion, out var cachedJson, out long cacheAgeMs, allowStale))
        {
            bool isStale = cacheAgeMs >= policy.TtlMs;
            if (allowStale || !isStale)
            {
                snapshot = new TopicSnapshot(topic, cachedJson, now - cacheAgeMs, cacheAgeMs, isStale, null, 0, null);
                return true;
            }
        }

        return false;
    }

    public long? GetAgeMs(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return null;
        if (_topics.TryGetValue(topic.Trim(), out var st))
        {
            lock (_sync)
            {
                if (st.PayloadJson != null)
                    return Math.Max(0, NowMs() - st.PublishedAtMs);
            }
        }
        return null;
    }

    public void RetireTopic(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        topic = topic.Trim();
        _topics.TryRemove(topic, out _);
        _cacheStore.Remove($"hub:{topic}");
    }

    // ── SignalR Visibility & Subscription Tracking ────────────────────────────

    public void TrackSignalRSubscribe(string connectionId, string topic)
    {
        lock (_sync)
        {
            if (!_signalRClients.TryGetValue(connectionId, out var client))
            {
                client = new SignalRClientState();
                _signalRClients[connectionId] = client;
            }
            client.Topics.Add(topic);
        }
    }

    public void TrackSignalRUnsubscribe(string connectionId, string topic)
    {
        lock (_sync)
        {
            if (_signalRClients.TryGetValue(connectionId, out var client))
            {
                client.Topics.Remove(topic);
            }
        }
    }

    public void SetClientVisibility(string connectionId, bool visible)
    {
        lock (_sync)
        {
            if (!_signalRClients.TryGetValue(connectionId, out var client))
            {
                client = new SignalRClientState();
                _signalRClients[connectionId] = client;
            }
            client.Visible = visible;
        }
    }

    public void TrackSignalRDisconnect(string connectionId)
    {
        lock (_sync)
        {
            _signalRClients.Remove(connectionId);
        }
    }

    private bool HasOnlyHiddenSubscribersUnsafe(string topic)
    {
        int total = 0;
        int visible = 0;

        foreach (var sub in _subscriptions)
        {
            if (!sub.Matches(topic)) continue;
            total++;
            if (sub.IsVisible) visible++;
        }

        foreach (var client in _signalRClients.Values)
        {
            if (!client.Topics.Contains(topic)) continue;
            total++;
            if (client.Visible) visible++;
        }

        return total > 0 && visible == 0;
    }

    private void FanOutValue(TopicSnapshot snapshot)
    {
        List<InProcessSubscription> targets;
        lock (_sync)
        {
            targets = _subscriptions.Where(s => s.Matches(snapshot.Topic)).ToList();
        }

        foreach (var sub in targets)
        {
            try { sub.OnValue(snapshot); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Subscriber callback threw for {Topic}", snapshot.Topic); }
        }

        if (_hubContext != null)
        {
            _ = _hubContext.Clients
                .Group(SignalRGroupName(snapshot.Topic))
                .SendAsync("TopicUpdated", snapshot);
        }
    }

    private void FanOutError(string topic, string errorMessage)
    {
        List<InProcessSubscription> targets;
        lock (_sync)
        {
            targets = _subscriptions.Where(s => s.OnError != null && s.Matches(topic)).ToList();
        }

        foreach (var sub in targets)
        {
            try { sub.OnError?.Invoke(topic, errorMessage); } catch { }
        }

        if (_hubContext != null)
        {
            _ = _hubContext.Clients
                .Group(SignalRGroupName(topic))
                .SendAsync("TopicError", topic, errorMessage);
        }
    }

    public DataHubDiagnostics GetDiagnostics()
    {
        lock (_sync)
        {
            return new DataHubDiagnostics(
                ActiveTopicCount: _topics.Count,
                RegisteredProducerCount: _producers.Select(p => p.Producer).Distinct().Count(),
                RegisteredPolicyCount: _policies.Count,
                InProcessSubscriberCount: _subscriptions.Count,
                SignalRClientCount: _signalRClients.Count,
                TotalRefreshes: Interlocked.Read(ref _totalRefreshes),
                CoalescedRequests: Interlocked.Read(ref _coalescedRequests),
                HiddenSkipCount: Interlocked.Read(ref _hiddenSkipCount),
                WedgedTimeoutCount: Interlocked.Read(ref _wedgedTimeoutCount),
                EvictedTopicCount: Interlocked.Read(ref _evictedTopicCount));
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _hostCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _maintenanceTimer = new PeriodicTimer(TimeSpan.FromSeconds(5), _time);
        _maintenanceLoopTask = RunMaintenanceLoopAsync(_hostCts.Token);
        return Task.CompletedTask;
    }

    private async Task RunMaintenanceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (_maintenanceTimer != null && await _maintenanceTimer.WaitForNextTickAsync(ct))
            {
                try
                {
                    RunMaintenanceTick();
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "MarketDataHub maintenance tick failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void RunMaintenanceTick()
    {
        long tick = Interlocked.Increment(ref _maintenanceTicks);
        long now = NowMs();

        // Watchdog sweep: clear wedged in-flight flags exceeding RefreshTimeoutMs
        foreach (var kv in _topics)
        {
            var pol = ResolvePolicy(kv.Key);
            lock (_sync)
            {
                if (kv.Value.InFlight && (now - kv.Value.InFlightSinceMs) > pol.RefreshTimeoutMs)
                {
                    kv.Value.InFlight = false;
                    Interlocked.Increment(ref _wedgedTimeoutCount);
                }
            }
        }

        // Every 60 ticks (~5 min): idle eviction sweep
        if (tick % 60 == 0)
        {
            var toEvict = new List<string>();
            lock (_sync)
            {
                foreach (var kv in _topics)
                {
                    if (kv.Value.InFlight) continue;
                    bool hasSubs = _subscriptions.Any(s => s.Matches(kv.Key)) ||
                                   _signalRClients.Values.Any(c => c.Topics.Contains(kv.Key));
                    if (hasSubs) continue;

                    var pol = ResolvePolicy(kv.Key);
                    long lastActivity = kv.Value.PublishedAtMs > 0 ? kv.Value.PublishedAtMs : kv.Value.InFlightSinceMs;
                    long age = lastActivity > 0 ? now - lastActivity : long.MaxValue;
                    long maxIdle = pol.DropOnIdle ? pol.TtlMs : Math.Max(10 * pol.TtlMs, 300_000);
                    if (age >= maxIdle)
                    {
                        toEvict.Add(kv.Key);
                    }
                }
            }

            foreach (var key in toEvict)
            {
                if (_topics.TryRemove(key, out _))
                {
                    Interlocked.Increment(ref _evictedTopicCount);
                }
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_hostCts != null)
        {
            await _hostCts.CancelAsync();
        }
        if (_maintenanceLoopTask != null)
        {
            try { await _maintenanceLoopTask.WaitAsync(cancellationToken); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _maintenanceTimer?.Dispose();
        _hostCts?.Dispose();
    }

    private static (string Prefix, bool IsWildcard) ParsePattern(string pattern)
    {
        if (pattern.EndsWith('*'))
            return (pattern[..^1], true);
        return (pattern, false);
    }
}
