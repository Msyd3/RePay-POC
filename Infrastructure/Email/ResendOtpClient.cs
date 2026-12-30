using System.Diagnostics;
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
        var text=en?$"Your RePay verification code is {code}\n\n{purpose}\nThis code is valid for 5 minutes only. Do not share it with anyone. The RePay team will never ask you for it.\nIf you did not request this code, you can safely ignore this message.\n\nRePay — repay.sa"
                   :$"رمز التحقق {code}\n\n{purpose}\nهذا الرمز صالح لمدة ٥ دقائق فقط، لا تشاركه مع أي أحد. فريق ري باي لن يطلبه منك أبدًا.\nإذا لم تطلب هذا الرمز يمكنك تجاهل هذه الرسالة بأمان.\n\nري باي — repay.sa";
        var html=en?HtmlEn(code,purpose):Html(code,purpose);
        using var request=new HttpRequestMessage(HttpMethod.Post,SendUrl);
        request.Headers.Authorization=new("Bearer",config.WalletResendApiKey);
        // Buffered UTF-8 JSON with explicit Content-Length, like the SMS client.
        var payload=JsonSerializer.Serialize(new {from=config.WalletEmailFrom.Trim(),to=new[]{recipient},
            subject=en?"Your RePay verification code":"رمز التحقق في ري باي",text,html});
        request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
        // Resend returns 200 with an id on acceptance, not delivery. Never
        // retry here or log the response, recipient, OTP, body, or credential.
        // Measure provider acceptance (not inbox delivery). Only the elapsed
        // milliseconds and outcome are logged; no recipient/code/body/token.
        var started=Stopwatch.GetTimestamp();
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            var elapsed=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if(response.StatusCode==HttpStatusCode.OK)
            {
                logger.LogInformation("Resend OTP submission accepted in {ElapsedMilliseconds:F0} ms.",elapsed);
                return true;
            }
            logger.LogWarning("Resend OTP submission rejected, HTTP {StatusCode}, in {ElapsedMilliseconds:F0} ms.",(int)response.StatusCode,elapsed);
            return false;
        }
        catch(HttpRequestException){logger.LogWarning("Resend OTP submission failed after {ElapsedMilliseconds:F0} ms.",Stopwatch.GetElapsedTime(started).TotalMilliseconds);return false;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){logger.LogWarning("Resend OTP submission timed out after {ElapsedMilliseconds:F0} ms.",Stopwatch.GetElapsedTime(started).TotalMilliseconds);return false;}
    }

    // Email-safe layout: explicit direction/alignment on cells, plus one
    // contiguous six-digit code immediately after the verification heading.
    // The recipient's operating system decides whether/when to offer AutoFill.
    private static string Html(string code,string purpose)=>$$"""
<!doctype html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="color-scheme" content="light">
<title>رمز التحقق في ري باي</title>
</head>
<body dir="rtl" style="margin:0;padding:0;background-color:#ffffff;font-family:'Tajarib',-apple-system,BlinkMacSystemFont,'Segoe UI',Tahoma,Arial,sans-serif;color:#000000;direction:rtl;text-align:right;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" dir="rtl" style="width:100%;background-color:#ffffff;">
<tr><td dir="rtl" align="right" style="padding:40px 24px;direction:rtl;text-align:right;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" dir="rtl" style="width:100%;">
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;padding-bottom:24px;"><img src="https://wallet.repay.sa/assets/repay-logo.png" alt="RePay" width="48" height="48" style="display:inline-block;width:48px;height:48px;vertical-align:top;"></td></tr>
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;padding-bottom:12px;"><h1 style="margin:0;font-size:24px;line-height:1.4;font-weight:700;color:#000000;text-align:right;">رمز التحقق في ري باي</h1></td></tr>
<tr><td dir="ltr" align="right" style="direction:ltr;text-align:right;padding-bottom:20px;font-size:38px;line-height:1.2;font-weight:800;color:#000000;">{{code}}</td></tr>
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;padding-bottom:20px;"><p style="margin:0;font-size:16px;line-height:1.8;color:#000000;text-align:right;">{{purpose}}</p></td></tr>
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;padding-bottom:12px;"><p style="margin:0;font-size:13px;line-height:1.8;color:#666666;text-align:right;">هذا الرمز صالح لمدة ٥ دقائق فقط، لا تشاركه مع أي أحد. فريق ري باي لن يطلبه منك أبدًا.</p></td></tr>
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;padding-bottom:28px;"><p style="margin:0;font-size:13px;line-height:1.8;color:#666666;text-align:right;">إذا لم تطلب هذا الرمز يمكنك تجاهل هذه الرسالة بأمان.</p></td></tr>
<tr><td dir="rtl" align="right" style="direction:rtl;text-align:right;"><a href="https://repay.sa" dir="ltr" style="color:#000000;font-size:13px;line-height:1.9;text-decoration:none;">repay.sa</a></td></tr>
</table>
</td></tr>
</table>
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
<body dir="ltr" style="margin:0;padding:0;background-color:#ffffff;font-family:'Tajarib',-apple-system,BlinkMacSystemFont,'Segoe UI',Tahoma,Arial,sans-serif;color:#000000;direction:ltr;text-align:left;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" dir="ltr" style="width:100%;background-color:#ffffff;">
<tr><td dir="ltr" align="left" style="padding:40px 24px;direction:ltr;text-align:left;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" dir="ltr" style="width:100%;">
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:24px;"><img src="https://wallet.repay.sa/assets/repay-logo.png" alt="RePay" width="48" height="48" style="display:inline-block;width:48px;height:48px;vertical-align:top;"></td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:12px;"><h1 style="margin:0;font-size:24px;line-height:1.4;font-weight:700;color:#000000;text-align:left;">Your RePay verification code</h1></td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:20px;font-size:38px;line-height:1.2;font-weight:800;color:#000000;">{{code}}</td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:20px;"><p style="margin:0;font-size:16px;line-height:1.8;color:#000000;text-align:left;">{{purpose}}</p></td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:12px;"><p style="margin:0;font-size:13px;line-height:1.8;color:#666666;text-align:left;">This code is valid for 5 minutes only. Do not share it with anyone. The RePay team will never ask you for it.</p></td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;padding-bottom:28px;"><p style="margin:0;font-size:13px;line-height:1.8;color:#666666;text-align:left;">If you did not request this code, you can safely ignore this message.</p></td></tr>
<tr><td dir="ltr" align="left" style="direction:ltr;text-align:left;"><a href="https://repay.sa" dir="ltr" style="color:#000000;font-size:13px;line-height:1.9;text-decoration:none;">repay.sa</a></td></tr>
</table>
</td></tr>
</table>
</body>
</html>
""";
}
