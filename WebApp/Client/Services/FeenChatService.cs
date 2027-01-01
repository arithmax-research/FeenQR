using System.Net.Http.Json;
using System.Text.Json;

namespace Client.Services;

public class FeenChatMessage
{
    public string Text { get; set; } = string.Empty;
    public bool IsUser { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public bool IsError { get; set; }
}

public class FeenChatService
{
    private readonly HttpClient _http;

    public List<FeenChatMessage> Messages { get; } = new()
    {
        new FeenChatMessage
        {
            Text = "Hi! I'm **FeenBot**, your quantitative research assistant. Ask me about market data, technical/fundamental analysis, portfolio risk, or strategy ideas.",
            IsUser = false,
            Timestamp = DateTime.Now
        }
    };

    public bool IsLoading { get; private set; }
    public string StatusText { get; private set; } = "Online";
    public string? LastFailedPrompt { get; private set; }

    public event Action? OnChange;

    public FeenChatService(HttpClient http)
    {
        _http = http;
    }

    public void ClearHistory()
    {
        Messages.Clear();
        Messages.Add(new FeenChatMessage
        {
            Text = "Conversation cleared. How can I help you?",
            IsUser = false,
            Timestamp = DateTime.Now
        });
        LastFailedPrompt = null;
        NotifyStateChanged();
    }

    public async Task SendMessageAsync(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || IsLoading)
            return;

        LastFailedPrompt = null;
        if (Messages.Count >= 200)
        {
            Messages.RemoveRange(0, Messages.Count - 199);
        }
        Messages.Add(new FeenChatMessage
        {
            Text = prompt.Trim(),
            IsUser = true,
            Timestamp = DateTime.Now
        });

        IsLoading = true;
        StatusText = "Thinking...";
        NotifyStateChanged();

        try
        {
            var request = new { message = prompt.Trim() };
            var response = await _http.PostAsJsonAsync("api/research/feen-chat", request);

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadFromJsonAsync<JsonElement>();
                var reply = ExtractReply(json);

                Messages.Add(new FeenChatMessage
                {
                    Text = reply,
                    IsUser = false,
                    Timestamp = DateTime.Now
                });
            }
            else
            {
                LastFailedPrompt = prompt.Trim();
                Messages.Add(new FeenChatMessage
                {
                    Text = $"Request failed ({(int)response.StatusCode} {response.ReasonPhrase}). Please try again.",
                    IsUser = false,
                    IsError = true,
                    Timestamp = DateTime.Now
                });
            }
        }
        catch (Exception ex)
        {
            LastFailedPrompt = prompt.Trim();
            Messages.Add(new FeenChatMessage
            {
                Text = $"Connection error: {ex.Message}",
                IsUser = false,
                IsError = true,
                Timestamp = DateTime.Now
            });
        }
        finally
        {
            IsLoading = false;
            StatusText = "Online";
            NotifyStateChanged();
        }
    }

    private static string ExtractReply(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.String)
            return json.GetString() ?? "No response.";

        foreach (var key in new[] { "response", "answer", "message", "content", "result" })
        {
            if (json.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? "No response.";
        }

        return json.ToString();
    }

    private void NotifyStateChanged() => OnChange?.Invoke();
}
