using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// This is a channel adapter, not a second agent. The Agent Studio service owns
// the prompt, model and skills; WhatsApp only transports the conversation.
public sealed class StudioAgentClient(HttpClient http, IOptions<RePayOptions> options) : IAgentProvider
{
    private readonly RePayOptions _options = options.Value;
    public string Name => "AgentStudio";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.AgentCoreBaseUrl)
        && !string.IsNullOrWhiteSpace(_options.AgentChannelToken);

    public async Task<string> ReplyAsync(string userText, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_options.AgentCoreBaseUrl.TrimEnd('/')}/api/agent-channel/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.AgentChannelToken);
        request.Content = JsonContent.Create(new { messages = new[] { new { role = "user", content = userText } } });
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var reply = json.RootElement.TryGetProperty("reply", out var value) ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(reply)) throw new InvalidOperationException("Agent Studio returned an empty reply.");
        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return reply;
        var cards = results.EnumerateArray().Take(3).Select((item, index) =>
        {
            var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
            var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
            return !string.IsNullOrWhiteSpace(title) && Uri.TryCreate(url, UriKind.Absolute, out var safe)
                ? $"{index + 1}. {title}\n{safe}" : null;
        }).Where(item => item is not null);
        var list = string.Join("\n\n", cards!);
        return string.IsNullOrWhiteSpace(list) ? reply : $"{reply}\n\n{list}";
    }
}
