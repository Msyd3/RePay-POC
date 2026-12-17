using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed record GeneratedCard(string Kind,string Caption,string? Data=null);
public sealed record SourceOption(string Title,string Url,string? Domain=null,string? Image=null,GeneratedCard? Card=null);
public sealed record MediaInterpretation(string Kind,string? Transcript,string? Description,string? Reply,List<SourceOption>? Results,string? Language,string? FollowUp=null);
public sealed record VoiceResult(string Mime,string Data);
public sealed class AgentMediaClient(HttpClient http,IOptions<RePayOptions> options)
{
    private readonly RePayOptions _options=options.Value;
    private async Task<T> CallAsync<T>(string method,object payload,CancellationToken ct) where T:class
    {
        if(!Uri.TryCreate(_options.AgentCoreBaseUrl,UriKind.Absolute,out var root)||root.Scheme!="https"||string.IsNullOrWhiteSpace(_options.AgentChannelToken))throw new InvalidOperationException("Media service not configured");
        using var request=new HttpRequestMessage(HttpMethod.Post,$"{_options.AgentCoreBaseUrl.TrimEnd('/')}/api/agent-channel/media/{method}");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_options.AgentChannelToken);
        request.Content=JsonContent.Create(payload);
        using var response=await http.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken:ct) ?? throw new InvalidOperationException("Empty media response");
    }
    public Task<MediaInterpretation> InterpretAsync(string kind,PrivateAttachment attachment,string caption,string? preferredLanguage,CancellationToken ct) =>
        CallAsync<MediaInterpretation>("interpret",new {kind,mime=attachment.Mime,data=Convert.ToBase64String(attachment.Bytes),caption=ConversationMemory.Redact(caption),preferredLanguage},ct);
    public async Task<byte[]> SpeakAsync(string text,string language,CancellationToken ct)
    {
        var result=await CallAsync<VoiceResult>("speak",new {text=ConversationMemory.Redact(text),language},ct);
        if(result.Mime!="audio/mpeg"||result.Data.Length>3_000_000)throw new InvalidOperationException("Invalid audio reply");
        return Convert.FromBase64String(result.Data);
    }
}
