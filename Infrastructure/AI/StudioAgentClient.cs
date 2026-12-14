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
            $"{_options.AgentCoreBaseUrl.TrimEnd('/')}/{_options.AgentChannelPath.Trim().TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.AgentChannelToken);
        request.Content = JsonContent.Create(new { messages = ConversationMessages(userText) });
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
        }).Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item!);
        var list = string.Join("\n\n", cards);
        return string.IsNullOrWhiteSpace(list) ? reply : $"{reply}\n\n{list}";
    }

    // TransferConversation sends a redacted JSON envelope so every provider gets
    // consistent context. Forward only the conversational turns to Agent Studio,
    // rather than making the model interpret the envelope as the user's message.
    private static IReadOnlyList<object> ConversationMessages(string input)
    {
        try
        {
            using var json = JsonDocument.Parse(input);
            var root = json.RootElement;
            if (!root.TryGetProperty("currentMessage", out var current) || current.ValueKind != JsonValueKind.String)
                return [new { role = "user", content = input }];

            var messages = new List<object>();
            if (root.TryGetProperty("recentConversation", out var history) && history.ValueKind == JsonValueKind.Array)
            {
                foreach (var turn in history.EnumerateArray())
                {
                    var role = turn.TryGetProperty("Role", out var roleValue) ? roleValue.GetString() : null;
                    var text = turn.TryGetProperty("Text", out var textValue) ? textValue.GetString() : null;
                    if (role is "user" or "assistant" && !string.IsNullOrWhiteSpace(text))
                        messages.Add(new { role, content = text });
                }
            }
            messages.Add(new { role = "user", content = current.GetString() ?? input });
            return messages;
        }
        catch (JsonException)
        {
            return [new { role = "user", content = input }];
        }
    }
}
