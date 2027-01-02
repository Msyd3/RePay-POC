using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static partial class WalletEndpoints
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
    private static object PublicProfile(WalletProfile profile)=>new{profile.PublicId,profile.FullName,profile.Email,profile.Phone,profile.PhoneVerified,profile.PendingPhone,profile.EmailVerified,profile.Avatar,profile.RegistrationRequired};
    private static object ApprovalResult(WalletVaultPayment payment)
    {
        var label=WalletPaymentReasons.Label(payment.FailureReason);
        return new{payment.Id,payment.Status,payment.PaymentReference,cardId=payment.CardId,payment.Brand,payment.Last4,payment.ActionUrl,FallbackUrl=payment.MerchantHost=="127.0.0.1"?payment.FallbackUrl:null,payment.RequiresCvv,reason=payment.FailureReason,failureReason=payment.FailureReason,failureReasonLabel=label is null?null:new{ar=label.Value.Ar,en=label.Value.En}};
    }
    private static bool ValidCode(string? code)=>code is not null&&Regex.IsMatch(code,@"^[0-9]{6}$");
    private static bool IsMetaOtp(RePayOptions options)=>string.Equals(options.WalletOtpProvider,"meta",StringComparison.OrdinalIgnoreCase);
    private static bool IsBevatelOtp(RePayOptions options)=>string.Equals(options.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase);
    private static bool OtpAvailable(RePayOptions options)=>IsMetaOtp(options)||(IsBevatelOtp(options)&&BevatelOtpClient.IsConfigured(options));
    // Email OTP is a separate opt-in setup; it never alters SMS delivery.
    private static bool EmailAvailable(RePayOptions options)=>options.WalletEmailOtpEnabled&&ResendOtpClient.IsConfigured(options);
    // Explicit machine-readable reasons so the UI can tell the user
    // exactly what happened and what to do next. No generic failures
    // where the cause is known.
    private static IResult Reason(string status,int code=200,int? retryAfterSeconds=null,string? field=null)
        => Results.Json(new{status,retryAfterSeconds,field},statusCode:code);
    private static async Task<IResult> CooldownOrLimit(string phone,ConversationStore db,CancellationToken ct)
    {
        var wait=await db.WalletChallengeRetryAfterAsync(phone,DateTimeOffset.UtcNow,ct);
        return wait is not null?Reason("cooldown",429,wait):Reason("rate_limited",429);
    }
    private static IResult VerifyFailure(string result)=>result switch
    {
        "expired"=>Reason("expired",410),
        "too_many_attempts"=>Reason("too_many_attempts",429),
        "invalid_code"=>Reason("invalid_code",401),
        "already_registered"=>Reason("already_registered",field:"email"),
        "email_verified"=>Reason("email_verified",403,field:"email"),
        "email_reverification_required"=>Reason("email_reverification_required",403,field:"email"),
        "phone_verification_required"=>Reason("phone_verification_required",403,field:"phone"),
        "phone_verified"=>Reason("phone_verified",403,field:"phone"),
        _=>Reason("invalid_challenge",401)
    };
    private static string? NormalizeE164(string? input)
    {
        if(Normalize(input) is {} saudi)return saudi;
        var value=ConversationLifecycle.EnglishDigits(input??"").Trim();
        if(!value.StartsWith('+'))return null;
        value=value[1..];
        return Regex.IsMatch(value,@"^[1-9][0-9]{7,14}$")?value:null;
    }
    // Email OTP challenges are keyed by the "email:<canonical>" sentinel,
    // never by a phone: a typed signup phone stays unclaimed until it is
    // SMS-verified through phone linking.
    private static async Task<IResult> EmailChallenge(string challengeKey,string email,string token,ConversationStore db,ResendOtpClient mail,RePayOptions options,CancellationToken ct,string? language=null,bool registered=false,bool phoneVerificationRequired=false,string? signupPhone=null)
    {
        if(!EmailAvailable(options))return Reason("service_unavailable",503);
        var id=ConversationStore.NewWalletToken();
        var code=RandomNumberGenerator.GetInt32(0,1000000).ToString("D6");
        if(!await db.CreateWalletChallengeAsync(id,challengeKey,token,code,DateTimeOffset.UtcNow,ct,limitPaidEmail:true))
        {
            // Cooldown/quota: only reuse a challenge already emailed to this
            // browser; never report an SMS challenge as emailed.
            var current=await db.CurrentWalletChallengeAsync(challengeKey,token,DateTimeOffset.UtcNow,ct);
            var target=current is null?null:await db.WalletChallengeTargetAsync(current,token,DateTimeOffset.UtcNow,ct);
            return target?.Email is not null?Results.Ok(new{status="sent",challengeId=current,phoneVerificationRequired}):await CooldownOrLimit(challengeKey,db,ct);
        }
        try
        {
            if(!await mail.SendAsync(email,code,registered,ct,language))return Reason("send_failed",503);
        }
        catch(HttpRequestException){return Reason("send_failed",503);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Reason("send_failed",503);}
        if(!await db.MarkWalletEmailAcceptedAsync(id,token,email,ct,signupPhone))return Reason("send_failed",503);
        // Provider acceptance, never guaranteed delivery.
        return Results.Ok(new{status="sent",challengeId=id,phoneVerificationRequired});
    }
    private static async Task<IResult> Challenge(string phone,string token,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,RePayOptions options,CancellationToken ct,bool forceSend=false,bool? registeredOverride=null)
    {
        if(!OtpAvailable(options))return Reason("service_unavailable",503);
        var id=ConversationStore.NewWalletToken();
        var useSms=IsBevatelOtp(options);
        var template=IsMetaOtp(options)&&!string.IsNullOrWhiteSpace(options.WalletOtpTemplateName);
        // Bevatel can deliver both account registration and login codes. Meta's
        // historical template/existing account policy remains separate.
        // forceSend is for authenticated phone linking / resend of an
        // already-accepted challenge, where the phone may have no identity
        // yet precisely because it is not verified.
        if(forceSend||useSms||template||await db.HasWalletIdentityAsync(phone,ct))
        {
            var code=RandomNumberGenerator.GetInt32(0,1000000).ToString("D6");
            if(await db.CreateWalletChallengeAsync(id,phone,token,code,DateTimeOffset.UtcNow,ct,limitPaidSms:useSms))
            {
                try
                {
                    if(useSms)
                    {
                        if(!await sms.SendAsync(phone,code,registeredOverride??(await db.FindByMobileAsync(phone,ct) is not null),ct))return Reason("send_failed",503);
                        if(!await db.MarkWalletSmsAcceptedAsync(id,token,ct))return Reason("send_failed",503);
                    }
                    else if(template)await channel.SendWalletOtpTemplateAsync(phone,code,ct);
                    else await channel.SendTextAsync(phone,$"رمز دخول محفظة ري باي: {code}. صالح لمدة ٥ دقائق. لا تشاركه مع أي أحد.",ct);
                }
                catch(HttpRequestException){ if(useSms)return Reason("send_failed",503); }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested){ if(useSms)return Reason("send_failed",503); }
            }
            else
            {
                var current=await db.CurrentWalletChallengeAsync(phone,token,DateTimeOffset.UtcNow,ct,requireSmsAcceptance:useSms);
                if(useSms&&current is null)return await CooldownOrLimit(phone,db,ct);
                id=current??id;
            }
        }
        // An SMS success means provider acceptance, never guaranteed delivery. No account-existence response.
        return Results.Ok(new{status="sent",challengeId=id});
    }

    public static void MapWalletApi(this WebApplication app)
    {
        var routes=app.MapGroup("/api");
        MapSubscriptions(routes);
        // Device-vault status is mapped from WalletCardVaultEndpoints. No PAN route.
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
            if(phone is null&&email is null)return Reason("invalid_format",400);
            // User-requested signup UX; enumeration is bounded by CSRF and the
            // wallet-auth IP limit, and no account detail is returned. Email
            // is taken when verified or a legacy contact; phone is taken in
            // every state — verified-linked, legacy identity, or saved
            // pending/unactivated — so a number is never duplicated.
            var phoneTaken=phone is not null&&(await db.HasWalletIdentityAsync(phone,ct)||await db.FindPendingWalletPhoneOwnerAsync(phone,ct) is not null);
            var emailTaken=email is not null&&await db.WalletEmailReservedAsync(email,null,ct);
            var registered=phoneTaken||emailTaken;
            return Results.Ok(new{registered,available=!registered,field=phoneTaken?"phone":emailTaken?"email":null});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/auth/otp/request",async (WalletPhone request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!string.IsNullOrWhiteSpace(request.Email))
            {
                if(!WalletRegistrationName.TryValidateEmail(request.Email,out var email))return Reason("invalid_format",400,field:"email");
                if(!EmailAvailable(options.Value))return Reason("service_unavailable",503);
                // Explicit signup flag wins. Backward compatibility: old
                // clients send {phone,email} for signup and {email} for
                // login; new clients send {email,signup:true}.
                var signup=request.Signup??!string.IsNullOrWhiteSpace(request.Phone);
                if(!signup)
                {
                    // Login by email: an unregistered address gets NO code
                    // and no challenge; the user must register first. The
                    // explicit status is intentional (clarity over
                    // anti-enumeration, per product decision).
                    var account=await db.FindWalletAccountByEmailAsync(email,ct);
                    if(account is null)return await db.WalletEmailReservedAsync(email,null,ct)
                        ?Reason("email_reverification_required",403,field:"email"):Reason("not_registered",field:"email");
                    return await EmailChallenge(ConversationStore.EmailChallengeKey(email),email,token!,db,mail,options.Value,ct,request.Language,registered:true);
                }
                // Signup proves email only. Retain the optional phone contract
                // for older clients, but new clients link Saudi mobile in Profile.
                var hasTypedPhone=!string.IsNullOrWhiteSpace(request.Phone);
                var typedPhone=hasTypedPhone?NormalizeE164(request.Phone):null;
                if(hasTypedPhone&&typedPhone is null)return Reason("invalid_format",400,field:"phone");
                if(await db.WalletEmailReservedAsync(email,null,ct))return Reason("already_registered",field:"email");
                if(typedPhone is not null&&(await db.HasWalletIdentityAsync(typedPhone,ct)||await db.FindPendingWalletPhoneOwnerAsync(typedPhone,ct) is not null))return Reason("already_registered",field:"phone");
                return await EmailChallenge(ConversationStore.EmailChallengeKey(email),email,token!,db,mail,options.Value,ct,request.Language,registered:false,phoneVerificationRequired:typedPhone is not null,signupPhone:typedPhone);
            }
            if(request.Signup==true)return Reason("invalid_format",400,field:"email");
            var p=Normalize(request.Phone);
            if(p is null)return Reason("invalid_format",400,field:"phone");
            // Phone login is only for an established original/linked
            // credential. A number typed at signup is a reservation, not
            // authority over the associated email account: the verified
            // email owner must activate that number inside Profile.
            if(!await db.HasWalletIdentityAsync(p,ct))
                return await db.FindPendingWalletPhoneOwnerAsync(p,ct) is not null
                    ?Reason("phone_verification_required",403,field:"phone")
                    :Reason("not_registered",field:"phone");
            return await Challenge(p,token!,db,channel,sms,options.Value,ct);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/auth/otp/resend",async (WalletChallenge request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId))return Reason("invalid_challenge",400);
            if(!OtpAvailable(options.Value)&&!EmailAvailable(options.Value))return Reason("service_unavailable",503);
            var target=await db.WalletChallengeTargetAsync(request.ChallengeId!,token!,DateTimeOffset.UtcNow,ct,requireSmsAcceptance:IsBevatelOtp(options.Value));
            if(target is null)return Reason("expired",410);
            // Resend on the same channel the challenge was accepted on. The
            // challenge key may be the email sentinel (or a legacy phone
            // key); an email target always resends by email.
            var sessionOwner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);
            if(target.Value.Email is not null)
            {
                var email=WalletRegistrationName.TryValidateEmail(target.Value.Email,out var canonical)?canonical:target.Value.Email;
                var registered=sessionOwner is not null||await db.FindWalletAccountByEmailAsync(email,ct) is not null;
                return await EmailChallenge(target.Value.Phone,email,token!,db,mail,options.Value,ct,request.Language,registered:registered);
            }
            // A stale pending-phone login challenge must not be resent.
            // Authenticated phone activation has its own Profile request.
            if(!await db.HasWalletIdentityAsync(target.Value.Phone,ct))
                return await db.FindPendingWalletPhoneOwnerAsync(target.Value.Phone,ct) is not null
                    ?Reason("phone_verification_required",403,field:"phone"):Reason("not_registered",field:"phone");
            return await Challenge(target.Value.Phone,token!,db,channel,sms,options.Value,ct,forceSend:true,registeredOverride:sessionOwner is not null?true:null);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/auth/otp/verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId))return Reason("invalid_challenge",400);
            if(!ValidCode(request.Code))return Reason("invalid_format",400,field:"code");
            var next=ConversationStore.NewWalletToken();
            var split=WalletSecurity.IsSplitFrontend(ctx,options.Value);
            var verdict=await db.VerifyWalletChallengeDetailedAsync(request.ChallengeId!,token!,request.Code!,next,DateTimeOffset.UtcNow,ct,split,requireSmsAcceptance:IsBevatelOtp(options.Value));
            if(verdict=="deletion_expired")return Reason("deletion_expired",410);
            if(verdict=="deletion_pending")
            {
                var deadline=await db.ReadWalletRestoreDeadlineAsync(next,DateTimeOffset.UtcNow,ct);
                if(deadline is null)return Reason("deletion_expired",410);
                if(split)return Results.Ok(new{status="deletion_pending",deletionDeadline=deadline,sessionToken=next});
                SetCookie(ctx,next,TimeSpan.FromMinutes(5));return Results.Ok(new{status="deletion_pending",deletionDeadline=deadline});
            }
            if(verdict!="ok")return VerifyFailure(verdict);
            if(split)return Results.Ok(new{status="verified",sessionToken=next});
            SetCookie(ctx,next,WalletSecurity.SessionLifetime);return Results.Ok(new{status="verified"});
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
        // Add email (only while none is code-verified yet; a verified email is
        // immutable): code goes to the NEW address via Resend only and the
        // address is saved only after verification. Bevatel untouched.
        routes.MapPost("/profile/email/request",async (WalletEmailChange request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,ResendOtpClient mail,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Reason("session_expired",401);
            if(!WalletRegistrationName.TryValidateEmail(request.Email,out var email))return Reason("invalid_format",400,field:"email");
            if(!EmailAvailable(options.Value))return Reason("service_unavailable",503);
            if(await db.WalletEmailReservedAsync(email,owner.UserId,ct))return Reason("already_registered",field:"email");
            // A code-verified email can never be changed; only an account
            // with no verified email yet may add/verify one (once).
            if(await db.GetVerifiedWalletEmailAsync(owner.UserId,ct) is not null)return Reason("email_verified",403,field:"email");
            if(!await db.WalletEmailRecoverySessionAsync(owner.UserId,token!,DateTimeOffset.UtcNow,ct))return Reason("email_reverification_required",403,field:"email");
            return await EmailChallenge(ConversationStore.EmailChallengeKey(email),email,token!,db,mail,options.Value,ct,request.Language,registered:true);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/profile/email/verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Reason("session_expired",401);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId))return Reason("invalid_challenge",400);
            if(!ValidCode(request.Code))return Reason("invalid_format",400,field:"code");
            var result=await db.VerifyWalletEmailChangeAsync(owner,request.ChallengeId!,token!,request.Code!,DateTimeOffset.UtcNow,ct);
            if(result=="conflict")return Reason("already_registered",field:"email");
            if(result!="ok")return VerifyFailure(result);
            var profile=await db.ReadWalletProfileAsync(owner,ct);
            return profile is null?Results.Unauthorized():Results.Ok(new{status="verified",profile=PublicProfile(profile)});
        }).RequireRateLimiting("wallet-otp-verify");
        // Add/activate phone from the profile (or after signup). A number
        // belonging to another account in any state — verified, legacy, or
        // pending/unactivated — is rejected and nothing is sent. Saudi
        // numbers are saved pending then sent an SMS code (Bevatel) whose
        // verification links them. Reject other countries before any write.
        routes.MapPost("/profile/phone/request",async (WalletPhoneLink request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,BevatelOtpClient sms,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Reason("session_expired",401);
            var e164=Normalize(request.Phone);
            if(e164 is null)return Reason("invalid_format",400,field:"phone");
            var phoneOwner=await db.FindWalletPhoneOwnerAsync(e164,ct);
            if(phoneOwner is not null&&phoneOwner!=owner.UserId)return Reason("already_registered",field:"phone");
            if(phoneOwner==owner.UserId)return Results.Ok(new{status="already_linked",phoneVerificationRequired=false});
            // A code-verified phone can never be changed to another number.
            if(await db.GetVerifiedWalletPhoneAsync(owner,ct) is not null)return Reason("phone_verified",403,field:"phone");
            var pendingOwner=await db.FindPendingWalletPhoneOwnerAsync(e164,ct);
            if(pendingOwner is not null&&pendingOwner!=owner.UserId)return Reason("already_registered",field:"phone");
            if(!await db.SavePendingWalletPhoneAsync(owner.UserId,e164,ct))return Reason("already_registered",field:"phone");
            return await Challenge(e164,token!,db,channel,sms,options.Value,ct,forceSend:true,registeredOverride:true);
        }).RequireRateLimiting("wallet-otp-send");
        routes.MapPost("/profile/phone/verify",async (WalletVerification request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Reason("session_expired",401);
            if(!ConversationStore.ValidWalletToken(request.ChallengeId))return Reason("invalid_challenge",400);
            if(!ValidCode(request.Code))return Reason("invalid_format",400,field:"code");
            var result=await db.VerifyWalletPhoneLinkAsync(owner,request.ChallengeId!,token!,request.Code!,DateTimeOffset.UtcNow,ct,requireSmsAcceptance:IsBevatelOtp(options.Value));
            if(result=="conflict")return Reason("already_registered",field:"phone");
            if(result!="ok")return VerifyFailure(result);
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
            var result=await db.CompleteWalletRegistrationDetailedAsync(owner,token,request.FullName,request.Email,options.Value.WalletLegalVersion,ct);
            if(result=="email_mismatch")return Reason("email_mismatch",400,field:"email");
            if(result=="email_verification_required")return Reason("email_verification_required",400,field:"email");
            if(result=="already_registered")return Reason("already_registered",field:"email");
            if(result!="ok")return Results.BadRequest();
            // Phone typed at signup stays saved pending until SMS-verified.
            if(NormalizeE164(request.Phone) is {} typedPhone)await db.SavePendingWalletPhoneAsync(owner.UserId,typedPhone,ct);
            var profile=await db.ReadWalletProfileAsync(owner,ct);return profile is null?Results.Unauthorized():Results.Ok(PublicProfile(profile));
        }).RequireRateLimiting("wallet-auth");
        // Test-card fixtures only, identical contract on both backends:
        // list/add/remove/primary/agent, masked metadata with
        // isPrimary/agentEnabled/isTest. Request records disallow unmapped
        // members, so a PAN/CVV field is rejected before any store is hit.
        routes.MapGet("/wallet/test-cards",async (HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(options.Value.WalletVaultSandboxEnabled)
            {
                var list=await vault.ReadCardsAsync(owner.UserId,ct);
                if(list is null)return Results.StatusCode(503);
                var names=await db.ReadVaultTestCardNicknamesAsync(owner.UserId,ct);
                // Reconcile stale rows only when the authoritative list
                // reports a disappearance, with a new list under owner lock.
                if(names.Keys.Any(id=>!list.Cards.Any(c=>c.Id==id)))
                    await db.ReconcileVaultCardNicknamesAsync(owner.UserId,c=>vault.ReadCardIdsAsync(owner.UserId,c),ct);
                return Results.Ok(new{backend="vault",cards=list.Cards.Select(c=>new {c.Id,c.Brand,c.Last4,c.IsPrimary,c.AgentEnabled,c.IsTest,nickname=names.GetValueOrDefault(c.Id)}).ToArray()});
            }
            return Results.Ok(new{backend="legacy",cards=await db.ReadWalletTestCardsAsync(owner.UserId,ct)});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards",async (WalletTestCardInput request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!ConversationStore.ValidTestCardFixture(request.Fixture))return Reason("invalid_fixture",400,field:"fixture");
            if(options.Value.WalletVaultSandboxEnabled)return await vault.ExecuteAsync(owner.UserId,"add",ct,fixture:request.Fixture);
            return await db.AddWalletTestCardAsync(owner.UserId,request.Fixture!,ct)?Results.NoContent():Reason("duplicate_card",409,field:"fixture");
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/remove",async (WalletTestCardRemoval request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??""))return Reason("invalid_card_id",400,field:"id");
            if(options.Value.WalletVaultSandboxEnabled)
                return Results.StatusCode(await db.RemoveVaultCardWithNicknameAsync(owner.UserId,request.Id!,c=>vault.RemoveCardAsync(owner.UserId,request.Id!,c),ct));
            return await db.RemoveWalletTestCardAsync(owner.UserId,request.Id!,ct)?Results.NoContent():Reason("card_not_found",404,field:"id");
        }).RequireRateLimiting("wallet-auth");
        routes.MapPatch("/wallet/test-cards/{id}/name",async (string id,WalletTestCardNickname request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(id))return Reason("invalid_card_id",400,field:"id");
            if(!WalletCardNickname.TryNormalize(request.Nickname,out var nickname))return Reason("invalid_format",400,field:"nickname");
            Func<CancellationToken,Task<string[]?>>? vaultList=options.Value.WalletVaultSandboxEnabled?c=>vault.ReadCardIdsAsync(owner.UserId,c):null;
            var result=await db.SetWalletTestCardNicknameAsync(owner.UserId,id,nickname,vaultList,ct);
            return result switch {"ok"=>Results.Ok(new{nickname}),"unavailable"=>Results.StatusCode(503),
                "invalid"=>Reason("invalid_format",400,field:"nickname"),_=>Reason("card_not_found",404,field:"id")};
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/primary",async (WalletTestCardRemoval request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled||!options.Value.WalletVaultSandboxEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??""))return Reason("invalid_card_id",400,field:"id");
            return await vault.ExecuteAsync(owner.UserId,"primary",ct,card:request.Id);
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/test-cards/agent",async (WalletTestCardAgentPreference request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,VaultSandboxClient vault,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletTestCardsEnabled||!options.Value.WalletVaultSandboxEnabled)return Results.NotFound();
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return Results.StatusCode(403);
            if(!WalletSecurity.IsOpaqueReviewId(request.Id??""))return Reason("invalid_card_id",400,field:"id");
            if(request.Enabled is null)return Reason("invalid_format",400,field:"enabled");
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
            if(review is null||!(review.Sender.UserId is not null?review.Sender.UserId==owner.UserId:review.Sender.Phone==owner.Phone||await db.FindWalletPhoneOwnerAsync(review.Sender.Phone,ct)==owner.UserId))return Results.NotFound();
            return Results.Ok(new{id=review.Id,amountMinor=review.AmountMinor,currency=review.Currency,recipient=review.Recipient.Name??ConversationLifecycle.MaskPhone(review.Recipient.Phone),note=review.Note,demo=true});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/transfer-reviews/{id}/acknowledge",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,MetaWhatsAppClient channel,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            var review=await db.GetTransferReviewAsync(id,ct);
            if(review is null||!(review.Sender.UserId is not null?review.Sender.UserId==owner.UserId:review.Sender.Phone==owner.Phone||await db.FindWalletPhoneOwnerAsync(review.Sender.Phone,ct)==owner.UserId))return Results.NotFound();
            return await DemoEndpoints.NotifyTransferReviewOpenedAsync(id,db,channel,ctx,ct);
        }).RequireRateLimiting("wallet-auth");
        // Existing approval page contract. Vault payments reuse these routes:
        // GET loads the quote; POST approve consumes it and fills checkout.
        routes.MapGet("/wallet/approvals/{id}",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            if(!Enabled(ctx,options.Value,db)||(!options.Value.WalletApprovalReadEnabled&&!options.Value.WalletCardVaultEnabled))return Results.NotFound();
            if(WalletSecurity.IsSplitFrontend(ctx,options.Value)&&!options.Value.WalletCardVaultEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var payment=options.Value.WalletCardVaultEnabled?await db.ReadWalletVaultPaymentAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct):null;
            if(payment is not null)
            {
                var passkeyRegistered=await db.HasWalletPasskeyAsync(owner.UserId,ct);
                var agentEnabled=await db.WalletVaultCardAgentEnabledAsync(owner.UserId,payment.CardId,ct);
                var failureLabel=WalletPaymentReasons.Label(payment.FailureReason);
                return Results.Ok(new{payment.Id,payment.MerchantId,payment.MerchantName,payment.MerchantHost,payment.AmountMinor,payment.Currency,payment.QuoteVersion,payment.Status,payment.ExpiresAt,cardId=payment.CardId,payment.Brand,payment.Last4,payment.PaymentReference,payment.ActionUrl,FallbackUrl=payment.MerchantHost=="127.0.0.1"?payment.FallbackUrl:null,payment.RequiresCvv,agentName=payment.AgentName,productName=payment.ProductName,passkeyRegistered,agentEnabled,failureReason=payment.FailureReason,failureReasonLabel=failureLabel is null?null:new{ar=failureLabel.Value.Ar,en=failureLabel.Value.En}});
            }
            if(!options.Value.WalletApprovalReadEnabled||WalletSecurity.IsSplitFrontend(ctx,options.Value))return Results.NotFound();
            var quote=await db.ReadWalletApprovalAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct);
            return quote is null?Results.NotFound():Results.Ok(new{quote.Id,quote.MerchantId,quote.MerchantName,quote.AmountMinor,quote.Currency,quote.QuoteVersion,quote.Status,quote.ExpiresAt});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/approvals/{id}/decision",async (string id,WalletApprovalDecision request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            if(!Enabled(ctx,options.Value,db)||(!options.Value.WalletApprovalReadEnabled&&!options.Value.WalletCardVaultEnabled))return Results.NotFound();
            if(WalletSecurity.IsSplitFrontend(ctx,options.Value)&&!options.Value.WalletCardVaultEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            if(options.Value.WalletCardVaultEnabled && await db.ReadWalletVaultPaymentAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct) is not null)
            {
                var vault=ctx.RequestServices.GetService<WalletVaultPaymentService>();
                if(vault is null)return Results.StatusCode(503);
                var current=await db.ReadWalletVaultPaymentAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct);
                if(current is not null && request.MerchantId==current.MerchantId && request.AmountMinor==current.AmountMinor && request.Currency==current.Currency && request.QuoteVersion==current.QuoteVersion && current.Status is "filled" or "failed" or "denied" or "expired" or "needs_customer_action" && request.Decision is "approve" or "deny")
                    return Results.Ok(ApprovalResult(current));
                if(request.Decision=="approve" && current?.Status is "pending" or "needs_cvv")
                {
                    var chosen=string.IsNullOrWhiteSpace(request.CardId)?current.CardId:request.CardId;
                    if(!await db.WalletVaultCardAgentEnabledAsync(owner.UserId,chosen,ct))
                        return Results.Json(new{error="card_not_allowed"},statusCode:400);
                    if(options.Value.WalletApprovalWebAuthnRequired)
                    {
                        if(request.Webauthn is null || request.Webauthn.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                            return Results.Json(new{error="webauthn_required"},statusCode:400);
                        var passkeys=ctx.RequestServices.GetService<WalletPasskeyService>();
                        if(passkeys is null || request.QuoteVersion is null || !await passkeys.VerifyApprovalAssertionAsync(owner.UserId,id,request.QuoteVersion,chosen,request.Webauthn.Value,ct))
                            return Results.Json(new{error="webauthn_invalid"},statusCode:400);
                    }
                    if(request.MerchantId==current.MerchantId && request.AmountMinor==current.AmountMinor && request.Currency==current.Currency && request.QuoteVersion==current.QuoteVersion)
                    {
                        if(!string.Equals(chosen,current.CardId,StringComparison.Ordinal) && !await db.SetWalletVaultPaymentCardAsync(owner.UserId,id,chosen,ct))
                            return Results.Json(new{error="card_not_allowed"},statusCode:400);
                        var chosenCard=(await db.ListWalletVaultCardsAsync(owner.UserId,ct)).FirstOrDefault(card=>card.Id==chosen);
                        if(!WalletCardVaultRules.ValidCvv(request.Cvv,chosenCard?.Brand))
                            return Results.BadRequest(new{status="invalid_cvv"});
                    }
                }
                var filled=await vault.AcceptAsync(owner.UserId,id,request,request.Cvv,ct);
                return filled is null?Results.Conflict():Results.Ok(ApprovalResult(filled));
            }
            if(!options.Value.WalletApprovalReadEnabled||WalletSecurity.IsSplitFrontend(ctx,options.Value))return Results.NotFound();
            var quote=await db.ReadWalletApprovalAsync(owner.UserId,id,DateTimeOffset.UtcNow,ct);if(quote is null)return Results.NotFound();
            return await db.DecideWalletApprovalAsync(owner.UserId,id,request,DateTimeOffset.UtcNow,ct)
                ? Results.NoContent():Results.Conflict();
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/approvals/{id}/bank-launch",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletCardVaultEnabled)return Results.NotFound();
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            var token=Token(ctx,options.Value);if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var vault=ctx.RequestServices.GetService<WalletVaultPaymentService>();
            if(vault is null)return Results.StatusCode(503);
            var launchUrl=await vault.AuthorizeBankBrowserLaunchAsync(owner.UserId,id,ct);
            return launchUrl is null?Results.Conflict():Results.Ok(new{launchUrl});
        }).RequireRateLimiting("wallet-auth");
        routes.MapGet("/wallet/approvals/{id}/bank-challenge",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            // A live browser token is minted only by the authenticated owner
            // endpoint, and may be consumed once within sixty seconds.
            ctx.Response.Headers["Referrer-Policy"]="no-referrer";
            ctx.Response.Headers["X-Content-Type-Options"]="nosniff";
            if(!options.Value.WalletCardVaultEnabled||!options.Value.WalletAuthEnabled||!db.HasDurableWebhookInbox)return Results.NotFound();
            var vault=ctx.RequestServices.GetService<WalletVaultPaymentService>();
            if(vault is null)return Results.StatusCode(503);
            var launch=await vault.TakeBankLaunchAsync(id,ctx.Request.Query["token"].ToString(),ct);
            if(launch is null)return Results.Conflict();
            // A validated CReq is opaque base64url protocol data, not a PAN.
            // The old digit-stripping Luhn heuristic produces false positives on
            // encoded requests. Validate the decoded 3DS structure instead.
            var isolated=WalletCardVaultRules.IsIsolatedTestCheckout(launch.Url,"127.0.0.1",options.Value);
            if(isolated ? (VaultCardCrypto.ContainsCardSecret(launch.Url)||launch.Fields.Values.Any(VaultCardCrypto.ContainsCardSecret))
                : !LiveCheckoutPolicy.IsApprovedBankLaunch(launch,options.Value.WalletBankChallengeHosts))return Results.Conflict();
             if(launch.Method=="GET")return Results.Redirect(launch.Url);
            var origin=Uri.TryCreate(launch.Url,UriKind.Absolute,out var acs)?acs.GetLeftPart(UriPartial.Authority):"'none'";
            ctx.Response.Headers.ContentSecurityPolicy=$"default-src 'none'; script-src 'unsafe-inline'; form-action {origin}; base-uri 'none'; frame-ancestors 'none'";
            var inputs=string.Concat(launch.Fields.Select(f=>$"<input type=\"hidden\" name=\"{System.Net.WebUtility.HtmlEncode(f.Key)}\" value=\"{System.Net.WebUtility.HtmlEncode(f.Value)}\">"));
            var html=$"<!doctype html><html><body><form method=\"post\" action=\"{System.Net.WebUtility.HtmlEncode(launch.Url)}\">{inputs}</form><script>document.forms[0].submit()</script></body></html>";
            return Results.Content(html,"text/html; charset=utf-8");
        }).RequireRateLimiting("wallet-auth");
        routes.MapGet("/wallet/approvals/{id}/challenge",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletCardVaultEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(token is null)return Results.Unauthorized();
            var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var vault=ctx.RequestServices.GetService<WalletVaultPaymentService>();
            if(vault is null)return Results.StatusCode(503);
            var challenge=await vault.ReadChallengeAsync(owner.UserId,id,ct);
            return challenge is null?Results.NotFound():Results.Ok(new{challenge.Type,challenge.Prompt,challenge.Fields,screenshotDataUrl=challenge.ScreenshotDataUrl});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/wallet/approvals/{id}/challenge",async (string id,WalletChallengeInput request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!Enabled(ctx,options.Value,db)||!options.Value.WalletCardVaultEnabled)return Results.NotFound();
            var token=Token(ctx,options.Value);if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            var owner=await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct);if(owner is null)return Results.Unauthorized();
            var vault=ctx.RequestServices.GetService<WalletVaultPaymentService>();
            if(vault is null)return Results.StatusCode(503);
            var payment=await vault.ContinueChallengeAsync(owner.UserId,id,request.Code,request.Fields,ct);
            return payment is null?Results.Conflict():Results.Ok(new{payment.Id,payment.Status,payment.PaymentReference,payment.Brand,payment.Last4,payment.ActionUrl});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/profile/deletion",async (WalletDeletionConfirmation request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(request.Confirmed!=true)return Reason("confirmation_required",400);
            if(await db.ReadWalletSessionAsync(token!,DateTimeOffset.UtcNow,ct) is null)return Reason("session_expired",401);
            // Must NOT accept a deletion promise when any associated processor
            // cannot actually erase and suppress access. Not enabled in POC.
            if(!options.Value.WalletAccountDeletionEnabled||ctx.RequestServices.GetService<IWalletAccountErasureCoordinator>() is not {IsReady:true})
                return Reason("service_unavailable",503);
            var result=await db.RequestWalletDeletionAsync(token!,DateTimeOffset.UtcNow,ct);
            if(result.Status=="reauthentication_required")return Reason(result.Status,409);
            if(result.Status!="deletion_pending")return Reason(result.Status,401);
            if(!WalletSecurity.IsSplitFrontend(ctx,options.Value))
                ctx.Response.Cookies.Delete(Cookie,new CookieOptions{Secure=true,HttpOnly=true,SameSite=SameSiteMode.Strict,Path="/"});
            return Results.Ok(new{status=result.Status,deadline=result.Deadline});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/auth/deletion/restore",async (WalletDeletionConfirmation request,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>{
            ctx.Response.Headers.CacheControl="no-store";var token=Token(ctx,options.Value);
            if(!Enabled(ctx,options.Value,db))return Results.StatusCode(503);
            if(!Csrf(ctx,options.Value,token))return Results.StatusCode(403);
            if(request.Confirmed!=true)return Reason("confirmation_required",400);
            var split=WalletSecurity.IsSplitFrontend(ctx,options.Value);var next=ConversationStore.NewWalletToken();
            var result=await db.RestoreWalletDeletionAsync(token!,next,DateTimeOffset.UtcNow,split,ct);
            if(result.Status=="deletion_expired")return Reason(result.Status,410);
            if(result.Status!="verified")return Reason(result.Status,401);
            if(split)return Results.Ok(new{status="verified",sessionToken=next});
            SetCookie(ctx,next,WalletSecurity.SessionLifetime);return Results.Ok(new{status="verified"});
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
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletDeletionConfirmation(bool? Confirmed);
    public sealed record WalletRegistration(string? FullName,string? Email,bool? AcceptedTerms,string? LegalVersion,string? Phone=null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardInput(string? Fixture);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardRemoval(string? Id);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardNickname([property:JsonRequired] string? Nickname);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WalletTestCardAgentPreference(string? Id, bool? Enabled);
    public sealed record WalletPhone(string? Phone,string? Email=null,string? Language=null,bool? Signup=null);
    public sealed record WalletPhoneLink(string? Phone);
    public sealed record WalletCheck(string? Email=null,string? Phone=null);
    public sealed record WalletChallenge(string? ChallengeId,string? Language=null);
    public sealed record WalletVerification(string? ChallengeId,string? Code);
    public sealed record WalletEmailChange(string? Email,string? Language=null);
    public sealed record WalletProfilePatch(string? FullName,WalletAvatar? Avatar);
}

