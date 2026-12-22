using System.Net;
using System.Text;
using System.Text.Json;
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
    public async Task<bool> SendAsync(string phone,string code,bool registered,CancellationToken ct)
    {
        var config=options.Value;
        if(!string.Equals(config.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase)||!IsConfigured(config))
            throw new InvalidOperationException("Bevatel verification is not configured.");
        if(!Regex.IsMatch(phone,@"\A9665[0-9]{8}\z")||!Regex.IsMatch(code,@"\A[0-9]{6}\z"))
            throw new ArgumentException("Invalid verification message.");
        var body=registered?$"رمز التحقق {code}\nلتسجيل دخول لحسابك في ري باي":$"رمز التحقق {code}\nلتسجيل حساب جديد في ري باي";
        using var request=new HttpRequestMessage(HttpMethod.Post,SendUrl);
        request.Headers.Authorization=new("Bearer",config.WalletBevatelApiKey);
        // Send a buffered UTF-8 JSON body with explicit Content-Length instead
        // of a streaming/chunked request: compatible with the SMS HTTP gateway.
        var payload=JsonSerializer.Serialize(new {src=config.WalletBevatelSenderId,dests=new[]{phone},body,
            msgClass="transactional",secure=true,delay=0,validity=5,maxParts=1,dlr=true});
        request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
        // Bevatel documents HTTP 200 as the send response, without response schema.
        // A successful response means accepted, not delivered. Never retry here or
        // log the response, recipient, OTP, request body, or credential.
        try
        {
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(response.StatusCode==HttpStatusCode.OK)return true;
            // The provider error may contain the destination or SMS text. Keep
            // only predefined categories; never include the raw error.
            var reason="unknown";
            try
            {
                await using var stream=await response.Content.ReadAsStreamAsync(ct);
                var buffer=new byte[4096];
                var count=await stream.ReadAsync(buffer,ct);
                reason=Classify(Encoding.UTF8.GetString(buffer,0,count));
            }
            catch(Exception ex) when(ex is IOException or HttpRequestException or OperationCanceledException){ }
            logger.LogWarning("Bevatel OTP submission rejected, HTTP {StatusCode}, category {Category}.",(int)response.StatusCode,reason);
            return false;
        }
        catch(HttpRequestException){logger.LogWarning("Bevatel OTP submission failed.");return false;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){logger.LogWarning("Bevatel OTP submission timed out.");return false;}
    }
    private static string Classify(string error)
    {
        error=error.ToLowerInvariant();
        if(error.Contains("sender")||error.Contains("source address")||error.Contains("src"))return "sender";
        if(error.Contains("msgclass")||error.Contains("transactional")||error.Contains("promotional"))return "traffic-class";
        if(error.Contains("credit")||error.Contains("balance"))return "balance";
        if(error.Contains("country")||error.Contains("geo")||error.Contains("route"))return "routing";
        if(error.Contains("destination")||error.Contains("dests")||error.Contains("mobile number"))return "destination";
        if(error.Contains("secure"))return "secure-sms";
        if(error.Contains("validity")||error.Contains("maxparts")||error.Contains("parts"))return "message-limits";
        if(error.Contains("json")||error.Contains("content-type"))return "request-format";
        return "unknown";
    }
}
