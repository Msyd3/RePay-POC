using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

// Real HTTP routing/CORS and real PostgreSQL identity store. Meta is mocked.
internal static class WalletSplitHttpChecks
{
    public static async Task RunAsync(ConversationStore db,string pg,string phone,Action<bool,string> check)
    {
        const string origin="https://wallet.repay.sa", host="repay-whatsapp-gateway-xtnyng.tarout.app";
        var options=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,DatabaseConnectionString=pg,MetaAccessToken="test-only",MetaPhoneNumberId="test" };
        var transport=new RecordingHandler();
        var wrapped=Options.Create(options);
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(wrapped);
        builder.Services.AddSingleton(new MetaWhatsAppClient(new HttpClient(transport),wrapped));
        builder.Services.AddCors(o=>o.AddPolicy("wallet-summary",p=>p.WithOrigins(options.WalletOrigins).WithMethods("GET","POST","PATCH").WithHeaders("Accept","Authorization","Content-Type","X-CSRF-Token")));
        builder.Services.AddRateLimiter(o=>{
            o.AddPolicy("wallet-auth",ctx=>WalletSecurity.IpLimit(ctx,120));
            o.AddPolicy("wallet-otp-send",ctx=>WalletSecurity.IpLimit(ctx,20));
            o.AddPolicy("wallet-otp-verify",ctx=>WalletSecurity.IpLimit(ctx,40));
        });
        await using var app=builder.Build();
        app.UseRouting();app.UseCors("wallet-summary");app.UseRateLimiter();app.MapWalletApi();
        await app.StartAsync();
        var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client=new HttpClient(new HttpClientHandler{UseCookies=false}){BaseAddress=new Uri(address)};
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,string? token=null,string? csrf=null,object? data=null,string? requestOrigin=origin,string requestHost=host)
        {
            using var request=new HttpRequestMessage(method,path);
            request.Headers.Host=requestHost;
            if(requestOrigin is not null)request.Headers.TryAddWithoutValidation("Origin",requestOrigin);
            if(token is not null)request.Headers.Authorization=new("Bearer",token);
            if(csrf is not null)request.Headers.TryAddWithoutValidation("X-CSRF-Token",csrf);
            if(data is not null)request.Content=JsonContent.Create(data);
            return await client.SendAsync(request);
        }
        using(var pre=new HttpRequestMessage(HttpMethod.Options,"/api/profile"))
        {
            pre.Headers.Host=host;
            pre.Headers.TryAddWithoutValidation("Origin",origin);
            pre.Headers.TryAddWithoutValidation("Access-Control-Request-Method","PATCH");
            pre.Headers.TryAddWithoutValidation("Access-Control-Request-Headers","authorization,content-type,x-csrf-token");
            using var res=await client.SendAsync(pre);
            check(res.IsSuccessStatusCode && res.Headers.GetValues("Access-Control-Allow-Origin").Single()==origin && !res.Headers.Contains("Access-Control-Allow-Credentials"),"GitHub Pages CORS preflight allows exact origin and no ambient credentials");
        }
        using(var blocked=await Send(HttpMethod.Get,"/api/session",requestOrigin:"https://attacker.example"))
            check(blocked.StatusCode==HttpStatusCode.ServiceUnavailable && !blocked.Headers.Contains("Access-Control-Allow-Origin"),"Untrusted origin cannot mint a split session");
        using(var wrongHost=await Send(HttpMethod.Get,"/api/session",requestHost:"attacker.example"))
            check(wrongHost.StatusCode==HttpStatusCode.ServiceUnavailable,"Unexpected API host rejected");
        using var start=await Send(HttpMethod.Get,"/api/session");
        check(start.IsSuccessStatusCode && !start.Headers.Contains("Set-Cookie"),"Split bootstrap is cookieless");
        var initial=await start.Content.ReadFromJsonAsync<JsonElement>();
        var token=initial.GetProperty("sessionToken").GetString()!;
        var csrf=initial.GetProperty("csrfToken").GetString()!;
        using(var anonymous=await Send(HttpMethod.Get,"/api/profile",token))
            check(anonymous.StatusCode==HttpStatusCode.Unauthorized,"Anonymous token cannot read profile");
        using(var withoutCsrf=await Send(HttpMethod.Post,"/api/auth/otp/request",token,data:new{phone}))
            check(withoutCsrf.StatusCode==HttpStatusCode.Forbidden && transport.Bodies.Count==0,"OTP mutation needs CSRF");
        using var requested=await Send(HttpMethod.Post,"/api/auth/otp/request",token,csrf,new{phone});
        check(requested.IsSuccessStatusCode && transport.Bodies.Count==1,"Registered synthetic user's OTP reaches mocked WhatsApp");
        var challenge=(await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var body=JsonDocument.Parse(transport.Bodies.Single()).RootElement.GetProperty("text").GetProperty("body").GetString()!;
        var code=Regex.Match(body,"[0-9]{6}").Value;
        check(code.Length==6,"Mock transport receives six-digit OTP");
        using var verified=await Send(HttpMethod.Post,"/api/auth/otp/verify",token,csrf,new{challengeId=challenge,code});
        check(verified.IsSuccessStatusCode && !verified.Headers.Contains("Set-Cookie"),"Verified split login rotates opaque bearer");
        var authenticated=(await verified.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        check(authenticated!=token,"Old bootstrap token cannot become the authenticated session");
        using(var old=await Send(HttpMethod.Get,"/api/profile",token))
            check(old.StatusCode==HttpStatusCode.Unauthorized,"Old token remains unauthenticated");
        using(var profile=await Send(HttpMethod.Get,"/api/profile",authenticated))
        {
            check(profile.IsSuccessStatusCode,"Verified customer profile returned");
            var identity=await profile.Content.ReadFromJsonAsync<JsonElement>();
            check(identity.GetProperty("publicId").GetString() is {Length:10} && !identity.TryGetProperty("userId",out _),"Profile exposes only the public identifier");
        }
        using(var crossOrigin=await Send(HttpMethod.Get,"/api/profile",authenticated,requestOrigin:"https://attacker.example"))
            check(crossOrigin.StatusCode==HttpStatusCode.ServiceUnavailable,"Even a bearer presented from a wrong browser origin is rejected");
        using(var forbiddenPayment=await Send(HttpMethod.Get,"/api/wallet/approvals/"+new string('a',32),authenticated))
            check(forbiddenPayment.StatusCode==HttpStatusCode.NotFound,"Payment approval unavailable in split identity pilot");
        using var refreshing=await Send(HttpMethod.Get,"/api/session",authenticated);
        var renewed=(await refreshing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var patch=await Send(HttpMethod.Patch,"/api/profile",authenticated,renewed,new{fullName="محمد سالم"}))
            check(patch.IsSuccessStatusCode && (await db.FindByMobileAsync(phone,default))?.DisplayName=="محمد سالم","Profile edit uses the shared account directory");
        using(var logout=await Send(HttpMethod.Post,"/api/auth/logout",authenticated,renewed))
            check(logout.StatusCode==HttpStatusCode.NoContent,"Split logout revokes server session");
        using(var revoked=await Send(HttpMethod.Get,"/api/profile",authenticated))
            check(revoked.StatusCode==HttpStatusCode.Unauthorized,"Revoked split session rejected");
        await app.StopAsync();
    }
}
