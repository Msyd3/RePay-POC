namespace RePay.WhatsAppPoc.Services;

public sealed class MediaConversation(MetaMediaClient meta,AgentMediaClient core)
{
    public async Task<MediaInterpretation> InterpretAsync(string kind,string mediaId,string mime,string caption,string? preferredLanguage,CancellationToken ct)
    {
        var attachment=await meta.DownloadAsync(kind,mediaId,mime,ct);
        try { return await core.InterpretAsync(kind,attachment,caption,preferredLanguage,ct); }
        finally { Array.Clear(attachment.Bytes); }
    }
    public async Task SendVoiceAsync(string to,string text,string language,CancellationToken ct)
    {
        var audio=await core.SpeakAsync(text,language,ct);
        try { await meta.SendAudioAsync(to,audio,ct); }
        finally { Array.Clear(audio); }
    }
}
