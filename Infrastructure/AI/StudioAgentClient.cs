using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// This is a channel adapter, not a second agent. The channel-independent RePay core owns
// the prompt, model and skills; WhatsApp only transports the conversation.
public sealed record ServiceStatus(string Kind,string Status,bool ExecutionAllowed);
public sealed record AgentChannelReply(string Reply,List<SourceOption>? Results,ServiceStatus? Service,string? FollowUp=null,List<SourceOption>? References=null);
public sealed class StudioAgentClient(HttpClient http, IOptions<RePayOptions> options) : IAgentProvider
{
    private readonly RePayOptions _options = options.Value;
    public string Name => "RePayCore";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.AgentCoreBaseUrl)
        && !string.IsNullOrWhiteSpace(_options.AgentChannelToken);

    public async Task<string> ReplyAsync(string userText, CancellationToken ct) =>
        Format(await ReplyDetailedAsync(userText,ct));

    public async Task<AgentChannelReply> ReplyDetailedAsync(string userText,CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_options.AgentCoreBaseUrl.TrimEnd('/')}/{_options.AgentChannelPath.Trim().TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.AgentChannelToken);
        request.Content = JsonContent.Create(ConversationPayload(userText));
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var result=await response.Content.ReadFromJsonAsync<AgentChannelReply>(cancellationToken:ct);
        if (result is null || string.IsNullOrWhiteSpace(result.Reply)) throw new InvalidOperationException("RePay core returned an empty reply.");
        return result with { Results=SafeSources(result.Results), References=SafeSources(result.References).Select(o=>o with {Image=null,Card=null}).ToList() };
    }
    public static bool SafeImageUrl(string? value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>1800||!Uri.TryCreate(value,UriKind.Absolute,out var u)
            ||u.Scheme!="https"||!u.IsDefaultPort||u.UserInfo.Length>0||u.HostNameType!=UriHostNameType.Dns
            ||!u.Host.Contains('.')||Regex.IsMatch(u.Host,@"(?:^|\.)(?:localhost|local|internal|test|invalid|onion|arpa|repay\.sa|tarout\.app|tarout\.sa)$",RegexOptions.IgnoreCase)
            ||Regex.IsMatch(u.AbsolutePath,@"(?:^|[/_.-])(?:favicon|logo|placeholder|sprite|avatar|pixel|tracking|spacer|icon)(?:[/_.-]|$)|\.(?:svg|gif|webp|ico|pdf)$",RegexOptions.IgnoreCase)
            ||Regex.IsMatch(u.Query,@"[?&][^=&]*(?:token|auth|session|signature|secret|password|credential|api.?key)[^=&]*=|[?&](?:sig|key|code|otp)=",RegexOptions.IgnoreCase))return false;
        return true;
    }
    public static bool SafeSourceUrl(string? value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=2048&&Uri.TryCreate(value,UriKind.Absolute,out var u)&&u.Scheme=="https"&&u.UserInfo.Length==0&&u.IsDefaultPort&&u.HostNameType==UriHostNameType.Dns&&u.Host.Contains('.')&&!Regex.IsMatch(u.Host,@"(?:^|\.)(?:localhost|local|internal|test|invalid|onion|arpa|repay\.sa|tarout\.app|tarout\.sa)$",RegexOptions.IgnoreCase)&&!Regex.IsMatch(u.Query,@"[?&][^=&]*(?:token|auth|session|signature|secret|password|credential|api.?key)[^=&]*=|[?&](?:sig|key|code|otp)=",RegexOptions.IgnoreCase);
    public static string? SafeFollowUp(string? value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=160&&!ConversationMemory.IsSensitive(value)&&!value.Contains("https://")?value.Trim():null;
    public static List<SourceOption> SafeSources(IEnumerable<SourceOption>? sources) => (sources??[])
        .Where(o=>!string.IsNullOrWhiteSpace(o.Title)&&!ConversationMemory.IsSensitive(o.Title)&&Uri.TryCreate(o.Url,UriKind.Absolute,out var u)&&SafeSourceUrl(o.Url))
        .Take(3).Select(o=>o with {Title=ConversationMemory.Redact(o.Title).Trim(),Domain=new Uri(o.Url).Host.Replace("www.",""),Image=SafeImageUrl(o.Image)?o.Image:null,Card=SafeCard(o.Card)}).ToList();
    // Only authenticated core-created raster cards may use this path.
    // Keep the text fallback if rendering failed; never download arbitrary images.
    public static GeneratedCard? SafeCard(GeneratedCard? card)
    {
        if(card is null||card.Kind!="flight"||string.IsNullOrWhiteSpace(card.Caption)||card.Caption.Length>950
            ||ConversationMemory.IsSensitive(card.Caption)||Regex.IsMatch(card.Caption,@"https?://",RegexOptions.IgnoreCase))return null;
        var data=card.Data;
        if(!string.IsNullOrWhiteSpace(data))
        {
            if(data.Length>600000||!data.StartsWith("iVBORw0KGgo",StringComparison.Ordinal))data=null;
            else try { var bytes=Convert.FromBase64String(data);if(bytes.Length<24||bytes.Length>450000||!bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))data=null; }
            catch(FormatException){data=null;}
        }
        return new(card.Kind,card.Caption,data);
    }
    public static SourceOption PersistedOption(SourceOption o)=>o with { Card=o.Card is null?null:o.Card with {Data=null} };
    public static string Format(AgentChannelReply result) => result.Reply.Trim();

    // TransferConversation sends a redacted JSON envelope so every provider gets
    // consistent context. Forward only the conversational turns to Agent Studio,
    // rather than making the model interpret the envelope as the user's message.
    private static object ConversationPayload(string input)
    {
        try
        {
            using var json = JsonDocument.Parse(input);
            var root = json.RootElement;
            if (!root.TryGetProperty("currentMessage", out var current) || current.ValueKind != JsonValueKind.String)
                return new { messages = new[] { new { role = "user", content = ConversationMemory.Redact(input) } } };

            var messages = new List<object>();
            // Cap UTF-8/escaped JSON body independently of persisted history.
            var remaining = 6500 - Math.Min(2400, current.GetString()?.Length ?? 0);
            if (root.TryGetProperty("recentConversation", out var history) && history.ValueKind == JsonValueKind.Array)
            {
                foreach (var turn in history.EnumerateArray().Reverse())
                {
                    var role = turn.TryGetProperty("Role", out var roleValue) ? roleValue.GetString() : null;
                    var text = turn.TryGetProperty("Text", out var textValue) ? textValue.GetString() : null;
                    if (role is "user" or "assistant" && !string.IsNullOrWhiteSpace(text))
                    {
                        var safe=ConversationMemory.Redact(text);
                        if (safe.Length>remaining) break;
                        messages.Add(new { role, content = safe });
                        remaining-=safe.Length;
                    }
                }
            }
            messages.Reverse();
            messages.Add(new { role = "user", content = ConversationMemory.Redact(current.GetString() ?? input) });
            var preferences = root.TryGetProperty("preferences", out var pref) && pref.ValueKind == JsonValueKind.Array
                ? pref.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()).ToArray() : Array.Empty<string?>();
            var language = root.TryGetProperty("preferredLanguage", out var lang) && lang.ValueKind==JsonValueKind.String ? lang.GetString() : null;
            var departure=root.TryGetProperty("preferredDepartureAirport",out var dep)&&dep.ValueKind==JsonValueKind.String?dep.GetString():null;
            var destination=root.TryGetProperty("lastTravelDestination",out var dest)&&dest.ValueKind==JsonValueKind.String?dest.GetString():null;
            var references=root.TryGetProperty("lastReferences",out var refs)&&refs.ValueKind==JsonValueKind.Array?refs.Clone():JsonSerializer.SerializeToElement(Array.Empty<object>());
            var activeTask=root.TryGetProperty("activeServiceTask",out var task)&&task.ValueKind==JsonValueKind.Object?task.Clone():JsonSerializer.SerializeToElement<object?>(null);
            var recalled=root.TryGetProperty("recalledMemory",out var memory)&&memory.ValueKind==JsonValueKind.Array?memory.Clone():JsonSerializer.SerializeToElement(Array.Empty<string>());
            return new { messages, preferences, preferredLanguage = language, preferredDepartureAirport=departure,lastTravelDestination=destination,lastReferences=references,activeServiceTask=activeTask,recalledMemory=recalled };
        }
        catch (JsonException)
        {
            return new { messages = new[] { new { role = "user", content = ConversationMemory.Redact(input) } } };
        }
    }
}
