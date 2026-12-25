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
using Microsoft.Extensions.Logging.Abstractions;
using RePay.WhatsAppPoc.Services;
using RePay.Vault.Bridge;
using System.Security.Cryptography;

// Real HTTP routing/CORS and real PostgreSQL identity store. Meta is mocked.
internal static class WalletSplitHttpChecks
{
    public static async Task RunAsync(ConversationStore db,string pg,string phone,Action<bool,string> check)
    {
        const string origin="https://wallet.repay.sa", host="repay-whatsapp-gateway-xtnyng.tarout.app";
        var options=new RePayOptions { WalletAuthEnabled=true,WalletLegalVersion="test-doc-v1",WalletSplitFrontendEnabled=true,WalletTestCardsEnabled=true,WalletOtpProvider="meta",WalletOtpTemplateName="repay_test_otp",DatabaseConnectionString=pg,MetaAccessToken="test-only",MetaPhoneNumberId="test" };
        var transport=new RecordingHandler();
        var wrapped=new SwitchableOptions(options);
        var smsTransport=new SmsRecordingHandler();
        var bridgeKey=RandomNumberGenerator.GetBytes(32);
        using var bridgeVerifier=new VaultBridgeVerifier(bridgeKey);
        var bridgeTransport=new SandboxRecordingHandler(bridgeVerifier);
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(wrapped);
        builder.Services.AddSingleton(new MetaWhatsAppClient(new HttpClient(transport),wrapped));
        builder.Services.AddSingleton(new BevatelOtpClient(new HttpClient(smsTransport),wrapped,NullLogger<BevatelOtpClient>.Instance));
        var mailTransport=new MailRecordingHandler();
        builder.Services.AddSingleton(new ResendOtpClient(new HttpClient(mailTransport),wrapped,NullLogger<ResendOtpClient>.Instance));
        builder.Services.AddSingleton(new VaultSandboxClient(new HttpClient(bridgeTransport),wrapped));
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
        var template=JsonDocument.Parse(transport.Bodies.Single()).RootElement.GetProperty("template");
        var code=template.GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString()!;
        check(template.GetProperty("components")[1].GetProperty("parameters")[0].GetProperty("text").GetString()==code,"Authentication template includes matching body and copy code");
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
        using(var saveCard=await Send(HttpMethod.Post,"/api/wallet/test-cards",authenticated,renewed,new{fixture="visa"}))
            check(saveCard.StatusCode==HttpStatusCode.NoContent,"Verified owner saves a test card");
        using(var duplicate=await Send(HttpMethod.Post,"/api/wallet/test-cards",authenticated,renewed,new{fixture="visa"}))
            check(duplicate.StatusCode==HttpStatusCode.Conflict,"Database rejects duplicate test card");
        using(var raw=await Send(HttpMethod.Post,"/api/wallet/test-cards",authenticated,renewed,new{fixture="invalid"}))
            check(raw.StatusCode==HttpStatusCode.BadRequest,"Only fixed test fixtures are accepted");
        string cardId;
        using(var listed=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
        {
            var all=(await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards");
            check(all.GetArrayLength()==1&&all[0].GetProperty("last4").GetString()=="4242","Test cards persisted; only metadata returned");
            cardId=all[0].GetProperty("id").GetString()!;
        }
        var newPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        using var newStart=await Send(HttpMethod.Get,"/api/session");
        var newBootstrap=await newStart.Content.ReadFromJsonAsync<JsonElement>();
        var freshToken=newBootstrap.GetProperty("sessionToken").GetString()!;
        var freshCsrf=newBootstrap.GetProperty("csrfToken").GetString()!;
        using var newRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",freshToken,freshCsrf,new{phone=newPhone});
        check(newRequest.IsSuccessStatusCode&&await db.FindByMobileAsync(newPhone,default) is null,"Unverified registration is not counted");
        var newChallenge=(await newRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var newCode=JsonDocument.Parse(transport.Bodies.Last()).RootElement.GetProperty("template").GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString();
        using var newVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",freshToken,freshCsrf,new{challengeId=newChallenge,code=newCode});
        var newToken=(await newVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var newRefresh=await Send(HttpMethod.Get,"/api/session",newToken);
        var newCsrf=(await newRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var pending=await Send(HttpMethod.Get,"/api/profile",newToken))
            check((await pending.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("registrationRequired").GetBoolean(),"New verified user completes name registration");
        using(var missingConsent=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد"}))
            check(missingConsent.StatusCode==HttpStatusCode.BadRequest,"Registration requires consent to active legal version");
        using(var badName=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أب",email="person@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(badName.StatusCode==HttpStatusCode.BadRequest,"Registration rejects name parts with fewer than 3 letters");
        using(var missingEmail=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(missingEmail.StatusCode==HttpStatusCode.BadRequest,"Registration requires email on server");
        foreach(var bad in new[]{"","person","person@example","person..name@example.com","person@-example.com"})
        {
            using var invalidEmail=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",email=bad,acceptedTerms=true,legalVersion="test-doc-v1"});
            check(invalidEmail.StatusCode==HttpStatusCode.BadRequest,"Registration rejects malformed email");
        }
        using(var register=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",email="person@Example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            check(register.IsSuccessStatusCode,"Wallet establishes a canonical profile");
            check((await register.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="person@example.com","Saved and normalized contact email is returned to owner");
        }
        var firstProfile=await db.FindByMobileAsync(newPhone,default);
        using(var repeat=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="علي محمد",email="other@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(repeat.IsSuccessStatusCode,"Registration retry is idempotent");
        using(var ownProfile=await Send(HttpMethod.Get,"/api/profile",newToken))
            check((await ownProfile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="person@example.com","Retry cannot overwrite email");
        using(var otherProfile=await Send(HttpMethod.Get,"/api/profile",authenticated))
            check((await otherProfile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").ValueKind==JsonValueKind.Null,"Other account cannot see contact email");
        var sameProfile=await db.FindByMobileAsync(newPhone,default);
        check(firstProfile is not null&&sameProfile?.UserId==firstProfile.UserId&&sameProfile.DisplayName=="سالم أحمد","Existing identity and name survive registration retry");
        using(var otherCard=await Send(HttpMethod.Post,"/api/wallet/test-cards/remove",newToken,newCsrf,new{id=cardId}))
            check(otherCard.StatusCode==HttpStatusCode.NotFound,"Other account cannot remove owner's card");
        using(var remove=await Send(HttpMethod.Post,"/api/wallet/test-cards/remove",authenticated,renewed,new{id=cardId}))
            check(remove.StatusCode==HttpStatusCode.NoContent,"Owner can delete saved test card");
        // Switch only the test app's options. Production remains opt-in.
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletTestCardsEnabled=true,WalletVaultSandboxEnabled=true,WalletVaultSandboxBridgeKey=Convert.ToBase64String(bridgeKey),WalletOtpProvider="meta",WalletOtpTemplateName="repay_test_otp",DatabaseConnectionString=pg,MetaAccessToken="test-only",MetaPhoneNumberId="test" };
        CryptographicOperations.ZeroMemory(bridgeKey);
        int before=bridgeTransport.Requests.Count;
        using(var anonymousVault=await Send(HttpMethod.Get,"/api/wallet/test-cards",token))
            check(anonymousVault.StatusCode==HttpStatusCode.Unauthorized&&bridgeTransport.Requests.Count==before,"Anonymous session cannot reach vault");
        using(var csrfVault=await Send(HttpMethod.Post,"/api/wallet/test-cards/agent",authenticated,data:new{id=cardId,enabled=true}))
            check(csrfVault.StatusCode==HttpStatusCode.Forbidden&&bridgeTransport.Requests.Count==before,"Vault mutation requires CSRF");
        using(var rawVault=await Send(HttpMethod.Post,"/api/wallet/test-cards",authenticated,renewed,new{fixture="visa",pan="forbidden"}))
            check(rawVault.StatusCode==HttpStatusCode.BadRequest&&bridgeTransport.Requests.Count==before,"Raw card fields cannot reach vault");
        using(var addVault=await Send(HttpMethod.Post,"/api/wallet/test-cards",authenticated,renewed,new{fixture="visa"}))
            check(addVault.StatusCode==HttpStatusCode.NoContent,"Authenticated gateway forwards signed synthetic add");
        check((await db.ReadWalletTestCardsAsync((await db.FindByMobileAsync(phone,default))!.UserId,default)).Count==0,"Vault mode does not write the legacy card store");
        using(var listVault=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
        {
            var result=await listVault.Content.ReadFromJsonAsync<JsonElement>();
            check(listVault.IsSuccessStatusCode&&result.GetProperty("backend").GetString()=="vault"&&result.GetProperty("cards").GetArrayLength()==1,"Authenticated wallet returns only vault metadata");
        }
        using(var preference=await Send(HttpMethod.Post,"/api/wallet/test-cards/agent",authenticated,renewed,new{id=cardId,enabled=true}))
            check(preference.StatusCode==HttpStatusCode.NoContent,"Gateway forwards agent preference only");
        var canonical=Guid.Parse((await db.FindByMobileAsync(phone,default))!.UserId);
        check(bridgeTransport.Requests.All(r=>r.Owner==canonical),"Gateway derives immutable owner from session; no phone sent");
        using(var removeVault=await Send(HttpMethod.Post,"/api/wallet/test-cards/remove",authenticated,renewed,new{id=cardId}))
            check(removeVault.StatusCode==HttpStatusCode.NoContent,"Gateway forwards signed synthetic deletion");
                using(var logout=await Send(HttpMethod.Post,"/api/auth/logout",authenticated,renewed))
            check(logout.StatusCode==HttpStatusCode.NoContent,"Split logout revokes server session");
        using(var revoked=await Send(HttpMethod.Get,"/api/profile",authenticated))
            check(revoked.StatusCode==HttpStatusCode.Unauthorized,"Revoked split session rejected");
        // Paid SMS provider selection uses the same real request, challenge,
        // verified session and database registration flow; transport is mocked.
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletTestCardsEnabled=true,
            WalletOtpProvider="bevatel",WalletBevatelSenderId="RePayTest",WalletBevatelApiKey="test-only-credential",DatabaseConnectionString=pg };
        var metaBefore=transport.Bodies.Count;
        async Task<(string Token,string Csrf)> Bootstrap()
        {
            using var boot=await Send(HttpMethod.Get,"/api/session");
            var b=await boot.Content.ReadFromJsonAsync<JsonElement>();
            return (b.GetProperty("sessionToken").GetString()!,b.GetProperty("csrfToken").GetString()!);
        }
        var returning=await Bootstrap();
        using var existingSms=await Send(HttpMethod.Post,"/api/auth/otp/request",returning.Token,returning.Csrf,new{phone});
        var existingId=(await existingSms.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        check(existingSms.IsSuccessStatusCode&&smsTransport.Messages.Count==1&&transport.Bodies.Count==metaBefore,"Bevatel delivery selected; no WhatsApp fallback");
        var existingBody=smsTransport.Messages[0].GetProperty("body").GetString()!;
        string smsCode=Regex.Match(existingBody,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(existingBody==$"رمز التحقق {smsCode}\nلتسجيل دخول لحسابك في ري باي"&&smsCode.Length==6,"Existing account uses exact Arabic sign-in SMS");
        check(smsTransport.Messages[0].GetProperty("dests")[0].GetString()==phone,"SMS recipient normalized and single destination");
        using(var cooldown=await Send(HttpMethod.Post,"/api/auth/otp/resend",returning.Token,returning.Csrf,new{challengeId=existingId}))
            check(cooldown.IsSuccessStatusCode&&smsTransport.Messages.Count==1,"Immediate SMS resend does not consume another credit");
        using(var verifySms=await Send(HttpMethod.Post,"/api/auth/otp/verify",returning.Token,returning.Csrf,new{challengeId=existingId,code=smsCode}))
            check(verifySms.IsSuccessStatusCode,"Bevatel code verifies through existing RePay OTP store");
        var unknown="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var joining=await Bootstrap();
        using var newSms=await Send(HttpMethod.Post,"/api/auth/otp/request",joining.Token,joining.Csrf,new{phone=unknown});
        var unknownId=(await newSms.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var newBody=smsTransport.Messages[1].GetProperty("body").GetString()!;
        var joinCode=Regex.Match(newBody,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(newSms.IsSuccessStatusCode&&newBody==$"رمز التحقق {joinCode}\nلتسجيل حساب جديد في ري باي"&&joinCode.Length==6,"Unregistered phone uses exact Arabic signup SMS");
        check(await db.FindByMobileAsync(unknown,default) is null,"Unverified SMS registration does not create a registered user");
        using(var joinVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",joining.Token,joining.Csrf,new{challengeId=unknownId,code=joinCode}))
            check(joinVerify.IsSuccessStatusCode,"New account verifies Bevatel code");
        check(smsTransport.ValidEnvelope&&smsTransport.Messages.All(m=>m.GetProperty("src").GetString()=="RePayTest"&&m.GetProperty("secure").GetBoolean()&&m.GetProperty("msgClass").GetString()=="transactional"&&m.GetProperty("maxParts").GetInt32()==1&&m.GetProperty("validity").GetInt32()==5&&m.GetProperty("dests").GetArrayLength()==1),"Bevatel requests pinned HTTPS, bearer, exact secure transactional one-part envelope");
        // A provider error remains generic and never triggers another provider.
        smsTransport.Status=HttpStatusCode.TooManyRequests;
        var refusal=await Bootstrap();
        using var deniedSms=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone="966500000087"});
        check(deniedSms.StatusCode==HttpStatusCode.ServiceUnavailable&&smsTransport.Messages.Count==3&&transport.Bodies.Count==metaBefore,"SMS refusal fails closed; no retry and no Meta message");
        using(var rejectedCooldown=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone="966500000087"}))
            check((int)rejectedCooldown.StatusCode==429&&smsTransport.Messages.Count==3,"Rejected SMS cannot be reported sent during cooldown");
        // Separate Resend email setup alongside Bevatel; SMS stays untouched.
        smsTransport.Status=HttpStatusCode.OK;
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletLegalVersion="test-doc-v1",
            WalletOtpProvider="bevatel",WalletBevatelSenderId="RePayTest",WalletBevatelApiKey="test-only-credential",
            WalletEmailOtpEnabled=true,WalletResendApiKey="test-only-resend-key",DatabaseConnectionString=pg };
        var checker=await Bootstrap();
        using(var knownCheck=await Send(HttpMethod.Post,"/api/auth/check",checker.Token,checker.Csrf,new{email="person@example.com"}))
        {
            var body=await knownCheck.Content.ReadFromJsonAsync<JsonElement>();
            check(knownCheck.IsSuccessStatusCode&&body.GetProperty("registered").GetBoolean()&&!body.GetProperty("available").GetBoolean(),"Check reports registered email");
        }
        using(var freeCheck=await Send(HttpMethod.Post,"/api/auth/check",checker.Token,checker.Csrf,new{email="nobody@example.com",phone="966500000077"}))
        {
            var body=await freeCheck.Content.ReadFromJsonAsync<JsonElement>();
            check(freeCheck.IsSuccessStatusCode&&!body.GetProperty("registered").GetBoolean()&&body.GetProperty("available").GetBoolean(),"Check reports available email and phone");
        }
        var emailLogin=await Bootstrap();
        using var emailRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",emailLogin.Token,emailLogin.Csrf,new{email="person@example.com"});
        var emailId=(await emailRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        check(emailRequest.IsSuccessStatusCode&&mailTransport.Messages.Count==1&&smsTransport.Messages.Count==3,"Email login sends via Resend only, no SMS");
        var emailCode=Regex.Match(mailTransport.Messages[0].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(emailCode.Length==6&&mailTransport.ValidEnvelope,"Resend request pinned HTTPS, bearer, sender and single recipient");
        using(var emailResend=await Send(HttpMethod.Post,"/api/auth/otp/resend",emailLogin.Token,emailLogin.Csrf,new{challengeId=emailId}))
        {
            var body=await emailResend.Content.ReadFromJsonAsync<JsonElement>();
            check(emailResend.IsSuccessStatusCode&&body.GetProperty("challengeId").GetString()==emailId&&mailTransport.Messages.Count==1,"Immediate email resend reuses emailed challenge without another send");
        }
        using(var emailVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",emailLogin.Token,emailLogin.Csrf,new{challengeId=emailId,code=emailCode}))
            check(emailVerify.IsSuccessStatusCode,"Email code verifies through existing OTP store");
        var unknownEmail=await Bootstrap();
        using(var unknownRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",unknownEmail.Token,unknownEmail.Csrf,new{email="nobody@example.com"}))
        {
            var body=await unknownRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(unknownRequest.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="sent"&&mailTransport.Messages.Count==1,"Unknown email gets generic sent response, nothing sent");
        }
        var duplicateSignup=await Bootstrap();
        using(var duplicateRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",duplicateSignup.Token,duplicateSignup.Csrf,new{phone=newPhone,email="fresh@example.com"}))
        {
            var body=await duplicateRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(duplicateRequest.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&mailTransport.Messages.Count==1,"Signup with registered phone returns already_registered, nothing sent");
        }
        var signupPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var emailSignup=await Bootstrap();
        using var signupRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",emailSignup.Token,emailSignup.Csrf,new{phone="+"+signupPhone,email="fresh@example.com"});
        var signupId=(await signupRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var signupCode=Regex.Match(mailTransport.Messages[1].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(signupRequest.IsSuccessStatusCode&&mailTransport.Messages.Count==2&&smsTransport.Messages.Count==3,"Signup code emailed via Resend, no SMS");
        using var signupVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",emailSignup.Token,emailSignup.Csrf,new{challengeId=signupId,code=signupCode});
        var signupToken=(await signupVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var signupRefresh=await Send(HttpMethod.Get,"/api/session",signupToken);
        var signupCsrf=(await signupRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var signupRegister=await Send(HttpMethod.Post,"/api/auth/register",signupToken,signupCsrf,new{fullName="سالم أحمد",email="fresh@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(signupRegister.IsSuccessStatusCode&&(await signupRegister.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="fresh@example.com","Email signup completes registration with contact email");
        using(var takenEmail=await Send(HttpMethod.Post,"/api/profile/email/request",signupToken,signupCsrf,new{email="person@example.com"}))
        {
            var body=await takenEmail.Content.ReadFromJsonAsync<JsonElement>();
            check(takenEmail.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&mailTransport.Messages.Count==2,"Email change to another account's address is rejected, nothing sent");
        }
        using var changeRequest=await Send(HttpMethod.Post,"/api/profile/email/request",signupToken,signupCsrf,new{email="updated@example.com"});
        var changeId=(await changeRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var changeCode=Regex.Match(mailTransport.Messages[2].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(changeRequest.IsSuccessStatusCode&&mailTransport.Messages.Count==3&&smsTransport.Messages.Count==3,"Email update code emailed via Resend only");
        using(var beforeVerify=await Send(HttpMethod.Get,"/api/profile",signupToken))
            check((await beforeVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="fresh@example.com","New email is not saved before verification");
        using(var wrongChange=await Send(HttpMethod.Post,"/api/profile/email/verify",signupToken,signupCsrf,new{challengeId=changeId,code="000000"}))
            check(wrongChange.StatusCode==HttpStatusCode.Unauthorized,"Wrong email-change code is rejected");
        using(var changeVerify=await Send(HttpMethod.Post,"/api/profile/email/verify",signupToken,signupCsrf,new{challengeId=changeId,code=changeCode}))
        {
            var body=await changeVerify.Content.ReadFromJsonAsync<JsonElement>();
            check(changeVerify.IsSuccessStatusCode&&body.GetProperty("profile").GetProperty("email").GetString()=="updated@example.com","Verified email update is saved and returned");
        }
        var phoneOnly=await Bootstrap();
        using(var phoneRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",phoneOnly.Token,phoneOnly.Csrf,new{phone}))
            check(phoneRequest.IsSuccessStatusCode&&smsTransport.Messages.Count==4&&mailTransport.Messages.Count==2,"Phone-only login still uses Bevatel exactly as before");
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletOtpProvider="disabled",DatabaseConnectionString=pg };
        using(var disabledSms=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone="966500000088"}))
            check(disabledSms.StatusCode==HttpStatusCode.ServiceUnavailable&&smsTransport.Messages.Count==3,"Disabled delivery fails closed");
        // Preview is scoped to one configured number and a short window. It
        // neither sends an SMS nor upgrades the anonymous token.
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletOtpProvider="disabled",DatabaseConnectionString=pg,
            WalletPreviewPhone=phone,WalletPreviewUntilUtc=DateTimeOffset.UtcNow.AddHours(2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") };
        var sandbox=await Bootstrap();
        using(var otherPhone=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,sandbox.Csrf,new{phone="966500000099",allowPreview=true}))
            check(otherPhone.StatusCode==HttpStatusCode.ServiceUnavailable,"Preview cannot be requested for any other phone");
        using(var realRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,sandbox.Csrf,new{phone}))
            check(realRequest.StatusCode==HttpStatusCode.ServiceUnavailable,"Normal OTP must never fall back to the sample code");
        using var sample=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,sandbox.Csrf,new{phone,allowPreview=true});
        var sampleResponse=await sample.Content.ReadFromJsonAsync<JsonElement>();
        var sampleId=sampleResponse.GetProperty("challengeId").GetString()!;
        check(sample.IsSuccessStatusCode&&sampleResponse.GetProperty("status").GetString()=="preview_challenge"&&smsTransport.Messages.Count==3,"Allowlisted preview needs no SMS");
        using(var bypass=await Send(HttpMethod.Post,"/api/auth/otp/verify",sandbox.Token,sandbox.Csrf,new{challengeId=sampleId,code="123456"}))
            check(bypass.StatusCode==HttpStatusCode.Unauthorized,"Preview challenge is rejected by real authentication");
        using(var wrong=await Send(HttpMethod.Post,"/api/auth/otp/preview-verify",sandbox.Token,sandbox.Csrf,new{challengeId=sampleId,code="000000"}))
            check(wrong.StatusCode==HttpStatusCode.Unauthorized,"Wrong sample code is rejected");
        using(var cross=await Send(HttpMethod.Post,"/api/auth/otp/preview-verify",refusal.Token,refusal.Csrf,new{challengeId=sampleId,code="123456"}))
            check(cross.StatusCode==HttpStatusCode.Unauthorized,"Sample challenge is bound to the originating browser");
        using(var previewVerified=await Send(HttpMethod.Post,"/api/auth/otp/preview-verify",sandbox.Token,sandbox.Csrf,new{challengeId=sampleId,code="123456"}))
        {
            var response=await previewVerified.Content.ReadFromJsonAsync<JsonElement>();
            check(previewVerified.IsSuccessStatusCode&&response.GetProperty("status").GetString()=="preview_verified"&&!response.TryGetProperty("sessionToken",out _)&&!previewVerified.Headers.Contains("Set-Cookie"),"Preview never returns real authenticated credentials");
        }
        using(var repeat=await Send(HttpMethod.Post,"/api/auth/otp/preview-verify",sandbox.Token,sandbox.Csrf,new{challengeId=sampleId,code="123456"}))
            check(repeat.StatusCode==HttpStatusCode.Unauthorized,"Sample challenge can only be verified once");
        using(var inaccessible=await Send(HttpMethod.Get,"/api/profile",sandbox.Token))
            check(inaccessible.StatusCode==HttpStatusCode.Unauthorized,"Preview cannot read real profile");
        await app.StopAsync();
    }

    private sealed class SmsRecordingHandler : HttpMessageHandler
    {
        public List<JsonElement> Messages {get;}=[];
        public bool ValidEnvelope {get;private set;}=true;
        public HttpStatusCode Status {get;set;}=HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            ValidEnvelope &= request.Method==HttpMethod.Post && request.RequestUri?.AbsoluteUri=="https://sms-api.bevatel.com/msgs/sms"
                && request.Headers.Authorization?.Scheme=="Bearer" && request.Headers.Authorization.Parameter=="test-only-credential";
            var content=await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
            Messages.Add(content);
            return new HttpResponseMessage(Status);
        }
    }
    private sealed class MailRecordingHandler : HttpMessageHandler
    {
        public List<JsonElement> Messages {get;}=[];
        public bool ValidEnvelope {get;private set;}=true;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            ValidEnvelope &= request.Method==HttpMethod.Post && request.RequestUri?.AbsoluteUri=="https://api.resend.com/emails"
                && request.Headers.Authorization?.Scheme=="Bearer" && request.Headers.Authorization.Parameter=="test-only-resend-key";
            var content=await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
            ValidEnvelope &= content.GetProperty("from").GetString()=="RePay <no-reply@repay.sa>"
                && content.GetProperty("to").GetArrayLength()==1;
            Messages.Add(content);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
    private sealed class SwitchableOptions(RePayOptions options) : IOptions<RePayOptions>
    {
        public RePayOptions Value {get;set;}=options;
    }
    private sealed class SandboxRecordingHandler(VaultBridgeVerifier verifier) : HttpMessageHandler
    {
        public List<VaultBridgeRequest> Requests {get;}=[];
        private readonly HashSet<Guid> observedNonces = []; // test double only; actual host uses durable DB claims
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var body=await request.Content!.ReadAsByteArrayAsync(ct);
            string Header(string name)=>request.Headers.GetValues(name).Single();
            if(request.RequestUri?.AbsoluteUri!="https://repay-vault-sandbox-xafzm7.tarout.app"+VaultBridgeProtocol.Path||
               request.Method!=HttpMethod.Post||!verifier.TryAuthenticate(Header(VaultBridgeProtocol.TimestampHeader),Header(VaultBridgeProtocol.NonceHeader),Header(VaultBridgeProtocol.SignatureHeader),body,DateTimeOffset.UtcNow,out var nonce,out _))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            lock(observedNonces)
                if(!observedNonces.Add(nonce)) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var value=JsonSerializer.Deserialize<VaultBridgeRequest>(body,VaultBridgeProtocol.Json)!;
            if(!value.Valid())return new HttpResponseMessage(HttpStatusCode.BadRequest);
            Requests.Add(value);
            if(value.Operation=="list")return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new VaultBridgeList([new VaultBridgeCard(new string('a',32),"Visa","4242",true,false,true)]),options:VaultBridgeProtocol.Json)};
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}

