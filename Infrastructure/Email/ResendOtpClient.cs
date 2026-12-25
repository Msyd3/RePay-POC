using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// Separate email OTP setup, independent of the SMS provider. RePay owns the
// OTP lifecycle; only the configured sender, the validated recipient, and one
// fixed transactional message are submitted to Resend.
public sealed class ResendOtpClient(HttpClient http,IOptions<RePayOptions> options,ILogger<ResendOtpClient> logger)
{
    private static readonly Uri SendUrl=new("https://api.resend.com/emails");
    public static bool IsConfigured(RePayOptions options)=>
        Regex.IsMatch(options.WalletResendApiKey??"",@"\A[\x21-\x7E]{16,512}\z") &&
        ValidFrom(options.WalletEmailFrom);
    private static bool ValidFrom(string? from)
    {
        var value=(from??"").Trim();
        var match=Regex.Match(value,@"\A(?:[^<>\r\n]{1,64}<)?([^<>\s]+@[^<>\s]+)>?\z");
        return match.Success && WalletRegistrationName.TryValidateEmail(match.Groups[1].Value,out _)
            && (value.Contains('<')==value.EndsWith('>'));
    }
    public async Task<bool> SendAsync(string email,string code,bool registered,CancellationToken ct)
    {
        var config=options.Value;
        if(!config.WalletEmailOtpEnabled||!IsConfigured(config))
            throw new InvalidOperationException("Email verification is not configured.");
        if(!WalletRegistrationName.TryValidateEmail(email,out var recipient)||!Regex.IsMatch(code,@"\A[0-9]{6}\z"))
            throw new ArgumentException("Invalid verification message.");
        var purpose=registered?"لتسجيل دخول لحسابك في ري باي":"لتسجيل حساب جديد في ري باي";
        var text=$"رمز التحقق {code}\n{purpose}\nصالح لمدة ٥ دقائق. لا تشاركه مع أي أحد.";
        var html=$"""<!doctype html><html lang="ar" dir="rtl"><body style="font-family:system-ui,sans-serif;color:#1d1d1f"><p>{purpose}</p><p style="font-size:28px;font-weight:700;letter-spacing:4px" dir="ltr">{code}</p><p>رمز التحقق صالح لمدة ٥ دقائق. لا تشاركه مع أي أحد.</p></body></html>""";
        using var request=new HttpRequestMessage(HttpMethod.Post,SendUrl);
        request.Headers.Authorization=new("Bearer",config.WalletResendApiKey);
        // Buffered UTF-8 JSON with explicit Content-Length, like the SMS client.
        var payload=JsonSerializer.Serialize(new {from=config.WalletEmailFrom.Trim(),to=new[]{recipient},
            subject="رمز التحقق في ري باي",text,html});
        request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
        // Resend returns 200 with an id on acceptance, not delivery. Never
        // retry here or log the response, recipient, OTP, body, or credential.
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(response.StatusCode==HttpStatusCode.OK)return true;
            logger.LogWarning("Resend OTP submission rejected, HTTP {StatusCode}.",(int)response.StatusCode);
            return false;
        }
        catch(HttpRequestException){logger.LogWarning("Resend OTP submission failed.");return false;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){logger.LogWarning("Resend OTP submission timed out.");return false;}
    }
}
