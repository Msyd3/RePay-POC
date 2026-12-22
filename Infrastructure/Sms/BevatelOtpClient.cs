using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// RePay owns the OTP lifecycle. Only its approved sender, normalized mobile,
// and one fixed transactional message are submitted to the SMS provider.
public sealed class BevatelOtpClient(HttpClient http,IOptions<RePayOptions> options,ILogger<BevatelOtpClient> logger)
{
    private static readonly Uri SendUrl=new("https://sms-api.bevatel.com/msgs/sms");
    public static bool IsConfigured(RePayOptions options)=>
        Regex.IsMatch(options.WalletBevatelApiKey??"",@"\A[\x21-\x7E]{16,512}\z") &&
        Regex.IsMatch(options.WalletBevatelSenderId??"",@"\A[A-Za-z0-9_. -]{1,24}\z");
    public async Task SendAsync(string phone,string code,bool registered,CancellationToken ct)
    {
        var config=options.Value;
        if(!string.Equals(config.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase)||!IsConfigured(config))
            throw new InvalidOperationException("Bevatel verification is not configured.");
        if(!Regex.IsMatch(phone,@"\A9665[0-9]{8}\z")||!Regex.IsMatch(code,@"\A[0-9]{6}\z"))
            throw new ArgumentException("Invalid verification message.");
        var body=registered?$"رمز التحقق {code}\nلتسجيل دخول لحسابك في ري باي":$"رمز التحقق {code}\nلتسجيل حساب جديد في ري باي";
        using var request=new HttpRequestMessage(HttpMethod.Post,SendUrl);
        request.Headers.Authorization=new("Bearer",config.WalletBevatelApiKey);
        request.Content=JsonContent.Create(new {src=config.WalletBevatelSenderId,dests=new[]{phone},body,
            msgClass="transactional",secure=true,delay=0,validity=5,maxParts=1,dlr=true});
        // Bevatel documents HTTP 200 as the send response, without response schema.
        // A successful response means accepted, not delivered. Never retry here or
        // log the response, recipient, OTP, request body, or credential.
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(response.StatusCode!=HttpStatusCode.OK)
                logger.LogWarning("Bevatel OTP submission rejected, HTTP {StatusCode}.",(int)response.StatusCode);
        }
        catch(HttpRequestException){logger.LogWarning("Bevatel OTP submission failed.");}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){logger.LogWarning("Bevatel OTP submission timed out.");}
    }
}
