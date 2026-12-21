using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class MetaWhatsAppClient(HttpClient http, IOptions<RePayOptions> options) : IOutboundMessageChannel
{
    private readonly RePayOptions _options = options.Value;
    public string PhoneNumberId => _options.MetaPhoneNumberId;
    public async Task SendReviewAsync(string to, string text, string reviewId, string language, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildMessagesUri());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.MetaAccessToken);
        var summaryUrl = new Uri(new Uri(_options.WalletBaseUrl.TrimEnd('/') + "/"), $"summary?id={Uri.EscapeDataString(reviewId)}").ToString();
        request.Content = JsonContent.Create(new { messaging_product = "whatsapp", to, type = "interactive", interactive = new { type = "cta_url", body = new { text }, action = new { name = "cta_url", parameters = new { url = summaryUrl, display_text = language == "en" ? "Confirm operation" : "تأكيد العملية" } } } });
        // Materialize JSON so HTTP/1.1 uses Content-Length rather than chunked framing.
        await request.Content.LoadIntoBufferAsync(ct);
        using var response = await http.SendAsync(request, ct);
        await EnsureMetaSuccessAsync(response, ct);
    }
    public async Task SendServiceReviewAsync(string to,string text,string token,string language,CancellationToken ct)
    {
        if(!ServiceReviewDraft.ValidToken(token))throw new InvalidOperationException("Invalid review token.");
        // A fragment avoids exposing the capability in a query string or Referer
        // when the review page first loads. The page reads it in its own origin.
        var url=new Uri(new Uri(_options.ServiceReviewBaseUrl.TrimEnd('/')+"/"),"order-review#"+token).AbsoluteUri;
        var label=language=="en"?"Review option":"مراجعة الخيار";
        try {await SendPayloadAsync(new {messaging_product="whatsapp",to,type="interactive",interactive=new {type="cta_url",body=new {text},action=new {name="cta_url",parameters=new {url,display_text=label}}}},ct);}
        catch(HttpRequestException ex) when(!ct.IsCancellationRequested&&ex.StatusCode is not null)
        {await SendTextAsync(to,text+"\n"+url,ct);}
    }
    // Use the merchant URL as a native button rather than displaying encoded URLs.
    public async Task SendSourceAsync(string to,SourceOption option,int number,string language,CancellationToken ct)
    {
        if(!StudioAgentClient.SafeSourceUrl(option.Url))throw new InvalidOperationException("Unsafe source URL");
        if(StudioAgentClient.SafeCard(option.Card) is { } card)
        {
            var detailPrefix=number>0?$"{number}. ":"";
            if(card.Data is not null)
            {
                try{await SendGeneratedCardAsync(to,Convert.FromBase64String(card.Data),detailPrefix+option.Title,ct);return;}
                catch(HttpRequestException ex) when(!ct.IsCancellationRequested&&ex.StatusCode is not null){}
                catch(InvalidOperationException) when(!ct.IsCancellationRequested){}
            }
            await SendTextAsync(to,detailPrefix+card.Caption,ct);return;
        }
        var caption=(number>0?$"{number}. ":"")+option.Title+"\n"+new Uri(option.Url).Host.Replace("www.","");
        var label=language=="en"?"Open source":"فتح المصدر";
        var hasPhoto=StudioAgentClient.SafeImageUrl(option.Image);
        object Action()=>new {name="cta_url",parameters=new {url=option.Url,display_text=label}};
        object interactive=hasPhoto?new {type="cta_url",header=new {type="image",image=new {link=option.Image}},body=new {text=caption},action=Action()}:new {type="cta_url",body=new {text=caption},action=Action()};
        try{await SendPayloadAsync(new {messaging_product="whatsapp",to,type="interactive",interactive},ct);}
        catch(HttpRequestException ex) when(!ct.IsCancellationRequested&&ex.StatusCode is not null)
        {
            // A provider rejection must not hide the link. Try a regular image
            // with its link, then plain text if the image cannot be delivered.
            if(hasPhoto)
            {
                try{await SendImageAsync(to,option.Image!,caption+"\n"+option.Url,ct);return;}
                catch(HttpRequestException) when(!ct.IsCancellationRequested){}
                catch(InvalidOperationException){}
            }
            await SendTextAsync(to,caption+"\n"+option.Url,ct);
        }
    }
    // Meta's native read receipt + typing indicator, not a chat message.
    public Task ShowTypingAsync(string messageId,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(messageId)||messageId.Length>500)return Task.CompletedTask;
        return SendPayloadAsync(new {messaging_product="whatsapp",status="read",message_id=messageId,typing_indicator=new {type="text"}},ct);
    }
    public Task SendReactionAsync(string to,string messageId,string emoji,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(messageId)||messageId.Length>500||!new[]{"👋","🙌","🔎","⏰","🎉"}.Contains(emoji))return Task.CompletedTask;
        return SendPayloadAsync(new {messaging_product="whatsapp",to,type="reaction",reaction=new {message_id=messageId,emoji}},ct);
    }
    private async Task SendPayloadAsync(object payload,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,BuildMessagesUri());
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_options.MetaAccessToken);
        request.Content=JsonContent.Create(payload);
        await request.Content.LoadIntoBufferAsync(ct);
        using var response=await http.SendAsync(request,ct);
        await EnsureMetaSuccessAsync(response,ct);
    }
    private async Task SendGeneratedCardAsync(string to,byte[] image,string caption,CancellationToken ct)
    {
        if(image.Length is <24 or >450000||caption.Length>1024)throw new InvalidOperationException("Invalid generated card");
        using var upload=new HttpRequestMessage(HttpMethod.Post,$"{_options.MetaGraphBaseUrl.TrimEnd('/')}/{_options.MetaGraphApiVersion}/{_options.MetaPhoneNumberId}/media");
        upload.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_options.MetaAccessToken);
        using var form=new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"),"messaging_product");
        form.Add(new StringContent("image/png"),"type");
        using var file=new ByteArrayContent(image);file.Headers.ContentType=new MediaTypeHeaderValue("image/png");form.Add(file,"file","repay-flight.png");
        upload.Content=form;
        using var response=await http.SendAsync(upload,ct);await EnsureMetaSuccessAsync(response,ct);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var id=json.RootElement.TryGetProperty("id",out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
        if(id is null||!System.Text.RegularExpressions.Regex.IsMatch(id,@"^[0-9]{1,32}$"))throw new InvalidOperationException("Invalid card media ID");
        await SendPayloadAsync(new {messaging_product="whatsapp",to,type="image",image=new {id,caption}},ct);
    }
    public async Task SendImageAsync(string to,string imageUrl,string caption,CancellationToken ct)
    {
        // Meta retrieves the public image from its source. The gateway never
        // opens arbitrary image URLs on its private application network.
        if(!StudioAgentClient.SafeImageUrl(imageUrl)||caption.Length>1024)throw new InvalidOperationException("Invalid public source image");
        using var request=new HttpRequestMessage(HttpMethod.Post,BuildMessagesUri());
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_options.MetaAccessToken);
        request.Content=JsonContent.Create(new {messaging_product="whatsapp",to,type="image",image=new {link=imageUrl,caption}});
        await request.Content.LoadIntoBufferAsync(ct);
        using var response=await http.SendAsync(request,ct);
        await EnsureMetaSuccessAsync(response,ct);
    }
    public async Task SendWalletOtpTemplateAsync(string to,string code,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(_options.WalletOtpTemplateName))throw new InvalidOperationException("Authentication template not configured.");
        using var request=new HttpRequestMessage(HttpMethod.Post,BuildMessagesUri());
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_options.MetaAccessToken);
        request.Content=JsonContent.Create(new {messaging_product="whatsapp",to,type="template",template=new {
            name=_options.WalletOtpTemplateName,language=new {code=_options.WalletOtpTemplateLanguage},
            components=new object[]{
                new {type="body",parameters=new[]{new {type="text",text=code}}},
                new {type="button",sub_type="url",index="0",parameters=new[]{new {type="text",text=code}}}
            }}});
        await request.Content.LoadIntoBufferAsync(ct);
        using var response=await http.SendAsync(request,ct);
        await EnsureMetaSuccessAsync(response,ct);
    }
    public async Task SendTextAsync(string to, string text, CancellationToken ct) =>
        _ = await SendTextWithIdAsync(to, text, false, ct);
    public Task<string?> SendReminderAsync(string to, string text, CancellationToken ct) => SendTextWithIdAsync(to, text, true, ct);
    private async Task<string?> SendTextWithIdAsync(string to, string text, bool readId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildMessagesUri());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.MetaAccessToken);
        request.Content = JsonContent.Create(new { messaging_product = "whatsapp", to, type = "text", text = new { body = text } });
        // Materialize JSON so HTTP/1.1 uses Content-Length rather than chunked framing.
        await request.Content.LoadIntoBufferAsync(ct);
        using var response = await http.SendAsync(request, ct);
        await EnsureMetaSuccessAsync(response, ct);
        if (!readId) return null;
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return result.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array
            && messages.GetArrayLength() > 0 && messages[0].TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;
    }
    private Uri BuildMessagesUri() => new($"{_options.MetaGraphBaseUrl.TrimEnd('/')}/{_options.MetaGraphApiVersion}/{_options.MetaPhoneNumberId}/messages");
    private static async Task EnsureMetaSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        // Log only fixed categories and numeric support identifiers; never provider-supplied text.
        string code = "unknown", subcode = "unknown", trace = "unknown", transient = "unknown";
        string type = "unknown", messageClass = "unknown", detailsClass = "unknown";
        try
        {
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (error.RootElement.ValueKind == JsonValueKind.Object
                && error.RootElement.TryGetProperty("error", out var errorObject)
                && errorObject.ValueKind == JsonValueKind.Object)
            {
                if (errorObject.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var n)) code = n.ToString();
                if (errorObject.TryGetProperty("error_subcode", out var sc) && sc.ValueKind == JsonValueKind.Number && sc.TryGetInt64(out var sn)) subcode = sn.ToString();
                if (errorObject.TryGetProperty("is_transient", out var t) && t.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    transient = t.GetBoolean() ? "true" : "false";
                if (errorObject.TryGetProperty("fbtrace_id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    var candidate = id.GetString();
                    if (candidate is { Length: > 0 and <= 128 } && candidate.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                        trace = candidate;
                }
                type = ReadSafeType(errorObject);
                messageClass = ClassifyProviderText(errorObject, "message");
                if (errorObject.TryGetProperty("error_data", out var errorData)
                    && errorData.ValueKind == JsonValueKind.Object)
                    detailsClass = ClassifyProviderText(errorData, "details");
            }
        }
        catch (JsonException) { }
        throw new HttpRequestException(
            $"Meta send failed: HTTP {(int)response.StatusCode}, code {code}, subcode {subcode}, transient {transient}, type {type}, message_class {messageClass}, details_class {detailsClass}, trace {trace}",
            null, response.StatusCode);
    }

    private static string ReadSafeType(JsonElement errorObject)
    {
        if (!errorObject.TryGetProperty("type", out var value) || value.ValueKind != JsonValueKind.String)
            return "unknown";
        return value.GetString() switch
        {
            "OAuthException" => "OAuthException",
            "GraphMethodException" => "GraphMethodException",
            "GraphAPIException" => "GraphAPIException",
            _ => "unknown"
        };
    }

    private static string ClassifyProviderText(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return "unknown";
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return "unknown";
        // Convert provider text into a fixed category so arbitrary echoed data cannot enter logs.
        var normalized = text.Trim().ToLowerInvariant();
        if (normalized.StartsWith("(#"))
        {
            var close = normalized.IndexOf(')');
            if (close >= 0) normalized = normalized[(close + 1)..].Trim();
        }
        if (normalized.Contains("unknown error")) return "unknown_error";
        if (normalized.Contains("invalid request")) return "invalid_request";
        if (normalized.Contains("permission") || normalized.Contains("access denied")) return "access_restriction";
        if (normalized.Contains("parameter") || normalized.Contains("missing")) return "invalid_parameter";
        if (normalized.Contains("template")) return "template";
        if (normalized.Contains("temporar") || normalized.Contains("unavailable") || normalized.Contains("overloaded"))
            return "temporary_service_issue";
        if (normalized.Contains("account") || normalized.Contains("billing") || normalized.Contains("registration"))
            return "account_configuration";
        return "unclassified";
    }
}
