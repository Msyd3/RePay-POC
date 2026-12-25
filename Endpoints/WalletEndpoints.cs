using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletEndpoints
{
    private const string Cookie=WalletSecurity.Cookie;
    private static bool Enabled(HttpContext ctx,RePayOptions options,ConversationStore db)=>
        (WalletSecurity.IsWalletHost(ctx,options)||WalletSecurity.IsSplitFrontend(ctx,options)) && options.WalletAuthEnabled && db.HasDurableWebhookInbox;
    private static string? Token(HttpContext ctx,RePayOptions options)=>WalletSecurity.ReadWalletToken(ctx,options);
    private static void SetCookie(HttpContext ctx,string token,TimeSpan lifetime)=>ctx.Response.Cookies.Append(Cookie,token,new CookieOptions{HttpOnly=true,Secure=true,SameSite=SameSiteMode.Strict,Path="/",MaxAge=lifetime,IsEssential=true});
    private static bool Csrf(HttpContext ctx,RePayOptions options,string? token)=>
        token is not null && string.Equals(ctx.Request.Headers.Origin.ToString(),options.WalletBaseUrl.TrimEnd('/'),StringComparison.Ordinal)
        && ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(),ConversationStore.WalletMac(token,"wallet-csrf"));
    private static string? Normalize(string? input)
    {
        var value=ConversationLifecycle.EnglishDigits(input??"").Trim().TrimStart('+');
        if(Regex.IsMatch(value,@"^05[0-9]{8}$"))value="966"+value[1..];
        return Regex.IsMatch(value,@"^9665[0-9]{8}$")?value:null;
    }
    private static object PublicProfile(WalletProfile profile)=>new{profile.PublicId,profile.FullName,profile.Email,profile.Phone,profile.Avatar,profile.RegistrationRequired};
    private static bool ValidCode(string? code)=>code is not null&&Regex.IsMatch(code,@"^[0-9]{6}$");
    private static bool IsMetaOtp(RePayOptions options)=>string.Equals(options.WalletOtpProvider,"meta",StringComparison.OrdinalIgnoreCase);
    private static bool IsBevatelOtp(RePayOptions options)=>string.Equals(options.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase);
    private static bool OtpAvailable(RePayOptions options)=>IsMetaOtp(options)||(IsBevatelOtp(options)&&BevatelOtpClient.IsConfigured(options));
    // Email OTP is a separate opt-in setup; it never alters SMS delivery.
    private static bool EmailAvailable(RePayOptions options)=>options.WalletEmailOtpEnabled&&ResendOtpClient.IsConfigured(options);
    private static string? NormalizeE164(string? input)
    {
        if(Normalize(input) is {} saudi)return saudi;
        var value=ConversationLifecycle.EnglishDigits(input??"").Trim();
        if(!value.StartsWith('+'))return null;
        value=value[1..];
        return Regex.IsMatch(value,@"^[1-9][0-9]{7,14}$")?value:null;
    }
    private static async Task<IResult> EmailChallenge(string phone,string email,string token,ConversationStore db,ResendOtpClient mail,RePayOptions options,CancellationToken ct)
    {
        if(!EmailAvailable(options))return Results.StatusCode(503);
        var id=ConversationStore.NewWalletToken();
        var code=RandomNumberGenerator.GetInt32(0,1000000).ToString("D6");
        if(!await db.CreateWalletChallengeAsync(id,phone,token,code,DateTimeOffset.UtcNow,ct,limitPaidEmail:true))
        {
            // Cooldown/quota: only reuse a challenge already emailed to this
            // browser; never report an SMS challenge as emailed.
            var current=await db.CurrentWalletChallengeAsync(phone,token,DateTimeOffset.UtcNow,ct);
            var target=current is null?null:await db.WalletChallengeTargetAsync(current,token,DateTimeOffset.UtcNow,ct);
            return target?.Email is not null?Results.Ok(new{status="sent",challengeId=current}):Results.StatusCode(429);
        }
        try
        {
            if(!await mail.SendAsync(email,code,await db.FindByMobileAsync(phone,ct) is not null,ct))return Results.StatusCode(503);
        }
        catch(HttpRequestException){return Results.StatusCode(503);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Results.StatusCode(503);}
        if(!await db.MarkWalletEmailAcceptedAsync(id,token,email,ct))return Results.StatusCode(503);
        // Provider acceptance, never guaranteed delivery.
        return Results.Ok(new{status="sent",challengeId=id});
    }
    private static async Task<IResult> Challenge(string phone,string token,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,RePayOptions options,CancellationToken ct)
    {
        if(!OtpAvailable(options))return Results.StatusCode(503);
        var id=ConversationStore.NewWalletToken();
        var useSms=IsBevatelOtp(options);
        var template=IsMetaOtp(options)&&!string.IsNullOrWhiteSpace(options.WalletOtpTemplateName);
        // Bevatel can deliver both account registration and login codes. Meta's
        // historical template/existing account policy remains separate.
        if(useSms||template||await db.HasWalletIdentityAsync(phone,ct))
        {
            var code=RandomNumberGenerator.GetInt32(0,1000000).ToString("D6");
            if(await db.CreateWalletChallengeAsync(id,phone,token,code,DateTimeOffset.UtcNow,ct,limitPaidSms:useSms))
            {
                try
                {
                    if(useSms)
                    {
                        if(!await sms.SendAsync(phone,code,await db.FindByMobileAsync(phone,ct) is not null,ct))return Results.StatusCode(503);
                        if(!await db.MarkWalletSmsAcceptedAsync(id,token,ct))return Results.StatusCode(503);
                    }
                    else if(template)await channel.SendWalletOtpTemplateAsync(phone,code,ct);
                    else await channel.SendTextAsync(phone,$"رمز دخول محفظة ري باي: {code}. صالح لمدة ٥ دقائق. لا تشاركه مع أي أحد.",ct);
                }
                catch(HttpRequestException){ if(useSms)return Results.StatusCode(503); }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested){ if(useSms)return Results.StatusCode(503); }
            }
            else
            {
                var current=await db.CurrentWalletChallengeAsync(phone,token,DateTimeOffset.UtcNow,ct,requireSmsAcceptance:useSms);
                if(useSms&&current is null)return Results.StatusCode(429);
                id=current??id;
            }
        }
        // An SMS success means provider acceptance, never guaranteed delivery. No account-existence response.
        return Results.Ok(new{status="sent",challengeId=id});
    }

    // Separate, in-memory challenges for synthetic UI data ONLY. These IDs are
    // never inserted into the real OTP store and cannot create wallet sessions.
    private sealed record PreviewChallenge(string BrowserMac, DateTimeOffset Expires, int Attempts);
    private static readonly object PreviewLock=new();
    private static readonly Dictionary<string,PreviewChallenge> PreviewChallenges=new();
    private static bool PreviewWindow(RePayOptions options,DateTimeOffset now,out DateTimeOffset until) =>
        DateTimeOffset.TryParseExact(options.WalletPreviewUntilUtc,"yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out until)
        && until>now && until<=now.AddDays(7) && Normalize(options.WalletPreviewPhone) is not null;
    private static bool IsPreviewPhone(string phone,RePayOptions options,DateTimeOffset now)=>
        PreviewWindow(options,now,out _) && string.Equals(phone,Normalize(options.WalletPreviewPhone),StringComparison.Ordinal);
    private static string? IssuePreview(string token,RePayOptions options,DateTimeOffset now)
    {
        if(!PreviewWindow(options,now,out var until))return null;
        var mac=ConversationStore.WalletMac(token,"wallet-ui-preview");
        lock(PreviewLock)
        {
            foreach(var entry in PreviewChallenges.Where(e=>e.Value.Expires<=now||e.Value.BrowserMac==mac).ToArray())
                PreviewChallenges.Remove(entry.Key);
            if(PreviewChallenges.Count>=256)return null;
            var id=ConversationStore.NewWalletToken();
            var expires=now.AddMinutes(5);
            PreviewChallenges[id]=new(mac,expires<until?expires:until,0);
            return id;
        }
    }
    private static bool VerifyPreview(string id,string token,string code,RePayOptions options,DateTimeOffset now)
    {
        if(!PreviewWindow(options,now,out _))return false;
        lock(PreviewLock)
        {
            if(!PreviewChallenges.TryGetValue(id,out var challenge)||challenge.Expires<=now||
                !ConversationStore.WalletEqual(challenge.BrowserMac,ConversationStore.WalletMac(token,"wallet-ui-preview")))return false;
            if(code=="123456"){PreviewChallenges.Remove(id);return true;}
            if(challenge.Attempts>=4)PreviewChallenges.Remove(id);
            else PreviewChallenges[id]=challenge with {Attempts=challenge.Attempts+1};
            return false;
        }
    }

    public static void MapWalletApi(this WebApplication app)
    {
        var routes=app.MapGroup("/api");
        routes.MapGet("/session",(HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            var token=Token(ctx,options.Value);
            var split=WalletSecurity.IsSplitFrontend(ctx,options.Value);
            if(token is null)
            {
                token=ConversationStore.NewWalletToken();
                if(split)return Results.Ok(new{csrfToken=ConversationStore.WalletMac(token,"wallet-csrf"),sessionToken=token});
                SetCookie(ctx,token,TimeSpan.FromMinutes(15));
            }
            return Results.Ok(new{csrfToken=ConversationStore.WalletMac(token,"wallet-csrf")});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/auth/check",async (WalletCheck request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var phone=NormalizeE164(request.Phone);
            string? email=null;
            if(!string.IsNullOrWhiteSpace(request.Email)&&WalletRegistrationName.TryValidateEmail(request.Email,out var valid))email=valid;
            if(phone is null&&email is null)return Results.BadRequest();
            // User-requested signup UX; enumeration is bounded by CSRF and the
            // wallet-auth IP limit, and no account detail is returned.
            var registered=await db.WalletRegisteredAsync(phone,email,ct);
            return Results.Ok(new{registered,available=!registered});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/auth/otp/request",async (WalletPhone request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var now=DateTimeOffset.UtcNow;
            if(!string.IsNullOrWhiteSpace(request.Email))
            {
                if(!WalletRegistrationName.TryValidateEmail(request.Email,out var email))return Results.BadRequest();
                if(!EmailAvailable(options.Value))return Results.StatusCode(503);
                if(string.IsNullOrWhiteSpace(request.Phone))
                {
                    // Login by email: identity is phone-based. Unknown email
                    // gets the same generic response, with nothing sent.
                    var account=await db.FindWalletByEmailAsync(email,ct);
                    if(account is null)return Results.Ok(new{status="sent",challengeId=ConversationStore.NewWalletToken()});
                    return await EmailChallenge(account.Value.Phone,account.Value.Email,token!,db,mail,options.Value,ct);
                }
                // Signup: code goes to the provided email, challenge to phone.
                var signupPhone=NormalizeE164(request.Phone);
                if(signupPhone is null)return Results.BadRequest();
                if(await db.WalletRegisteredAsync(signupPhone,email,ct))return Results.Ok(new{status="already_registered"});
                return await EmailChallenge(signupPhone,email,token!,db,mail,options.Value,ct);
            }
            var p=Normalize(request.Phone);
            if(p is null)return Results.BadRequest();
            if(request.AllowPreview==true&&IsPreviewPhone(p,options.Value,now))
            {
                // A real authenticated token cannot enter the UI preview path.
                if(await db.ReadWalletSessionAsync(token!,now,ct) is not null)return Results.StatusCode(403);
                var previewId=IssuePreview(token!,options.Value,now);
                return previewId is null?Results.StatusCode(429):Results.Ok(new{status="preview_challenge",challengeId=previewId});
            }
            return await Challenge(p,token!,db,channel,sms,options.Value,ct);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/auth/otp/resend",async (WalletChallenge request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId))return Results.BadRequest();
            if(!OtpAvailable(options.Value)&&!EmailAvailable(options.Value))return Results.StatusCode(503);
            var target=await db.WalletChallengeTargetAsync(request.ChallengeId!,token!,DateTimeOffset.UtcNow,ct,requireSmsAcceptance:IsBevatelOtp(options.Value));
            if(target is null)return IsBevatelOtp(options.Value)?Results.StatusCode(429):Results.Ok(new{status="sent",challengeId=ConversationStore.NewWalletToken()});
            // Resend on the same channel the challenge was accepted on.
            if(target.Value.Email is not null)return await EmailChallenge(target.Value.Phone,target.Value.Email,token!,db,mail,options.Value,ct);
            return await Challenge(target.Value.Phone,token!,db,channel,sms,options.Value,ct);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/auth/otp/verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId)||!ValidCode(request.Code))return Results.BadRequest();
            var next=ConversationStore.NewWalletToken();
            var split=WalletSecurity.IsSplitFrontend(ctx,options.Value);
            if(!await db.VerifyWalletChallengeAsync(request.ChallengeId!,token!,request.Code!,next,DateTimeOffset.UtcNow,ct,split,requireSmsAcceptance:IsBevatelOtp(options.Value)))return Results.Unauthorized();
            if(split)return Results.Ok(new{status="verified",sessionToken=next});
            SetCookie(ctx,next,WalletSecurity.SessionLifetime);return Results.Ok(new{status="verified"});
        }).RequireRateLimiting("wallet-otp-verify");
        // Deliberately separate from real OTP verification: response has NO
        // cookie, bearer, identity, DB write, or permission to access wallet APIs.
        routes.MapPost("/auth/otp/preview-verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId)||!ValidCode(request.Code))return Results.BadRequest();
            var now=DateTimeOffset.UtcNow;
            if(await db.ReadWalletSessionAsync(token!,now,ct) is not null)return Results.StatusCode(403);
            if(!VerifyPreview(request.ChallengeId!,token!,request.Code!,options.Value,now))return Results.Unauthorized();
            return Results.Ok(new{status="preview_verified"});
        }).RequireRateLimiting("wallet-otp-verify");
        routes.MapGet("/profile",async (HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var profile=await db.ReadWalletProfileAsync(owner,ct);return profile is null?Results.Unauthorized():Results.Ok(PublicProfile(profile));
        }).RequireRateLimiting("wallet-auth");
        routes.MapPatch("/profile",async (WalletProfilePatch request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!await db.UpdateWalletProfileAsync(owner,request.FullName,request.Avatar?.Id,ct))return Results.BadRequest();
            var profile=await db.ReadWalletProfileAsync(owner,ct);return profile is null?Results.Unauthorized():Results.Ok(PublicProfile(profile));
        }).RequireRateLimiting("wallet-auth");
        // Add/update email: code goes to the NEW address via Resend only and
        // the address is saved only after verification. Bevatel untouched.
        routes.MapPost("/profile/email/request",async (WalletEmailChange request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!WalletRegistrationName.TryValidateEmail(request.Email,out var email))return Results.BadRequest();
            if(!EmailAvailable(options.Value))return Results.StatusCode(503);
            var existing=await db.FindWalletByEmailAsync(email,ct);
            if(existing is not null&&existing.Value.Phone!=owner.Phone)return Results.Ok(new{status="already_registered"});
            return await EmailChallenge(owner.Phone,email,token!,db,mail,options.Value,ct);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/profile/email/verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!ConversationStore.ValidWalletToken(request.ChallengeId)||!ValidCode(request.Code))return Results.BadRequest();
            var result=await db.VerifyWalletEmailChangeAsync(owner,request.ChallengeId!,token!,request.Code!,DateTimeOffset.UtcNow,ct);
            if(result=="conflict")return Results.Ok(new{status="already_registered"});
            if(result!="ok")return Results.Unauthorized();
            var profile=await db.ReadWalletProfileAsync(owner,ct);
            return profile is null?Results.Unauthorized():Results.Ok(new{status="verified",profile=PublicProfile(profile)});
        }).RequireRateLimiting("wallet-otp-verify");
        routes.MapPost("/auth/register",async (WalletRegistration request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!WalletRegistrationName.ValidLegalVersion(options.Value.WalletLegalVersion))return Results.StatusCode(503);
            if(request.AcceptedTerms!=true||!string.Equals(request.LegalVersion,options.Value.WalletLegalVersion,StringComparison.Ordinal))return Results.BadRequest();
            if(!await db.CompleteWalletRegistrationAsync(owner,request.FullName,request.Email,options.Value.WalletLegalVersion,ct))return Results.BadRequest();
            var profile=await db.ReadWalletProfileAsync(owner,ct);return profile is null?Results.Unauthorized():Results.Ok(PublicProfile(profile));
        }).RequireRateLimiting("wallet-auth");
        routes.MapGet("/wallet/test-cards",async (HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(options.Value.WalletVaultSandboxEnabled)return await vault.ExecuteAsync(owner.UserId,"list",ct);
            return Results.Ok(new{backend="legacy",cards=await db.ReadWalletTestCardsAsync(owner.UserId,ct)});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards",async (WalletTestCardInput request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!ConversationStore.ValidTestCardFixture(request.Fixture))return Results.BadRequest();
            if(options.Value.WalletVaultSandboxEnabled)return await vault.ExecuteAsync(owner.UserId,"add",ct,fixture:request.Fixture);
            return await db.AddWalletTestCardAsync(owner.UserId,request.Fixture!,ct)?Results.NoContent():Results.Conflict();
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/remove",async (WalletTestCardRemoval request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??""))return Results.BadRequest();
            if(options.Value.WalletVaultSandboxEnabled)return await vault.ExecuteAsync(owner.UserId,"remove",ct,card:request.Id);
            return await db.RemoveWalletTestCardAsync(owner.UserId,request.Id!,ct)?Results.NoContent():Results.NotFound();
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/primary",async (WalletTestCardRemoval request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled||!options.Value.WalletVaultSandboxEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??""))return Results.BadRequest();
            return await vault.ExecuteAsync(owner.UserId,"primary",ct,card:request.Id);
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/agent",async (WalletTestCardAgentPreference request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled||!options.Value.WalletVaultSandboxEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??"")||request.Enabled is null)return Results.BadRequest();
            return await vault.ExecuteAsync(owner.UserId,"agent",ct,card:request.Id,enabled:request.Enabled);
        }).RequireRateLimiting("wallet-auth");
        routes.MapGet("/wallet/transfer-reviews/{id}",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);
            if(owner is null)return Results.Unauthorized();
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            var review=await db.GetTransferReviewAsync(id,ct);
            if(review is null||review.Sender.Phone!=owner.Phone||(review.Sender.UserId is not null&&review.Sender.UserId!=owner.UserId))return Results.NotFound();
            return Results.Ok(new{id=review.Id,amountMinor=review.AmountMinor,currency=review.Currency,recipient=review.Recipient.Name??ConversationLifecycle.MaskPhone(review.Recipient.Phone),note=review.Note,demo=true});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/transfer-reviews/{id}/acknowledge",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            var review=await db.GetTransferReviewAsync(id,ct);
            if(review is null||review.Sender.Phone!=owner.Phone||(review.Sender.UserId is not null&&review.Sender.UserId!=owner.UserId))return Results.NotFound();
            return await DemoEndpoints.NotifyTransferReviewOpenedAsync(id,db,channel,ctx,ct);
        }).RequireRateLimiting("wallet-auth");
        // Read/decide only; OFF by default. The internal ledger cannot execute a charge.
        routes.MapGet("/wallet/approvals/{id}",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            if(!Enabled(ctx,options.Value,db)||WalletSecurity.IsSplitFrontend(ctx,options.Value)||!options.Value.WalletApprovalReadEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var quote=await db.ReadWalletApprovalAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct);
            return quote is null?Results.NotFound():Results.Ok(new{quote.Id,quote.MerchantId,quote.MerchantName,quote.AmountMinor,quote.Currency,quote.QuoteVersion,quote.Status,quote.ExpiresAt});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/approvals/{id}/decision",async (string id,WalletApprovalDecision request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            if(!Enabled(ctx,options.Value,db)||WalletSecurity.IsSplitFrontend(ctx,options.Value)||!options.Value.WalletApprovalReadEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var quote=await db.ReadWalletApprovalAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct);if(quote is null)return Results.NotFound();
            return await db.DecideWalletApprovalAsync(owner.UserId,id,request,DateTimeOffset.UtcNow,ct)
                ? Results.NoContent():Results.Conflict();
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/auth/logout",async (HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            await db.DeleteWalletSessionAsync(token!,ct);
            if(!WalletSecurity.IsSplitFrontend(ctx,options.Value))
                ctx.Response.Cookies.Delete(Cookie,new CookieOptions{Secure=true,HttpOnly=true,SameSite=SameSiteMode.Strict,Path="/"});
            return Results.NoContent();
        }).RequireRateLimiting("wallet-auth");
    }
    public sealed record WalletRegistration(string? FullName,string? Email,bool? AcceptedTerms,string? LegalVersion);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardInput(string? Fixture);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardRemoval(string? Id);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardAgentPreference(string? Id, bool? Enabled);
    public sealed record WalletPhone(string? Phone,bool? AllowPreview=null,string? Email=null);
    public sealed record WalletCheck(string? Email=null,string? Phone=null);
    public sealed record WalletChallenge(string? ChallengeId);
    public sealed record WalletVerification(string? ChallengeId,string? Code);
    public sealed record WalletEmailChange(string? Email);
    public sealed record WalletProfilePatch(string? FullName,WalletAvatar? Avatar);
}

