using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed record PrivateAttachment(string Mime, byte[] Bytes);
public sealed class MetaMediaClient(HttpClient http, IOptions<RePayOptions> options)
{
    private readonly RePayOptions _options = options.Value;
    private string Graph => $"{_options.MetaGraphBaseUrl.TrimEnd('/')}/{_options.MetaGraphApiVersion}";
    private HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.MetaAccessToken);
        return request;
    }
    private static string Mime(string? mime) => (mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
    private static bool Supported(string kind, string mime) => kind switch {
        "image" => mime is "image/jpeg" or "image/png" or "image/webp",
        "audio" => mime is "audio/ogg" or "audio/opus" or "audio/mpeg" or "audio/mp4" or "audio/aac" or "audio/wav" or "audio/webm",
        _ => false
    };
    public static bool SafeDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && (uri.Host == "lookaside.fbsbx.com" || uri.Host == "mmg.whatsapp.net" || uri.Host.EndsWith(".fbcdn.net", StringComparison.OrdinalIgnoreCase));
    public async Task<PrivateAttachment> DownloadAsync(string kind, string id, string expectedMime, CancellationToken ct)
    {
        if (!Regex.IsMatch(id,@"^[0-9]{1,32}$") || kind is not ("audio" or "image")) throw new InvalidOperationException("Unsupported attachment");
        var max = kind == "image" ? 5 * 1024 * 1024 : 8 * 1024 * 1024;
        using var metadata = Request(HttpMethod.Get, $"{Graph}/{id}?phone_number_id={Uri.EscapeDataString(_options.MetaPhoneNumberId)}");
        using var metaResponse = await http.SendAsync(metadata, ct);
        metaResponse.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await metaResponse.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        var url = root.GetProperty("url").GetString();
        var mime = Mime(root.GetProperty("mime_type").GetString());
        if (!SafeDownloadUrl(url) || !Supported(kind,mime) || (!string.IsNullOrWhiteSpace(expectedMime) && Mime(expectedMime) != mime))
            throw new InvalidOperationException("Unsupported attachment");
        if (root.TryGetProperty("file_size",out var size) && size.TryGetInt64(out var length) && (length > max || length <= 0))
            throw new InvalidOperationException("Attachment exceeds limit");
        using var download = Request(HttpMethod.Get,url!);
        using var response = await http.SendAsync(download,HttpCompletionOption.ResponseHeadersRead,ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long bytes && bytes > max) throw new InvalidOperationException("Attachment exceeds limit");
        var actualMime=Mime(response.Content.Headers.ContentType?.MediaType);
        if (actualMime.Length>0 && actualMime!="application/octet-stream" && actualMime!=mime) throw new InvalidOperationException("Attachment MIME mismatch");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk=new byte[81920];
        int read;
        while((read=await stream.ReadAsync(chunk.AsMemory(),ct))>0)
        {
            if(buffer.Length+read>max)throw new InvalidOperationException("Attachment exceeds limit");
            buffer.Write(chunk,0,read);
        }
        if(buffer.Length==0)throw new InvalidOperationException("Empty attachment");
        return new PrivateAttachment(mime,buffer.ToArray());
    }
    public async Task SendAudioAsync(string to,byte[] audio,CancellationToken ct)
    {
        if(!Regex.IsMatch(to,@"^9665[0-9]{8}$")||audio.Length is <16 or >2097152)throw new InvalidOperationException("Invalid audio");
        using var upload=Request(HttpMethod.Post,$"{Graph}/{_options.MetaPhoneNumberId}/media");
        using var form=new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"),"messaging_product");
        form.Add(new StringContent("audio/mpeg"),"type");
        using var file=new ByteArrayContent(audio);
        file.Headers.ContentType=new MediaTypeHeaderValue("audio/mpeg");
        form.Add(file,"file","reply.mp3");
        upload.Content=form;
        using var uploaded=await http.SendAsync(upload,ct);
        uploaded.EnsureSuccessStatusCode();
        using var uploadedJson=JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync(ct));
        var id=uploadedJson.RootElement.GetProperty("id").GetString();
        if(id is null||!Regex.IsMatch(id,@"^[0-9]{1,32}$"))throw new InvalidOperationException("Invalid media identifier");
        using var message=Request(HttpMethod.Post,$"{Graph}/{_options.MetaPhoneNumberId}/messages");
        message.Content=JsonContent.Create(new { messaging_product="whatsapp",to,type="audio",audio=new {id} });
        await message.Content.LoadIntoBufferAsync(ct);
        using var sent=await http.SendAsync(message,ct);
        sent.EnsureSuccessStatusCode();
    }
}
