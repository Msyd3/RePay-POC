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
        builder.Services.AddSingleton(new WalletSubscriptionSearchClient(new HttpClient(new SubscriptionSearchNoNetworkHandler()),wrapped));
        builder.Services.AddCors(o=>o.AddPolicy("wallet-summary",p=>p.WithOrigins(options.WalletOrigins).WithMethods("GET","POST","PATCH","DELETE").WithHeaders("Accept","Authorization","Content-Type","X-CSRF-Token")));
        builder.Services.AddRateLimiter(o=>{
            o.RejectionStatusCode=429; // match production
            o.AddPolicy("wallet-auth",ctx=>WalletSecurity.IpLimit(ctx,120));
            o.AddPolicy("wallet-subscription-search",ctx=>WalletSecurity.IpLimit(ctx,8));
            o.AddPolicy("wallet-otp-send",ctx=>WalletSecurity.IpLimit(ctx,20));
            o.AddPolicy("wallet-otp-verify",ctx=>WalletSecurity.IpLimit(ctx,40));
        });
        await using var app=builder.Build();
        // Each suite phase represents independent synthetic clients. All
        // requests otherwise share loopback and, as scenarios grow, hit the
        // real per-IP OTP quota before reaching the business assertion.
        // This assignment is confined to this in-process test host; no
        // request header or production code can select it.
        var syntheticPeer=IPAddress.Parse("192.0.2.10");
        app.Use(async (ctx,next)=>{
            ctx.Connection.RemoteIpAddress=syntheticPeer;
            await next();
        });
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
        var subscriptionDraft=new {serviceId="netflix",name="Netflix",amountMinor=3500,currency="SAR",interval="monthly",
            startedDate="2027-01-01",nextPaymentDate="2027-01-07",trialEndDate=(string?)null};
        using(var anonymousSubscriptions=await Send(HttpMethod.Get,"/api/subscriptions",token))
            check(anonymousSubscriptions.StatusCode==HttpStatusCode.Unauthorized,"Anonymous subscription list blocked");
        using(var noSubscriptionCsrf=await Send(HttpMethod.Post,"/api/subscriptions",authenticated,data:subscriptionDraft))
            check(noSubscriptionCsrf.StatusCode==HttpStatusCode.Forbidden,"Subscription mutation requires CSRF");
        using var addSubscription=await Send(HttpMethod.Post,"/api/subscriptions",authenticated,renewed,subscriptionDraft);
        var savedSubscription=(await addSubscription.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        var subscriptionId=savedSubscription.GetProperty("id").GetString()!;
        check(addSubscription.StatusCode==HttpStatusCode.Created&&!savedSubscription.GetProperty("agentAuthorized").GetBoolean()&&!savedSubscription.TryGetProperty("userId",out _),"Verified owner adds subscription; no agent grant or owner identifier returned");
        using(var subscriptionList=await Send(HttpMethod.Get,"/api/subscriptions",authenticated))
            check((await subscriptionList.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscriptions").EnumerateArray().Any(x=>x.GetProperty("id").GetString()==subscriptionId),"Subscription belongs to authenticated owner");
        using(var changeSubscription=await Send(HttpMethod.Patch,"/api/subscriptions/"+subscriptionId,authenticated,renewed,new{serviceId="netflix",name="Netflix",amountMinor=1299,currency="USD",interval="monthly",startedDate="2027-01-01",nextPaymentDate="2027-01-07",trialEndDate=(string?)null}))
            check(changeSubscription.IsSuccessStatusCode&&(await changeSubscription.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("currency").GetString()=="USD","Owner can edit subscription and currency");
        using(var searchUnavailable=await Send(HttpMethod.Post,"/api/subscriptions/search",authenticated,renewed,new{query="Adobe"}))
            check(searchUnavailable.IsSuccessStatusCode&&!(await searchUnavailable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("available").GetBoolean(),"Unconfigured company search explicitly unavailable, manual entry still works");
        using(var invalidSearch=await Send(HttpMethod.Post,"/api/subscriptions/search",authenticated,renewed,new{query="person@example.com"}))
            check(invalidSearch.StatusCode==HttpStatusCode.BadRequest,"Company search rejects email address");
        using(var removeSubscription=await Send(HttpMethod.Delete,"/api/subscriptions/"+subscriptionId,authenticated,renewed))
            check(removeSubscription.IsSuccessStatusCode&&(await removeSubscription.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deleted").GetBoolean(),"Owner deletes local subscription record");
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
            check(all[0].GetProperty("nickname").ValueKind==JsonValueKind.Null,"Legacy fixture has no custom name by default");
        }
        using(var noNameCsrf=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+cardId+"/name",authenticated,data:new{nickname="Travel"}))
            check(noNameCsrf.StatusCode==HttpStatusCode.Forbidden,"Card nickname mutation needs CSRF");
        using(var unsafeName=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+cardId+"/name",authenticated,renewed,new{nickname="Card 4242 4242 4242 4242"}))
            check(unsafeName.StatusCode==HttpStatusCode.BadRequest,"PAN-like nickname denied");
        using(var missingName=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+cardId+"/name",authenticated,renewed,new{}))
            check(missingName.StatusCode==HttpStatusCode.BadRequest,"Missing nickname member cannot silently clear name");
        using(var rename=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+cardId+"/name",authenticated,renewed,new{nickname="  بطاقة   السفر  "}))
            check(rename.IsSuccessStatusCode&&(await rename.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nickname").GetString()=="بطاقة السفر","Owner renames legacy fixture");
        using(var named=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
            check((await named.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards")[0].GetProperty("nickname").GetString()=="بطاقة السفر","Legacy list returns persisted nickname");
        var newPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        using var newStart=await Send(HttpMethod.Get,"/api/session");
        var newBootstrap=await newStart.Content.ReadFromJsonAsync<JsonElement>();
        var freshToken=newBootstrap.GetProperty("sessionToken").GetString()!;
        var freshCsrf=newBootstrap.GetProperty("csrfToken").GetString()!;
        // Phone-only login for an unknown number sends nothing and creates
        // nothing, on every provider: email signup creates accounts now.
        var metaBodiesBefore=transport.Bodies.Count;
        using(var unknownPhone=await Send(HttpMethod.Post,"/api/auth/otp/request",freshToken,freshCsrf,new{phone=newPhone}))
        {
            var body=await unknownPhone.Content.ReadFromJsonAsync<JsonElement>();
            check(unknownPhone.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="not_registered"&&body.GetProperty("field").GetString()=="phone"&&transport.Bodies.Count==metaBodiesBefore&&await db.FindByMobileAsync(newPhone,default) is null&&!await db.HasWalletIdentityAsync(newPhone,default),"Unknown phone login returns not_registered, sends NO code, creates no identity");
        }
        // Email-first signup with a required typed phone: the code proves
        // the email only; the phone stays unclaimed until SMS linking.
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletLegalVersion="test-doc-v1",WalletSplitFrontendEnabled=true,WalletTestCardsEnabled=true,WalletOtpProvider="meta",WalletOtpTemplateName="repay_test_otp",WalletEmailOtpEnabled=true,WalletResendApiKey="test-only-resend-key",DatabaseConnectionString=pg,MetaAccessToken="test-only",MetaPhoneNumberId="test" };
        // Synthetic PostgreSQL migration fixture: contact plus a stale
        // auto-promoted verified row, neither can authorize email login.
        var historicalId=Guid.NewGuid().ToString("D");
        var historicalPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var historicalEmail="historical-"+Guid.NewGuid().ToString("N")+"@example.com";
        await using(var legacyDb=new Npgsql.NpgsqlConnection(pg))
        {
            await legacyDb.OpenAsync();
            await using var legacyCmd=legacyDb.CreateCommand();
            legacyCmd.CommandText="INSERT INTO repay_user_identities(user_id,phone,created_at) VALUES(@id,@phone,@at); INSERT INTO repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@id,@email,@at,@email); INSERT INTO repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@id,@email,@at,NULL);";
            legacyCmd.Parameters.AddWithValue("id",historicalId);legacyCmd.Parameters.AddWithValue("phone",historicalPhone);
            legacyCmd.Parameters.AddWithValue("email",historicalEmail);legacyCmd.Parameters.AddWithValue("at",DateTimeOffset.UtcNow.ToString("O"));
            await legacyCmd.ExecuteNonQueryAsync();
        }
        await db.InitializeWalletAsync();
        using(var blockedHistorical=await Send(HttpMethod.Post,"/api/auth/otp/request",freshToken,freshCsrf,new{email=historicalEmail}))
        {
            var body=await blockedHistorical.Content.ReadFromJsonAsync<JsonElement>();
            check(blockedHistorical.StatusCode==HttpStatusCode.Forbidden&&body.GetProperty("status").GetString()=="email_reverification_required"&&mailTransport.Messages.Count==0&&!body.TryGetProperty("userId",out _)&&!body.TryGetProperty("challengeId",out _),"Historical email login requires independent recovery; no OTP, identity, or challenge disclosed");
        }
        using(var blockedHistoricalSignup=await Send(HttpMethod.Post,"/api/auth/otp/request",freshToken,freshCsrf,new{email=historicalEmail,signup=true,phone=newPhone}))
        {
            var body=await blockedHistoricalSignup.Content.ReadFromJsonAsync<JsonElement>();
            check(body.GetProperty("status").GetString()=="already_registered"&&mailTransport.Messages.Count==0,"Historical email is reserved from duplicate signup");
        }
        using var newRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",freshToken,freshCsrf,new{email="Person@Example.com",signup=true,phone=newPhone});
        var newRequestBody=await newRequest.Content.ReadFromJsonAsync<JsonElement>();
        check(newRequest.IsSuccessStatusCode&&newRequestBody.GetProperty("status").GetString()=="sent"&&newRequestBody.GetProperty("phoneVerificationRequired").GetBoolean()&&mailTransport.Messages.Count==1&&transport.Bodies.Count==metaBodiesBefore,"Email signup with typed phone emails code and flags phone verification required");
        check(!await db.HasWalletIdentityAsync(newPhone,default)&&!await db.HasLinkedWalletPhoneAsync(newPhone,default),"Typed signup phone is not claimed or loginable");
        var newChallenge=newRequestBody.GetProperty("challengeId").GetString();
        var newCode=Regex.Match(mailTransport.Messages[0].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        using var newVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",freshToken,freshCsrf,new{challengeId=newChallenge,code=newCode});
        var newToken=(await newVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var newRefresh=await Send(HttpMethod.Get,"/api/session",newToken);
        var newCsrf=(await newRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var pending=await Send(HttpMethod.Get,"/api/profile",newToken))
        {
            var profile=await pending.Content.ReadFromJsonAsync<JsonElement>();
            check(profile.GetProperty("registrationRequired").GetBoolean()&&profile.GetProperty("email").GetString()=="person@example.com"&&profile.GetProperty("pendingPhone").GetString()=="+"+newPhone&&!profile.GetProperty("phoneVerified").GetBoolean()&&profile.GetProperty("avatar").GetProperty("id").GetString()!.StartsWith("remoji-"),"New email-verified user completes registration; typed phone saved pending, memoji assigned");
        }
        using(var missingConsent=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد"}))
            check(missingConsent.StatusCode==HttpStatusCode.BadRequest,"Registration requires consent to active legal version");
        using(var badName=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أب",email="person@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(badName.StatusCode==HttpStatusCode.BadRequest,"Registration rejects name parts with fewer than 3 letters");
        using(var mismatch=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",email="other@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            var body=await mismatch.Content.ReadFromJsonAsync<JsonElement>();
            check(mismatch.StatusCode==HttpStatusCode.BadRequest&&body.GetProperty("status").GetString()=="email_mismatch"&&body.GetProperty("field").GetString()=="email","Registration email different from the proven email is email_mismatch");
        }
        foreach(var bad in new[]{"person","person@example","person..name@example.com","person@-example.com"})
        {
            using var invalidEmail=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",email=bad,acceptedTerms=true,legalVersion="test-doc-v1"});
            check(invalidEmail.StatusCode==HttpStatusCode.BadRequest,"Registration rejects malformed email");
        }
        // No client email at all: the server uses the OTP-proven address.
        using(var register=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="سالم أحمد",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            check(register.IsSuccessStatusCode,"Wallet establishes a canonical profile from the proven email");
            var profile=await register.Content.ReadFromJsonAsync<JsonElement>();
            check(profile.GetProperty("email").GetString()=="person@example.com"&&profile.GetProperty("pendingPhone").GetString()=="+"+newPhone&&!profile.GetProperty("phoneVerified").GetBoolean(),"Canonical verified email returned; unverified phone stays pending");
        }
        var firstAccount=await db.FindWalletAccountByEmailAsync("person@example.com",default);
        using(var repeatMismatch=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="علي محمد",email="other@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            var body=await repeatMismatch.Content.ReadFromJsonAsync<JsonElement>();
            check(repeatMismatch.StatusCode==HttpStatusCode.BadRequest&&body.GetProperty("status").GetString()=="email_mismatch","Registration retry with another email is email_mismatch");
        }
        using(var repeat=await Send(HttpMethod.Post,"/api/auth/register",newToken,newCsrf,new{fullName="علي محمد",email="person@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
            check(repeat.IsSuccessStatusCode,"Registration retry with own email is idempotent");
        using(var ownProfile=await Send(HttpMethod.Get,"/api/profile",newToken))
        {
            var profile=await ownProfile.Content.ReadFromJsonAsync<JsonElement>();
            check(profile.GetProperty("email").GetString()=="person@example.com"&&profile.GetProperty("fullName").GetString()=="سالم أحمد","Retry cannot overwrite email or name");
        }
        using(var otherProfile=await Send(HttpMethod.Get,"/api/profile",authenticated))
            check((await otherProfile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").ValueKind==JsonValueKind.Null,"Other account cannot see contact email");
        var sameAccount=await db.FindWalletAccountByEmailAsync("person@example.com",default);
        check(firstAccount is not null&&sameAccount?.UserId==firstAccount.Value.UserId,"Existing identity survives registration retry");
        // Phone linking over the Meta template path: non-Saudi is rejected
        // without storing a number or sending a code; another account's phone is taken,
        // wrong code links nothing.
        using(var nonSaudi=await Send(HttpMethod.Post,"/api/profile/phone/request",newToken,newCsrf,new{phone="+442071234567"}))
        {
            var body=await nonSaudi.Content.ReadFromJsonAsync<JsonElement>();
            check(nonSaudi.StatusCode==HttpStatusCode.BadRequest&&body.GetProperty("status").GetString()=="invalid_format"&&body.GetProperty("field").GetString()=="phone"&&transport.Bodies.Count==metaBodiesBefore,"Non-Saudi phone rejected, no code sent");
            check(await db.FindPendingWalletPhoneOwnerAsync("442071234567",default) is null,"No non-Saudi pending phone stored");
        }
        using(var takenPhone=await Send(HttpMethod.Post,"/api/profile/phone/request",newToken,newCsrf,new{phone}))
        {
            var body=await takenPhone.Content.ReadFromJsonAsync<JsonElement>();
            check(takenPhone.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&body.GetProperty("field").GetString()=="phone","Linking another account's phone returns already_registered/phone");
        }
        using var linkRequest=await Send(HttpMethod.Post,"/api/profile/phone/request",newToken,newCsrf,new{phone=newPhone});
        check(linkRequest.IsSuccessStatusCode&&transport.Bodies.Count==metaBodiesBefore+1,"Phone link code sent for typed signup phone");
        var linkChallenge=(await linkRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
        var linkCode=JsonDocument.Parse(transport.Bodies.Last()).RootElement.GetProperty("template").GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString();
        using(var wrongLink=await Send(HttpMethod.Post,"/api/profile/phone/verify",newToken,newCsrf,new{challengeId=linkChallenge,code="000000"}))
        {
            var body=await wrongLink.Content.ReadFromJsonAsync<JsonElement>();
            check(wrongLink.StatusCode==HttpStatusCode.Unauthorized&&body.GetProperty("status").GetString()=="invalid_code"&&!await db.HasLinkedWalletPhoneAsync(newPhone,default),"Wrong phone-link code is invalid_code and links nothing");
        }
        using(var linkVerify=await Send(HttpMethod.Post,"/api/profile/phone/verify",newToken,newCsrf,new{challengeId=linkChallenge,code=linkCode}))
        {
            var body=await linkVerify.Content.ReadFromJsonAsync<JsonElement>();
            check(linkVerify.IsSuccessStatusCode&&body.GetProperty("profile").GetProperty("phone").GetString()==ConversationLifecycle.MaskPhone(newPhone),"Verified phone link shows masked phone on profile");
        }
        check(await db.HasLinkedWalletPhoneAsync(newPhone,default)&&await db.FindWalletPhoneOwnerAsync(newPhone,default)==firstAccount!.Value.UserId,"Linked phone belongs to the email-first account");
        using(var relink=await Send(HttpMethod.Post,"/api/profile/phone/request",newToken,newCsrf,new{phone=newPhone}))
        {
            var body=await relink.Content.ReadFromJsonAsync<JsonElement>();
            check(relink.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_linked","Re-linking own phone reports already_linked");
        }
        using(var otherName=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+cardId+"/name",newToken,newCsrf,new{nickname="Other"}))
            check(otherName.StatusCode==HttpStatusCode.NotFound,"Other account cannot rename legacy card");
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
        string vaultCardId;
        using(var listVault=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
        {
            var result=await listVault.Content.ReadFromJsonAsync<JsonElement>();
            check(listVault.IsSuccessStatusCode&&result.GetProperty("backend").GetString()=="vault"&&result.GetProperty("cards").GetArrayLength()==1,"Authenticated wallet returns only vault metadata");
            vaultCardId=result.GetProperty("cards")[0].GetProperty("id").GetString()!;
            check(result.GetProperty("cards")[0].GetProperty("nickname").ValueKind==JsonValueKind.Null,"Vault fixture default label is not a fake name");
        }
        using(var vaultName=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+vaultCardId+"/name",authenticated,renewed,new{nickname="Travel card"}))
            check(vaultName.IsSuccessStatusCode&&(await vaultName.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nickname").GetString()=="Travel card","Gateway persists vault nickname without sending it to bridge");
        using(var namedVault=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
            check((await namedVault.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards")[0].GetProperty("nickname").GetString()=="Travel card","Vault list merges owner-scoped gateway nickname and masked digits");
        using(var preference=await Send(HttpMethod.Post,"/api/wallet/test-cards/agent",authenticated,renewed,new{id=vaultCardId,enabled=true}))
            check(preference.StatusCode==HttpStatusCode.NoContent,"Gateway forwards agent preference only");
        var canonical=Guid.Parse((await db.FindByMobileAsync(phone,default))!.UserId);
        check(bridgeTransport.Requests.All(r=>r.Owner==canonical),"Gateway derives immutable owner from session; no phone or nickname sent");
        using(var foreignVaultName=await Send(HttpMethod.Patch,"/api/wallet/test-cards/"+vaultCardId+"/name",newToken,newCsrf,new{nickname="Foreign"}))
            check(foreignVaultName.StatusCode==HttpStatusCode.NotFound,"Other account cannot rename vault card");
        using(var removeVault=await Send(HttpMethod.Post,"/api/wallet/test-cards/remove",authenticated,renewed,new{id=vaultCardId}))
            check(removeVault.StatusCode==HttpStatusCode.NoContent,"Gateway forwards signed synthetic deletion");
        check(!(await db.ReadVaultTestCardNicknamesAsync(canonical.ToString(),default)).ContainsKey(vaultCardId),"Vault nickname removed after confirmed deletion");
        using(var vanished=await Send(HttpMethod.Get,"/api/wallet/test-cards",authenticated))
            check((await vanished.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards").GetArrayLength()==0,"Removed vault fixture cannot reappear with old name");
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
        using(var newSms=await Send(HttpMethod.Post,"/api/auth/otp/request",joining.Token,joining.Csrf,new{phone=unknown}))
        {
            var body=await newSms.Content.ReadFromJsonAsync<JsonElement>();
            check(newSms.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="not_registered"&&body.GetProperty("field").GetString()=="phone"&&smsTransport.Messages.Count==1,"Login with unregistered phone returns not_registered and sends NO code");
        }
        check(await db.FindByMobileAsync(unknown,default) is null&&!await db.HasWalletIdentityAsync(unknown,default),"Unregistered login creates no account or identity");
        check(smsTransport.ValidEnvelope&&smsTransport.Messages.All(m=>m.GetProperty("src").GetString()=="RePayTest"&&m.GetProperty("secure").GetBoolean()&&m.GetProperty("msgClass").GetString()=="transactional"&&m.GetProperty("maxParts").GetInt32()==1&&m.GetProperty("validity").GetInt32()==5&&m.GetProperty("dests").GetArrayLength()==1),"Bevatel requests pinned HTTPS, bearer, exact secure transactional one-part envelope");
        // A provider error remains generic and never triggers another provider.
        smsTransport.Status=HttpStatusCode.TooManyRequests;
        var refusal=await Bootstrap();
        using var deniedSms=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone});
        check(deniedSms.StatusCode==HttpStatusCode.ServiceUnavailable&&smsTransport.Messages.Count==2&&transport.Bodies.Count==metaBefore,"SMS refusal fails closed; no retry and no Meta message");
        using(var rejectedCooldown=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone}))
        {
            var body=await rejectedCooldown.Content.ReadFromJsonAsync<JsonElement>();
            check((int)rejectedCooldown.StatusCode==429&&body.GetProperty("status").GetString()=="cooldown"&&body.GetProperty("retryAfterSeconds").GetInt32()>0&&smsTransport.Messages.Count==2,"Rejected SMS reports exact cooldown with wait seconds, nothing resent");
        }
        // Separate Resend email setup alongside Bevatel; SMS stays untouched.
        // A new simulated client address preserves the actual 20/min limit
        // instead of weakening it for the increasingly long test suite.
        syntheticPeer=IPAddress.Parse("192.0.2.11");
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
        check(emailRequest.IsSuccessStatusCode&&mailTransport.Messages.Count==2&&smsTransport.Messages.Count==2,"Email login sends via Resend only, no SMS");
        var emailCode=Regex.Match(mailTransport.Messages[1].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(emailCode.Length==6&&mailTransport.ValidEnvelope,"Resend request pinned HTTPS, bearer, sender and single recipient");
        var emailHtml=mailTransport.Messages[1].GetProperty("html").GetString()!;
        check(emailHtml.Contains("dir=\"rtl\"")&&emailHtml.Contains(emailCode)&&!emailHtml.Contains("#008cff")&&emailHtml.Contains("#000000")&&emailHtml.Contains("repay-logo.png")&&emailHtml.Contains("لا تشارك")&&!emailHtml.Contains("hi@repay.sa")&&emailHtml.Contains("repay.sa"),"Resend email uses the Arabic RTL RePay template with validity and do-not-share warning");
        check(emailHtml.Contains("width=\"48\" height=\"48\"")&&emailHtml.Contains("dir=\"rtl\" align=\"right\"")&&emailHtml.Contains("dir=\"ltr\" align=\"right\""),"Arabic email has a 48px logo and right-aligned RTL text and LTR code");
        check(Regex.Matches(emailHtml,$@">{Regex.Escape(emailCode)}<").Count==1&&mailTransport.Messages[1].GetProperty("text").GetString()!.StartsWith($"رمز التحقق {emailCode}\n",StringComparison.Ordinal),"Email contains one contiguous verification code near the top of both alternatives");
        check(!mailTransport.Messages[1].GetProperty("subject").GetString()!.Contains(emailCode),"Email subject does not expose the code");
        using(var emailResend=await Send(HttpMethod.Post,"/api/auth/otp/resend",emailLogin.Token,emailLogin.Csrf,new{challengeId=emailId}))
        {
            var body=await emailResend.Content.ReadFromJsonAsync<JsonElement>();
            check(emailResend.IsSuccessStatusCode&&body.GetProperty("challengeId").GetString()==emailId&&mailTransport.Messages.Count==2,"Immediate email resend reuses emailed challenge without another send");
        }
        using(var wrongEmail=await Send(HttpMethod.Post,"/api/auth/otp/verify",emailLogin.Token,emailLogin.Csrf,new{challengeId=emailId,code="000000"}))
        {
            var body=await wrongEmail.Content.ReadFromJsonAsync<JsonElement>();
            check(wrongEmail.StatusCode==HttpStatusCode.Unauthorized&&body.GetProperty("status").GetString()=="invalid_code","Wrong code reports invalid_code exactly");
        }
        using(var emailVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",emailLogin.Token,emailLogin.Csrf,new{challengeId=emailId,code=emailCode}))
            check(emailVerify.IsSuccessStatusCode,"Email code verifies through existing OTP store");
        var unknownEmail=await Bootstrap();
        using(var unknownRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",unknownEmail.Token,unknownEmail.Csrf,new{email="nobody@example.com"}))
        {
            var body=await unknownRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(unknownRequest.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="not_registered"&&body.GetProperty("field").GetString()=="email"&&mailTransport.Messages.Count==2,"Login with unregistered email returns not_registered and sends NO code");
        }
        var duplicateSignup=await Bootstrap();
        using(var duplicateRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",duplicateSignup.Token,duplicateSignup.Csrf,new{phone=newPhone,email="fresh@example.com"}))
        {
            var body=await duplicateRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(duplicateRequest.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&body.GetProperty("field").GetString()=="phone"&&mailTransport.Messages.Count==2,"Signup with registered phone returns already_registered/phone, nothing sent");
        }
        var signupPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var emailSignup=await Bootstrap();
        using var signupRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",emailSignup.Token,emailSignup.Csrf,new{phone="+"+signupPhone,email="fresh@example.com"});
        var signupBody=await signupRequest.Content.ReadFromJsonAsync<JsonElement>();
        var signupId=signupBody.GetProperty("challengeId").GetString();
        var signupCode=Regex.Match(mailTransport.Messages[2].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(signupRequest.IsSuccessStatusCode&&signupBody.GetProperty("phoneVerificationRequired").GetBoolean()&&mailTransport.Messages.Count==3&&smsTransport.Messages.Count==2,"Legacy phone+email signup code emailed via Resend, no SMS, phone verification flagged");
        using var signupVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",emailSignup.Token,emailSignup.Csrf,new{challengeId=signupId,code=signupCode});
        var signupToken=(await signupVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var signupRefresh=await Send(HttpMethod.Get,"/api/session",signupToken);
        var signupCsrf=(await signupRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var signupRegister=await Send(HttpMethod.Post,"/api/auth/register",signupToken,signupCsrf,new{fullName="سالم أحمد",email="fresh@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            var profile=await signupRegister.Content.ReadFromJsonAsync<JsonElement>();
            check(signupRegister.IsSuccessStatusCode&&profile.GetProperty("email").GetString()=="fresh@example.com"&&profile.GetProperty("emailVerified").GetBoolean()&&profile.GetProperty("pendingPhone").GetString()=="+"+signupPhone,"Email signup completes registration; email verified, typed phone pending");
        }
        using(var takenEmail=await Send(HttpMethod.Post,"/api/profile/email/request",signupToken,signupCsrf,new{email="person@example.com"}))
        {
            var body=await takenEmail.Content.ReadFromJsonAsync<JsonElement>();
            check(takenEmail.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&mailTransport.Messages.Count==3,"Email change to another account's address is rejected, nothing sent");
        }
        using(var changeRequest=await Send(HttpMethod.Post,"/api/profile/email/request",signupToken,signupCsrf,new{email="updated@example.com"}))
        {
            var body=await changeRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(changeRequest.StatusCode==HttpStatusCode.Forbidden&&body.GetProperty("status").GetString()=="email_verified"&&mailTransport.Messages.Count==3,"Verified signup email is immutable, nothing sent");
        }
        using(var expiredResend=await Send(HttpMethod.Post,"/api/auth/otp/resend",signupToken,signupCsrf,new{challengeId=ConversationStore.NewWalletToken()}))
        {
            check((int)expiredResend.StatusCode==410,$"Resend of dead challenge returns 410, got {(int)expiredResend.StatusCode}");
            var body=await expiredResend.Content.ReadFromJsonAsync<JsonElement>();
            check(body.GetProperty("status").GetString()=="expired","Resend of dead challenge reports expired exactly");
        }
        // Pending-only numbers must activate from the already authenticated
        // email account, never assign an account to a caller by SMS alone.
        var pendingLogin=await Bootstrap();
        using(var pendingRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",pendingLogin.Token,pendingLogin.Csrf,new{phone=signupPhone}))
        {
            var body=await pendingRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(pendingRequest.StatusCode==HttpStatusCode.Forbidden&&body.GetProperty("status").GetString()=="phone_verification_required"&&smsTransport.Messages.Count==2&&mailTransport.Messages.Count==3&&!body.TryGetProperty("challengeId",out _),"Pending-only signup phone cannot request login OTP");
        }
        var pendingId=ConversationStore.NewWalletToken();
        const string pendingCode="123456";
        check(await db.CreateWalletChallengeAsync(pendingId,signupPhone,pendingLogin.Token,pendingCode,DateTimeOffset.UtcNow,default,limitPaidSms:true),"Synthetic previously issued pending login OTP");
        check(await db.MarkWalletSmsAcceptedAsync(pendingId,pendingLogin.Token,default),"Synthetic pending login acceptance");
        using(var deniedResend=await Send(HttpMethod.Post,"/api/auth/otp/resend",pendingLogin.Token,pendingLogin.Csrf,new{challengeId=pendingId}))
            check(deniedResend.StatusCode==HttpStatusCode.Forbidden&&smsTransport.Messages.Count==2,"Old pending login challenge cannot be resent");
        using(var pendingVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",pendingLogin.Token,pendingLogin.Csrf,new{challengeId=pendingId,code=pendingCode}))
        {
            var body=await pendingVerify.Content.ReadFromJsonAsync<JsonElement>();
            check(pendingVerify.StatusCode==HttpStatusCode.Forbidden&&body.GetProperty("status").GetString()=="phone_verification_required"&&!body.TryGetProperty("sessionToken",out _)&&!await db.HasLinkedWalletPhoneAsync(signupPhone,default),"Correct stale pending-only code cannot mint a session or link account");
        }
        using(var unproved=await Send(HttpMethod.Get,"/api/profile",pendingLogin.Token))
            check(unproved.StatusCode==HttpStatusCode.Unauthorized,"Pending caller cannot access original account profile");
        using var activationRequest=await Send(HttpMethod.Post,"/api/profile/phone/request",signupToken,signupCsrf,new{phone=signupPhone});
        var activation=await activationRequest.Content.ReadFromJsonAsync<JsonElement>();
        check(activationRequest.IsSuccessStatusCode&&activation.GetProperty("status").GetString()=="sent"&&smsTransport.Messages.Count==3&&mailTransport.Messages.Count==3,"Authenticated verified-email owner requests Profile phone activation");
        var activationId=activation.GetProperty("challengeId").GetString();
        var activationCode=Regex.Match(smsTransport.Messages[2].GetProperty("body").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        check(smsTransport.Messages[2].GetProperty("dests")[0].GetString()==signupPhone&&activationCode.Length==6,"Activation SMS addressed to Saudi fixture");
        using(var activationVerify=await Send(HttpMethod.Post,"/api/profile/phone/verify",signupToken,signupCsrf,new{challengeId=activationId,code=activationCode}))
        {
            var body=await activationVerify.Content.ReadFromJsonAsync<JsonElement>();
            var profile=body.GetProperty("profile");
            check(activationVerify.IsSuccessStatusCode&&profile.GetProperty("email").GetString()=="fresh@example.com"&&profile.GetProperty("phone").GetString()==ConversationLifecycle.MaskPhone(signupPhone)&&await db.HasLinkedWalletPhoneAsync(signupPhone,default),"Authenticated activation OTP links phone to original verified email account");
        }
        using(var phoneChange=await Send(HttpMethod.Post,"/api/profile/phone/request",signupToken,signupCsrf,new{phone="9665"+Random.Shared.Next(10000000,99999999).ToString()}))
        {
            var body=await phoneChange.Content.ReadFromJsonAsync<JsonElement>();
            check(phoneChange.StatusCode==HttpStatusCode.Forbidden&&body.GetProperty("status").GetString()=="phone_verified"&&smsTransport.Messages.Count==3,"Verified phone is immutable, nothing sent");
        }
        var phoneOnly=await Bootstrap();
        using(var phoneRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",phoneOnly.Token,phoneOnly.Csrf,new{phone=signupPhone}))
        {
            check(phoneRequest.IsSuccessStatusCode&&smsTransport.Messages.Count==4&&mailTransport.Messages.Count==3,"Phone-only login for linked number uses Bevatel exactly as before");
            var linkedChallenge=(await phoneRequest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();
            var linkedCode=Regex.Match(smsTransport.Messages[3].GetProperty("body").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
            using var linkedVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",phoneOnly.Token,phoneOnly.Csrf,new{challengeId=linkedChallenge,code=linkedCode});
            var linkedToken=(await linkedVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
            using var linkedProfile=await Send(HttpMethod.Get,"/api/profile",linkedToken);
            check(linkedProfile.IsSuccessStatusCode&&(await linkedProfile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="fresh@example.com","Established linked phone authenticates original verified email account");
        }
        // New signup omits the phone entirely.
        var onlySignup=await Bootstrap();
        using var onlyRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",onlySignup.Token,onlySignup.Csrf,new{email="only@example.com",signup=true});
        var onlyBody=await onlyRequest.Content.ReadFromJsonAsync<JsonElement>();
        check(onlyRequest.IsSuccessStatusCode&&onlyBody.GetProperty("status").GetString()=="sent"&&!onlyBody.GetProperty("phoneVerificationRequired").GetBoolean()&&mailTransport.Messages.Count==4&&smsTransport.Messages.Count==4,"Email-only signup sends just the email challenge");
        var onlyCode=Regex.Match(mailTransport.Messages[3].GetProperty("text").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        using var onlyVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",onlySignup.Token,onlySignup.Csrf,new{challengeId=onlyBody.GetProperty("challengeId").GetString(),code=onlyCode});
        var onlyToken=(await onlyVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var onlyRefresh=await Send(HttpMethod.Get,"/api/session",onlyToken);
        var onlyCsrf=(await onlyRefresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        using(var onlyRegister=await Send(HttpMethod.Post,"/api/auth/register",onlyToken,onlyCsrf,new{fullName="سالم أحمد",email="only@example.com",acceptedTerms=true,legalVersion="test-doc-v1"}))
        {
            var profile=await onlyRegister.Content.ReadFromJsonAsync<JsonElement>();
            check(onlyRegister.IsSuccessStatusCode&&profile.GetProperty("email").GetString()=="only@example.com"&&profile.GetProperty("phone").ValueKind==JsonValueKind.Null&&!profile.GetProperty("phoneVerified").GetBoolean()&&profile.GetProperty("pendingPhone").ValueKind==JsonValueKind.Null,"Email-only signup has no pending or verified phone");
        }
        var knownSignup=await Bootstrap();
        using(var knownRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",knownSignup.Token,knownSignup.Csrf,new{email="only@example.com",signup=true,phone="+966500000078"}))
        {
            var body=await knownRequest.Content.ReadFromJsonAsync<JsonElement>();
            check(knownRequest.IsSuccessStatusCode&&body.GetProperty("status").GetString()=="already_registered"&&body.GetProperty("field").GetString()=="email"&&mailTransport.Messages.Count==4,"Signup with registered email returns already_registered/email, nothing sent");
        }
        syntheticPeer=IPAddress.Parse("192.0.2.13");
        var onlyPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        using var newLink=await Send(HttpMethod.Post,"/api/profile/phone/request",onlyToken,onlyCsrf,new{phone="+"+onlyPhone});
        var newLinkBody=await newLink.Content.ReadFromJsonAsync<JsonElement>();
        check(newLink.IsSuccessStatusCode&&newLinkBody.GetProperty("status").GetString()=="sent"&&smsTransport.Messages.Count==5,"New email-only account can request Saudi phone link from Profile");
        var newLinkCode=Regex.Match(smsTransport.Messages[4].GetProperty("body").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        using var newLinkVerify=await Send(HttpMethod.Post,"/api/profile/phone/verify",onlyToken,onlyCsrf,new{challengeId=newLinkBody.GetProperty("challengeId").GetString(),code=newLinkCode});
        var newLinkProfile=(await newLinkVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("profile");
        check(newLinkVerify.IsSuccessStatusCode&&newLinkProfile.GetProperty("phoneVerified").GetBoolean()&&newLinkProfile.GetProperty("email").GetString()=="only@example.com","Profile OTP verifies Saudi phone on new account");
        var newLogin=await Bootstrap();
        using var newLoginRequest=await Send(HttpMethod.Post,"/api/auth/otp/request",newLogin.Token,newLogin.Csrf,new{phone=onlyPhone});
        var newLoginBody=await newLoginRequest.Content.ReadFromJsonAsync<JsonElement>();
        check(newLoginRequest.IsSuccessStatusCode&&smsTransport.Messages.Count==6,"Verified phone can now request login OTP");
        var newLoginCode=Regex.Match(smsTransport.Messages[5].GetProperty("body").GetString()!,@"رمز التحقق ([0-9]{6})").Groups[1].Value;
        using var newLoginVerify=await Send(HttpMethod.Post,"/api/auth/otp/verify",newLogin.Token,newLogin.Csrf,new{challengeId=newLoginBody.GetProperty("challengeId").GetString(),code=newLoginCode});
        var newLoginToken=(await newLoginVerify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString()!;
        using var newLoginProfile=await Send(HttpMethod.Get,"/api/profile",newLoginToken);
        check(newLoginProfile.IsSuccessStatusCode&&(await newLoginProfile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString()=="only@example.com","Phone login returns the same email-only-created account");
        wrapped.Value=new RePayOptions { WalletAuthEnabled=true,WalletSplitFrontendEnabled=true,WalletOtpProvider="disabled",DatabaseConnectionString=pg };
        using(var disabledSms=await Send(HttpMethod.Post,"/api/auth/otp/request",refusal.Token,refusal.Csrf,new{phone}))
            check(disabledSms.StatusCode==HttpStatusCode.ServiceUnavailable&&smsTransport.Messages.Count==6,"Disabled delivery fails closed");
        // Trial preview mode is removed: a legacy allowPreview field is
        // ignored, no sample code is issued, and its verify route is gone.
        var sandbox=await Bootstrap();
        using(var legacyField=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,sandbox.Csrf,new{phone,allowPreview=true}))
            check(legacyField.StatusCode==HttpStatusCode.ServiceUnavailable&&smsTransport.Messages.Count==6&&mailTransport.Messages.Count==4,"Removed trial mode issues no challenge and sends nothing");
        using(var goneRoute=await Send(HttpMethod.Post,"/api/auth/otp/preview-verify",sandbox.Token,sandbox.Csrf,new{challengeId=ConversationStore.NewWalletToken(),code="123456"}))
            check(goneRoute.StatusCode==HttpStatusCode.NotFound,"Removed trial verify route returns 404");
        using(var inaccessible=await Send(HttpMethod.Get,"/api/profile",sandbox.Token))
            check(inaccessible.StatusCode==HttpStatusCode.Unauthorized,"Anonymous token still cannot read real profile");
        // Check the production-equivalent policy itself. An unrelated fresh
        // synthetic peer consumes its 20-request budget with CSRF-rejected
        // requests; no provider calls are made. The next request is 429.
        syntheticPeer=IPAddress.Parse("192.0.2.12");
        for(var i=0;i<20;i++)
        {
            using var denied=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,data:new{phone});
            check(denied.StatusCode==HttpStatusCode.Forbidden,"OTP request without CSRF stays forbidden within per-IP budget");
        }
        using(var limited=await Send(HttpMethod.Post,"/api/auth/otp/request",sandbox.Token,data:new{phone}))
            check((int)limited.StatusCode==429&&smsTransport.Messages.Count==6&&mailTransport.Messages.Count==4,
                "21st OTP request from same synthetic peer is rate-limited; no provider call");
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
        private readonly Dictionary<Guid,VaultBridgeCard> ownerCards=[];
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
            if(value.Operation=="list")return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new VaultBridgeList(ownerCards.TryGetValue(value.Owner,out var owned)?[owned]:[]),options:VaultBridgeProtocol.Json)};
            if(value.Operation=="add")
            {
                ownerCards[value.Owner]=new VaultBridgeCard(Guid.NewGuid().ToString("N"),"Visa","4242",true,false,true);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if(!ownerCards.TryGetValue(value.Owner,out var card)||value.Card?.ToString("N")!=card.Id)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if(value.Operation=="remove")ownerCards.Remove(value.Owner);
            if(value.Operation=="agent")ownerCards[value.Owner]=card with {AgentEnabled=value.Enabled!.Value};
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}

