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
    public async Task<bool> SendAsync(string email,string code,bool registered,CancellationToken ct,string? language=null)
    {
        var config=options.Value;
        if(!config.WalletEmailOtpEnabled||!IsConfigured(config))
            throw new InvalidOperationException("Email verification is not configured.");
        if(!WalletRegistrationName.TryValidateEmail(email,out var recipient)||!Regex.IsMatch(code,@"\A[0-9]{6}\z"))
            throw new ArgumentException("Invalid verification message.");
        var en=string.Equals(language,"en",StringComparison.OrdinalIgnoreCase);
        var purpose=en?(registered?"Use this code to finish signing in to your RePay account":"Use this code to finish creating your new RePay account")
                      :(registered?"استخدم هذا الرمز لإتمام تسجيل دخولك إلى حسابك في ري باي":"استخدم هذا الرمز لإتمام تسجيل حسابك الجديد في ري باي");
        var text=en?$"Your verification code is {code}\n\n{purpose}\nThis code is valid for 5 minutes only, do not share it with anyone as the RePay team will never ask you for it\nIf you did not request this code you can safely ignore this message\n\nRePay — repay.sa"
                   :$"رمز التحقق {code}\n\n{purpose}\nهذا الرمز صالح لمدة ٥ دقائق فقط، لا تشاركه مع أي أحد ففريق ري باي لن يطلبه منك أبدًا\nإذا لم تطلب هذا الرمز يمكنك تجاهل هذه الرسالة بأمان\n\nري باي — repay.sa";
        var html=en?HtmlEn(code,purpose):Html(code,purpose);
        using var request=new HttpRequestMessage(HttpMethod.Post,SendUrl);
        request.Headers.Authorization=new("Bearer",config.WalletResendApiKey);
        // Buffered UTF-8 JSON with explicit Content-Length, like the SMS client.
        var payload=JsonSerializer.Serialize(new {from=config.WalletEmailFrom.Trim(),to=new[]{recipient},
            subject=en?"Your RePay verification code":"رمز التحقق في ري باي",text,html});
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

    // Simple black Arabic RTL template in the RePay font, inline CSS only
    private static string Html(string code,string purpose)=>$$"""
<!doctype html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="color-scheme" content="light">
<title>رمز التحقق في ري باي</title>
</head>
<body style="margin:0;padding:40px 24px;background-color:#ffffff;font-family:'Tajarib',-apple-system,BlinkMacSystemFont,'Segoe UI',Tahoma,Arial,sans-serif;color:#000000;">
<div style="display:none;max-height:0;overflow:hidden;mso-hide:all;">رمز التحقق الخاص بك في ري باي صالح لمدة ٥ دقائق</div>
<img src="https://wallet.repay.sa/assets/repay-logo.png" alt="RePay" width="36" height="36" style="display:block;width:36px;height:36px;">
<h1 style="margin:24px 0 0 0;font-size:24px;line-height:1.4;font-weight:700;color:#000000;">رمز التحقق</h1>
<p style="margin:12px 0 0 0;font-size:16px;line-height:1.8;color:#000000;">{{purpose}}</p>
<p dir="ltr" style="margin:28px 0 0 0;text-align:right;font-size:38px;line-height:1.2;font-weight:800;letter-spacing:8px;color:#000000;">{{code}}</p>
<p style="margin:20px 0 0 0;font-size:13px;line-height:1.8;color:#9a9a9a;">هذا الرمز صالح لمدة ٥ دقائق فقط، لا تشاركه مع أي أحد ففريق ري باي لن يطلبه منك أبدًا</p>
<p style="margin:12px 0 0 0;font-size:13px;line-height:1.8;color:#9a9a9a;">إذا لم تطلب هذا الرمز يمكنك تجاهل هذه الرسالة بأمان</p>
<p style="margin:36px 0 0 0;font-size:13px;line-height:1.9;color:#000000;"><a href="https://repay.sa" style="color:#000000;text-decoration:none;">repay.sa</a></p>
</body>
</html>
""";
    private static string HtmlEn(string code,string purpose)=>$$"""
<!doctype html>
<html lang="en" dir="ltr">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="color-scheme" content="light">
<title>Your RePay verification code</title>
</head>
<body style="margin:0;padding:40px 24px;background-color:#ffffff;font-family:'Tajarib',-apple-system,BlinkMacSystemFont,'Segoe UI',Tahoma,Arial,sans-serif;color:#000000;">
<div style="display:none;max-height:0;overflow:hidden;mso-hide:all;">Your RePay verification code is valid for 5 minutes</div>
<img src="https://wallet.repay.sa/assets/repay-logo.png" alt="RePay" width="36" height="36" style="display:block;width:36px;height:36px;">
<h1 style="margin:24px 0 0 0;font-size:24px;line-height:1.4;font-weight:700;color:#000000;">Verification code</h1>
<p style="margin:12px 0 0 0;font-size:16px;line-height:1.8;color:#000000;">{{purpose}}</p>
<p dir="ltr" style="margin:28px 0 0 0;font-size:38px;line-height:1.2;font-weight:800;letter-spacing:8px;color:#000000;">{{code}}</p>
<p style="margin:20px 0 0 0;font-size:13px;line-height:1.8;color:#9a9a9a;">This code is valid for 5 minutes only, do not share it with anyone as the RePay team will never ask you for it</p>
<p style="margin:12px 0 0 0;font-size:13px;line-height:1.8;color:#9a9a9a;">If you did not request this code you can safely ignore this message</p>
<p style="margin:36px 0 0 0;font-size:13px;line-height:1.9;color:#000000;"><a href="https://repay.sa" style="color:#000000;text-decoration:none;">repay.sa</a></p>
</body>
</html>
""";
}
