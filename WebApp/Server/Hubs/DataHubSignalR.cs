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

    public DataHubSignalR(MarketDataHub hub)
    {
        _hub = hub;
    }

    public async Task Subscribe(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        var cleanTopic = topic.Trim();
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
        return _hub.RequestAsync(topic.Trim(), force: true, Context.ConnectionAborted);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _hub.TrackSignalRDisconnect(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
