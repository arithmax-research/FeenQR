using Microsoft.AspNetCore.SignalR;
using Server.Services;

namespace Server.Hubs;

/// <summary>
/// SignalR real-time topic hub modeled on Fincept's DataHub fan-out + visibility-aware backpressure.
/// Clients subscribe to concrete topics (e.g. "market:quote:AAPL") and report tab visibility
/// so hidden tabs do not drive unnecessary upstream polling.
/// </summary>
public sealed class DataHubSignalR : Hub
{
    private readonly MarketDataHub _hub;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastForceRefreshMs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _connTopicCounts = new();
    private const int MaxTopicsPerConnection = 100;
    private const long ForceRefreshCooldownMs = 3000;

    public DataHubSignalR(MarketDataHub hub)
    {
        _hub = hub;
    }

    public async Task Subscribe(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        var cleanTopic = topic.Trim();
        var count = _connTopicCounts.AddOrUpdate(Context.ConnectionId, 1, (_, c) => c + 1);
        if (count > MaxTopicsPerConnection)
        {
            _connTopicCounts.AddOrUpdate(Context.ConnectionId, 0, (_, c) => Math.Max(0, c - 1));
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, MarketDataHub.SignalRGroupName(cleanTopic));
        _hub.TrackSignalRSubscribe(Context.ConnectionId, cleanTopic);

        if (_hub.TryPeekRaw(cleanTopic, out var snapshot))
        {
            await Clients.Caller.SendAsync("TopicUpdated", snapshot);
        }
        await _hub.RequestAsync(cleanTopic, force: false, Context.ConnectionAborted);
    }

    public async Task Unsubscribe(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        var cleanTopic = topic.Trim();
        _connTopicCounts.AddOrUpdate(Context.ConnectionId, 0, (_, c) => Math.Max(0, c - 1));
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, MarketDataHub.SignalRGroupName(cleanTopic));
        _hub.TrackSignalRUnsubscribe(Context.ConnectionId, cleanTopic);
    }

    public Task SetVisibility(bool visible)
    {
        _hub.SetClientVisibility(Context.ConnectionId, visible);
        return Task.CompletedTask;
    }

    public Task ForceRefresh(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return Task.CompletedTask;
        var clean = topic.Trim();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_lastForceRefreshMs.TryGetValue(clean, out var prev) && now - prev < ForceRefreshCooldownMs)
            return Task.CompletedTask;
        if (_lastForceRefreshMs.Count > 2000) _lastForceRefreshMs.Clear();
        _lastForceRefreshMs[clean] = now;
        return _hub.RequestAsync(clean, force: true, Context.ConnectionAborted);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _connTopicCounts.TryRemove(Context.ConnectionId, out _);
        _hub.TrackSignalRDisconnect(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
