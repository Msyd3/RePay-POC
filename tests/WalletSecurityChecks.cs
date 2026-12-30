using RePay.WhatsAppPoc.Services;
using Microsoft.AspNetCore.Http;

internal static class WalletSecurityChecks
{
    public static async Task RunAsync(ConversationStore db,string owner,string phone,Action<bool,string> check)
    {
        await WalletSubscriptionChecks.RunAsync(db,owner,check);
        await WalletCardNicknameChecks.RunAsync(db,owner,check);
        var now=new DateTimeOffset(2031,1,1,11,0,0,TimeSpan.Zero);
        var browser=ConversationStore.NewWalletToken();
        var session=ConversationStore.NewWalletToken();
        var challenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(challenge,phone,browser,"123456",now,default),"Create new quota-window OTP");
        check(await db.VerifyWalletChallengeAsync(challenge,browser,"123456",session,now,default),"Authenticate test wallet");
        check(WalletSecurity.SessionLifetime==TimeSpan.FromDays(30)&&WalletSecurity.SplitSessionLifetime==TimeSpan.FromDays(30),"Session lifetime is one month in both modes");
        check(await db.ReadWalletSessionAsync(session,now.AddDays(29),default) is not null,"Session still valid after 29 days");
        check(await db.ReadWalletSessionAsync(session,now.AddDays(31),default) is null,"Session expired after 30 days rejected");
        for(int i=1;i<WalletSecurity.OtpSendsPerHour;i++)
            check(await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),phone,browser,"123456",now.AddMinutes(i),default),"OTP quota slot");
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),phone,ConversationStore.NewWalletToken(),"123456",now.AddMinutes(10),default),"Durable per-phone hourly OTP quota blocks browser rotation");

        var q=await db.CreateWalletApprovalAsync(owner,"merchant_demo","Test merchant",24900,"SAR",now,TimeSpan.FromMinutes(5),default);
        var request=new WalletApprovalDecision(q.MerchantId,q.AmountMinor,q.Currency,q.QuoteVersion,"approve");
        string other=Guid.NewGuid().ToString("D");
        check(await db.ReadWalletApprovalAsync(other,q.Id,now,default) is null,"Cross-account approval read rejected");
        check(!await db.DecideWalletApprovalAsync(other,q.Id,request,now,default),"Cross-account decision rejected");
        check(!await db.ConsumeWalletApprovalAsync(owner,q.Id,request,now,default),"Pending approval cannot be consumed");
        check(!await db.DecideWalletApprovalAsync(owner,q.Id,request with {AmountMinor=q.AmountMinor+1},now,default),"Changed amount requires new approval");
        check(!await db.DecideWalletApprovalAsync(owner,q.Id,request with {MerchantId="other_merchant"},now,default),"Changed merchant requires new approval");
        check(!await db.DecideWalletApprovalAsync(owner,q.Id,request with {Currency="USD"},now,default),"Changed currency requires new approval");
        check(!await db.DecideWalletApprovalAsync(owner,q.Id,request with {QuoteVersion=Guid.NewGuid().ToString("N")},now,default),"Stale quote rejected");
        check(await db.DecideWalletApprovalAsync(owner,q.Id,request,now,default),"Exact quote can be approved");
        check(!await db.DecideWalletApprovalAsync(owner,q.Id,request,now,default),"Second decision rejected");
        var replay=await Task.WhenAll(db.ConsumeWalletApprovalAsync(owner,q.Id,request,now,default),db.ConsumeWalletApprovalAsync(owner,q.Id,request,now,default));
        check(replay.Count(x=>x)==1,"Concurrent execution reservation can succeed only once");
        check((await db.ReadWalletApprovalAsync(owner,q.Id,now,default))?.Status=="consumed","Reservation is not a paid receipt");
        var denied=await db.CreateWalletApprovalAsync(owner,"merchant_demo","Test merchant",24900,"SAR",now,TimeSpan.FromMinutes(5),default);
        var deniedRequest=request with {QuoteVersion=denied.QuoteVersion,Decision="deny"};
        check(await db.DecideWalletApprovalAsync(owner,denied.Id,deniedRequest,now,default),"Customer denial recorded");
        check(!await db.ConsumeWalletApprovalAsync(owner,denied.Id,deniedRequest,now,default),"Denied approval cannot execute");
        var expired=await db.CreateWalletApprovalAsync(owner,"merchant_demo","Test merchant",24900,"SAR",now,TimeSpan.FromMinutes(5),default);
        check(!await db.DecideWalletApprovalAsync(owner,expired.Id,request with {QuoteVersion=expired.QuoteVersion},now.AddMinutes(5),default),"Expired approval rejected");

        var http=new DefaultHttpContext();http.Request.Host=new HostString("wallet.repay.sa");
        var opts=new RePayOptions();
        check(WalletSecurity.IsWalletHost(http,opts),"Exact wallet host recognized");
        WalletSecurity.ApplyHeaders(http,opts);
        check(http.Response.Headers["Content-Security-Policy"].ToString().Contains("frame-ancestors 'none'") &&
            http.Response.Headers.CacheControl.ToString().Contains("no-store"),"Wallet response headers prevent embedding and caching");
        http.Request.Host=new HostString("wallet.repay.sa.attacker.example");
        check(!WalletSecurity.IsWalletHost(http,opts),"Attacker-controlled host not accepted");
        var split=new RePayOptions{WalletAuthEnabled=true,WalletSplitFrontendEnabled=true};
        http.Request.Host=new HostString("repay-whatsapp-gateway-xtnyng.tarout.app");
        http.Request.Headers.Origin="https://wallet.repay.sa";
        http.Request.Headers.Authorization="Bearer "+browser;
        check(WalletSecurity.IsSplitFrontend(http,split)&&WalletSecurity.ReadWalletToken(http,split)==browser,"Split pilot accepts explicit valid bearer only from configured origin and host");
        http.Request.Headers.Origin="https://wallet.repay.sa.attacker.example";
        check(!WalletSecurity.IsSplitFrontend(http,split)&&WalletSecurity.ReadWalletToken(http,split) is null,"Lookalike origin rejected");
        http.Request.Headers.Origin="https://wallet.repay.sa";
        http.Request.Headers.Authorization="";
        http.Request.Headers.Cookie=WalletSecurity.Cookie+"="+browser;
        check(WalletSecurity.ReadWalletToken(http,split) is null,"Split frontend never accepts ambient cookies");
        check(!WalletSecurity.IsLegacyPreviewAllowed(new RePayOptions{WalletAuthEnabled=true}),"Legacy masked route disabled at authenticated cutover");
        check(new RePayOptionsValidator().Validate(null,new RePayOptions{WalletAuthEnabled=true}).Failed,"Auth cannot start without durable database");
        var validator=new RePayOptionsValidator();
        check(validator.Validate(null,new RePayOptions {WalletAuthEnabled=true,WalletOtpProvider="bevatel",DatabaseConnectionString="test-db"}).Failed,"Bevatel enable requires key and sender");
        check(validator.Validate(null,new RePayOptions {WalletAuthEnabled=true,WalletOtpProvider="bevatel",DatabaseConnectionString="test-db",WalletBevatelApiKey="test-only-credential",WalletBevatelSenderId="RePayTest"}).Succeeded,"Bevatel authentication does not depend on Meta credentials");
        check(validator.Validate(null,new RePayOptions {WalletAuthEnabled=true,WalletEmailOtpEnabled=true,DatabaseConnectionString="test-db"}).Failed,"Email OTP enable requires Resend key");
        check(validator.Validate(null,new RePayOptions {WalletAuthEnabled=true,WalletEmailOtpEnabled=true,DatabaseConnectionString="test-db",WalletResendApiKey="test-only-resend-key"}).Succeeded,"Email OTP is independent of SMS provider selection");
        // Email-first identity: canonical email, email-only signup/login,
        // registration bound to the proven email, unverified phone claims
        // nothing, and Saudi phone linking requires the SMS code.
        check(WalletRegistrationName.TryValidateEmail("  Foo.Bar@Example.COM ",out var canonicalCheck)&&canonicalCheck=="foo.bar@example.com","Email canonical form lowercases the whole address");
        check(await db.HasLinkedWalletPhoneAsync(phone,default),"Legacy phone identity is linked (backfill or phone verify)");
        var emailBase=now.AddDays(40);
        var signupEmail="person-"+Guid.NewGuid().ToString("N")+"@example.com";
        var emailBrowser=ConversationStore.NewWalletToken();
        var emailSession=ConversationStore.NewWalletToken();
        var emailChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(emailChallenge,ConversationStore.EmailChallengeKey(signupEmail),emailBrowser,"123456",emailBase,default,limitPaidEmail:true),"Email signup challenge keyed by email sentinel");
        check(await db.MarkWalletEmailAcceptedAsync(emailChallenge,emailBrowser,signupEmail,default),"Email challenge acceptance recorded");
        check(await db.VerifyWalletChallengeDetailedAsync(emailChallenge,emailBrowser,"123456",emailSession,emailBase,default,requireSmsAcceptance:true)=="ok","Email-only signup verifies without any phone");
        var emailOwner=await db.ReadWalletSessionAsync(emailSession,emailBase,default);
        check(emailOwner is not null&&emailOwner.Phone==ConversationStore.EmailChallengeKey(signupEmail),"Email-only identity carries the sentinel and claims no phone");
        var emailProfile=await db.ReadWalletProfileAsync(emailOwner!,default);
        check(emailProfile is {RegistrationRequired:true,Phone:null}&&emailProfile.Email==signupEmail,"Email-only profile shows verified email and null phone");
        check(await db.CompleteWalletRegistrationDetailedAsync(emailOwner!,emailSession,"سالم أحمد","other-"+signupEmail,"test-doc-v1",default)=="email_mismatch","Registration with a different email than proven is rejected");
        check((await db.ReadWalletProfileAsync(emailOwner!,default))?.RegistrationRequired==true,"Email mismatch does not register the account");
        check(await db.CompleteWalletRegistrationDetailedAsync(emailOwner!,emailSession,"سالم أحمد",signupEmail.ToUpperInvariant(),"test-doc-v1",default)=="ok","Registration accepts the proven email in any case");
        emailProfile=await db.ReadWalletProfileAsync(emailOwner!,default);
        check(emailProfile is {RegistrationRequired:false,Phone:null}&&emailProfile.Email==signupEmail,"Registered email-only profile has email and null phone");
        check(await db.CompleteWalletRegistrationDetailedAsync(emailOwner!,emailSession,"سالم أحمد",signupEmail,"test-doc-v1",default)=="ok","Registration retry with own email is idempotent");
        check(await db.CompleteWalletRegistrationDetailedAsync(emailOwner!,emailSession,"سالم أحمد","other-"+signupEmail,"test-doc-v1",default)=="email_mismatch","Registration retry cannot substitute another email");
        check(await db.CompleteWalletRegistrationDetailedAsync(emailOwner!,emailSession,"سالم أحمد",null,"test-doc-v1",default)=="ok","Registration retry without email is idempotent");
        var typedPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        check(!await db.HasWalletIdentityAsync(typedPhone,default)&&!await db.HasLinkedWalletPhoneAsync(typedPhone,default),"Unverified typed phone is neither linked nor loginable");
        // Email login resolves the same account.
        var loginBrowser=ConversationStore.NewWalletToken();
        var loginSession=ConversationStore.NewWalletToken();
        var loginChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(loginChallenge,ConversationStore.EmailChallengeKey(signupEmail),loginBrowser,"654321",emailBase.AddMinutes(2),default,limitPaidEmail:true),"Email login challenge created");
        check(await db.MarkWalletEmailAcceptedAsync(loginChallenge,loginBrowser,signupEmail,default),"Email login acceptance recorded");
        check(await db.VerifyWalletChallengeAsync(loginChallenge,loginBrowser,"654321",loginSession,emailBase.AddMinutes(2),default,requireSmsAcceptance:true),"Email login verifies");
        var loginOwner=await db.ReadWalletSessionAsync(loginSession,emailBase.AddMinutes(2),default);
        check(loginOwner?.UserId==emailOwner!.UserId,"Email login returns the same account");
        // Phone linking: wrong SMS code links nothing, right code links,
        // and the linked phone then signs into the same account.
        var linkChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(linkChallenge,typedPhone,loginSession,"112233",emailBase.AddMinutes(4),default,limitPaidSms:true),"Phone link SMS challenge created");
        check(await db.MarkWalletSmsAcceptedAsync(linkChallenge,loginSession,default),"Phone link SMS acceptance recorded");
        check(await db.VerifyWalletPhoneLinkAsync(loginOwner!,linkChallenge,loginSession,"000000",emailBase.AddMinutes(4),default,requireSmsAcceptance:true)=="invalid_code","Wrong phone-link code is invalid_code");
        check(!await db.HasLinkedWalletPhoneAsync(typedPhone,default),"Wrong phone-link code links nothing");
        check(await db.VerifyWalletPhoneLinkAsync(loginOwner!,linkChallenge,loginSession,"112233",emailBase.AddMinutes(4),default,requireSmsAcceptance:true)=="ok","Correct SMS code links the Saudi phone");
        check(await db.HasLinkedWalletPhoneAsync(typedPhone,default)&&await db.HasWalletIdentityAsync(typedPhone,default),"Linked phone becomes loginable");
        check((await db.ReadWalletProfileAsync(loginOwner!,default))?.Phone==ConversationLifecycle.MaskPhone(typedPhone),"Profile shows the masked linked phone");
        var phoneBrowser=ConversationStore.NewWalletToken();
        var phoneSession=ConversationStore.NewWalletToken();
        var phoneChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(phoneChallenge,typedPhone,phoneBrowser,"445566",emailBase.AddMinutes(6),default,limitPaidSms:true),"Linked phone login challenge created");
        check(await db.MarkWalletSmsAcceptedAsync(phoneChallenge,phoneBrowser,default),"Linked phone SMS acceptance recorded");
        check(await db.VerifyWalletChallengeAsync(phoneChallenge,phoneBrowser,"445566",phoneSession,emailBase.AddMinutes(6),default,requireSmsAcceptance:true),"Linked phone login verifies");
        check((await db.ReadWalletSessionAsync(phoneSession,emailBase.AddMinutes(6),default))?.UserId==emailOwner.UserId,"Phone login returns the email-first account, not a new identity");
        // A second account cannot link a phone that is already linked.
        var rivalEmail="rival-"+Guid.NewGuid().ToString("N")+"@example.com";
        var rivalBrowser=ConversationStore.NewWalletToken();
        var rivalSession=ConversationStore.NewWalletToken();
        var rivalChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(rivalChallenge,ConversationStore.EmailChallengeKey(rivalEmail),rivalBrowser,"123456",emailBase.AddMinutes(8),default,limitPaidEmail:true),"Rival email challenge created");
        check(await db.MarkWalletEmailAcceptedAsync(rivalChallenge,rivalBrowser,rivalEmail,default),"Rival email acceptance recorded");
        check(await db.VerifyWalletChallengeAsync(rivalChallenge,rivalBrowser,"123456",rivalSession,emailBase.AddMinutes(8),default,requireSmsAcceptance:true),"Rival email signup verifies");
        var rivalOwner=await db.ReadWalletSessionAsync(rivalSession,emailBase.AddMinutes(8),default);
        var rivalLink=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(rivalLink,typedPhone,rivalSession,"778899",emailBase.AddMinutes(10),default,limitPaidSms:true),"Rival phone-link challenge created");
        check(await db.MarkWalletSmsAcceptedAsync(rivalLink,rivalSession,default),"Rival phone-link SMS acceptance recorded");
        check(await db.VerifyWalletPhoneLinkAsync(rivalOwner!,rivalLink,rivalSession,"778899",emailBase.AddMinutes(10),default,requireSmsAcceptance:true)=="conflict","Linking another account's phone conflicts even with the code");
        check(await db.FindWalletPhoneOwnerAsync(typedPhone,default)==emailOwner.UserId,"Phone remains linked to its original account");
        // Verified email and verified phone are immutable.
        check(emailProfile is {EmailVerified:true},"Profile reports the signup email as verified");
        check(await db.GetVerifiedWalletEmailAsync(emailOwner.UserId,default)==signupEmail,"Verified email lookup returns the proven address");
        check(await db.GetVerifiedWalletPhoneAsync(loginOwner!,default)==typedPhone,"Verified phone lookup returns the linked number");
        var changeEmail="changed-"+Guid.NewGuid().ToString("N")+"@example.com";
        var changeChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(changeChallenge,ConversationStore.EmailChallengeKey(changeEmail),loginSession,"135790",emailBase.AddMinutes(11),default,limitPaidEmail:true),"Email-change challenge created for immutability check");
        check(await db.MarkWalletEmailAcceptedAsync(changeChallenge,loginSession,changeEmail,default),"Email-change acceptance recorded");
        check(await db.VerifyWalletEmailChangeAsync(loginOwner!,changeChallenge,loginSession,"135790",emailBase.AddMinutes(11),default)=="email_verified","Verified email cannot be changed even with the new code");
        check((await db.ReadWalletProfileAsync(loginOwner!,default))?.Email==signupEmail,"Email unchanged after blocked change");
        var otherPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var relinkChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(relinkChallenge,otherPhone,loginSession,"246801",emailBase.AddMinutes(11),default,limitPaidSms:true),"Phone-change challenge created for immutability check");
        check(await db.MarkWalletSmsAcceptedAsync(relinkChallenge,loginSession,default),"Phone-change SMS acceptance recorded");
        check(await db.VerifyWalletPhoneLinkAsync(loginOwner!,relinkChallenge,loginSession,"246801",emailBase.AddMinutes(11),default,requireSmsAcceptance:true)=="phone_verified","Verified phone cannot be changed even with the new code");
        check(await db.FindWalletPhoneOwnerAsync(typedPhone,default)==emailOwner.UserId&&!await db.HasLinkedWalletPhoneAsync(otherPhone,default),"Phone unchanged after blocked change");
        // Pending phone: typed at signup, displayed but not loginable.
        // An independently authenticated owner may activate in Profile.
        var pendingEmail="pending-"+Guid.NewGuid().ToString("N")+"@example.com";
        var pendingPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        var pendingBrowser=ConversationStore.NewWalletToken();
        var pendingSession=ConversationStore.NewWalletToken();
        var pendingChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(pendingChallenge,ConversationStore.EmailChallengeKey(pendingEmail),pendingBrowser,"123456",emailBase.AddMinutes(12),default,limitPaidEmail:true),"Pending-phone signup email challenge created");
        check(await db.MarkWalletEmailAcceptedAsync(pendingChallenge,pendingBrowser,pendingEmail,default,pendingPhone),"Signup phone rides on the email challenge");
        check(await db.VerifyWalletChallengeAsync(pendingChallenge,pendingBrowser,"123456",pendingSession,emailBase.AddMinutes(12),default,requireSmsAcceptance:true),"Pending-phone signup verifies by email");
        var pendingOwner=await db.ReadWalletSessionAsync(pendingSession,emailBase.AddMinutes(12),default);
        var pendingProfile=await db.ReadWalletProfileAsync(pendingOwner!,default);
        check(pendingProfile is {PhoneVerified:false}&&pendingProfile.PendingPhone=="+"+pendingPhone,"Profile shows pending phone unverified");
        check(!await db.HasLinkedWalletPhoneAsync(pendingPhone,default)&&await db.FindWalletPhoneOwnerAsync(pendingPhone,default) is null,"Pending phone is not linked or identity yet");
        check(await db.FindPendingWalletPhoneOwnerAsync(pendingPhone,default)==pendingOwner!.UserId,"Pending phone reservation belongs to its signup account, not as login authority");
        check(await db.CompleteWalletRegistrationDetailedAsync(pendingOwner,pendingSession,"سالم أحمد",pendingEmail,"test-doc-v1",default)=="ok","Pending-phone account registers");
        pendingProfile=await db.ReadWalletProfileAsync(pendingOwner,default);
        check(pendingProfile?.PendingPhone=="+"+pendingPhone&&pendingProfile.PhoneVerified==false,"Pending phone survives registration");
        check(!await db.SavePendingWalletPhoneAsync(rivalOwner!.UserId,pendingPhone,default),"Pending/unactivated phone cannot be saved on a second account");
        check(await db.FindPendingWalletPhoneOwnerAsync(pendingPhone,default)==pendingOwner.UserId,"Pending phone still belongs only to its signup account");
        var memoji=pendingProfile?.Avatar?.Id;
        check(memoji is not null&&Enumerable.Range(1,10).Select(i=>$"remoji-{i:00}").Contains(memoji),"New user gets a random memoji");
        check((await db.ReadWalletProfileAsync(pendingOwner,default))?.Avatar?.Id==memoji,"Memoji is saved permanently, not re-rolled");
        check((await db.ReadWalletProfileAsync(emailOwner!,default))?.Avatar is not null,"Existing user without memoji gets one assigned");
        var smsBrowser=ConversationStore.NewWalletToken();
        var smsSession=ConversationStore.NewWalletToken();
        var smsChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(smsChallenge,pendingPhone,smsBrowser,"998877",emailBase.AddMinutes(14),default,limitPaidSms:true),"Fixture simulates outstanding old pending-phone login challenge");
        check(await db.MarkWalletSmsAcceptedAsync(smsChallenge,smsBrowser,default),"Old pending phone SMS acceptance recorded");
        check(await db.VerifyWalletChallengeAsync(smsChallenge,smsBrowser,"000000",smsSession,emailBase.AddMinutes(14),default,requireSmsAcceptance:true)==false,"Wrong SMS code does not log in pending phone");
        check(!await db.HasLinkedWalletPhoneAsync(pendingPhone,default),"Wrong SMS code links nothing");
        check(await db.VerifyWalletChallengeDetailedAsync(smsChallenge,smsBrowser,"998877",smsSession,emailBase.AddMinutes(14),default,requireSmsAcceptance:true)=="phone_verification_required","Even a correct stale OTP for a pending phone has no account login authority");
        check(await db.ReadWalletSessionAsync(smsSession,emailBase.AddMinutes(14),default) is null&&!await db.HasLinkedWalletPhoneAsync(pendingPhone,default),"No session minted and no linked credential from pending-only challenge");
        check(await db.FindPendingWalletPhoneOwnerAsync(pendingPhone,default)==pendingOwner.UserId,"Pending reservation retained without reassignment");
        var activateChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(activateChallenge,pendingPhone,pendingSession,"778899",emailBase.AddMinutes(14),default,limitPaidSms:true),"Authenticated email owner requests activation");
        check(await db.MarkWalletSmsAcceptedAsync(activateChallenge,pendingSession,default),"Activation SMS acceptance recorded");
        check(await db.VerifyWalletPhoneLinkAsync(pendingOwner,activateChallenge,pendingSession,"000000",emailBase.AddMinutes(14),default,requireSmsAcceptance:true)=="invalid_code","Wrong activation OTP does not link");
        check(await db.VerifyWalletPhoneLinkAsync(pendingOwner,activateChallenge,pendingSession,"778899",emailBase.AddMinutes(14),default,requireSmsAcceptance:true)=="ok","Existing verified email session can independently activate pending phone");
        pendingProfile=await db.ReadWalletProfileAsync(pendingOwner,default);
        check(pendingProfile is {PhoneVerified:true,PendingPhone:null}&&pendingProfile.Phone==ConversationLifecycle.MaskPhone(pendingPhone),"Profile shows verified phone, pending cleared");
        var activatedLogin=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(activatedLogin,pendingPhone,smsBrowser,"445566",emailBase.AddMinutes(15),default,limitPaidSms:true),"Established newly linked phone now requests login");
        check(await db.MarkWalletSmsAcceptedAsync(activatedLogin,smsBrowser,default),"Linked phone login SMS accepted");
        check(await db.VerifyWalletChallengeAsync(activatedLogin,smsBrowser,"445566",smsSession,emailBase.AddMinutes(15),default,requireSmsAcceptance:true),"Established linked phone signs in");
        check((await db.ReadWalletSessionAsync(smsSession,emailBase.AddMinutes(15),default))?.UserId==pendingOwner.UserId,"Linked phone login returns original email account");
        // Concurrent pending claim (add-phone path, non-Saudi number): two
        // accounts race for the same number, exactly one saves it pending.
        var addEmail="addphone-"+Guid.NewGuid().ToString("N")+"@example.com";
        var addBrowser=ConversationStore.NewWalletToken();var addSession=ConversationStore.NewWalletToken();var addChallenge=ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(addChallenge,ConversationStore.EmailChallengeKey(addEmail),addBrowser,"123456",emailBase.AddMinutes(15),default,limitPaidEmail:true),"Add-phone account email challenge created");
        check(await db.MarkWalletEmailAcceptedAsync(addChallenge,addBrowser,addEmail,default),"Add-phone account email acceptance recorded");
        check(await db.VerifyWalletChallengeAsync(addChallenge,addBrowser,"123456",addSession,emailBase.AddMinutes(15),default,requireSmsAcceptance:true),"Add-phone account verifies by email with no phone");
        var addOwner=await db.ReadWalletSessionAsync(addSession,emailBase.AddMinutes(15),default);
        check((await db.ReadWalletProfileAsync(addOwner!,default)) is {Phone:null,PendingPhone:null},"New account can start with no phone at all");
        var racePhone="9715"+Random.Shared.Next(10000000,99999999).ToString();
        var raceResults=await Task.WhenAll(db.SavePendingWalletPhoneAsync(rivalOwner.UserId,racePhone,default),db.SavePendingWalletPhoneAsync(addOwner!.UserId,racePhone,default));
        check(raceResults.Count(won=>won)==1,"Concurrent pending claim of one number has exactly one winner");
        var raceWinner=raceResults[0]?rivalOwner:addOwner;var raceLoser=raceResults[0]?addOwner:rivalOwner;
        check(await db.FindPendingWalletPhoneOwnerAsync(racePhone,default)==raceWinner.UserId,"Race winner owns the pending number");
        check(!await db.SavePendingWalletPhoneAsync(raceLoser.UserId,racePhone,default),"Race loser still cannot save the same pending number");
        check((await db.ReadWalletProfileAsync(raceWinner,default))?.PendingPhone=="+"+racePhone,"Added non-Saudi number is saved pending on the winner profile");
        check(!await db.HasLinkedWalletPhoneAsync(racePhone,default),"Non-Saudi pending number is not linked or loginable");
        var unknownPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
        check(await db.FindPendingWalletPhoneOwnerAsync(unknownPhone,default) is null&&!await db.HasWalletIdentityAsync(unknownPhone,default),"Unknown Saudi number has no account or pending claim");
        // For the isolated test database, exhaust the durable shared quota with
        // different phones. No actual SMS transport is used in this check.
        var paidTime=now.AddYears(1);
        bool allPaidSlots=true;
        for(int i=0;i<WalletSecurity.SmsSendsPerHour;i++)
            allPaidSlots &= await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),"9665"+(i+10000000).ToString(),ConversationStore.NewWalletToken(),"123456",paidTime,default,limitPaidSms:true);
        check(allPaidSlots,"Paid SMS quota accepts all slots before limit");
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),"966599999999",ConversationStore.NewWalletToken(),"123456",paidTime,default,limitPaidSms:true),"Shared paid SMS quota blocks rotation across unrelated phones");
        // Email-only quota batching must keep atomic, durable behavior. No
        // transport is called. All dates, addresses and codes are synthetic.
        var mailTime=paidTime.AddDays(1);
        var mailName="quota-"+Guid.NewGuid().ToString("N");
        var mailKey=ConversationStore.EmailChallengeKey(mailName+"@example.com");
        var mailBrowser=ConversationStore.NewWalletToken();
        string lastAllowed="";
        for(int i=0;i<WalletSecurity.OtpSendsPerHour;i++)
        {
            lastAllowed=ConversationStore.NewWalletToken();
            check(await db.CreateWalletChallengeAsync(lastAllowed,mailKey,mailBrowser,"123456",mailTime.AddMinutes(i),default,limitPaidEmail:true),"Email quota batch accepts one per-email slot");
        }
        var blockedMailTime=mailTime.AddMinutes(WalletSecurity.OtpSendsPerHour);
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),mailKey,ConversationStore.NewWalletToken(),"123456",blockedMailTime,default,limitPaidEmail:true),"Batched email per-address limit blocks browser rotation");
        check(await db.CurrentWalletChallengeAsync(mailKey,mailBrowser,blockedMailTime,default)==lastAllowed,"Failed batch preserves the earlier email challenge");
        bool allMailSlots=true;
        for(int i=WalletSecurity.OtpSendsPerHour;i<WalletSecurity.SmsSendsPerHour;i++)
            allMailSlots &= await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),ConversationStore.EmailChallengeKey(mailName+"-"+i+"@example.com"),ConversationStore.NewWalletToken(),"123456",blockedMailTime,default,limitPaidEmail:true);
        check(allMailSlots,"A failed per-email batch consumed no shared email quota");
        var mailOverflow=ConversationStore.EmailChallengeKey(mailName+"-overflow@example.com");
        var overflowBrowser=ConversationStore.NewWalletToken();
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),mailOverflow,overflowBrowser,"123456",blockedMailTime,default,limitPaidEmail:true),"Batched global email hourly limit blocks unrelated addresses");
        check(await db.CurrentWalletChallengeAsync(mailOverflow,overflowBrowser,blockedMailTime,default) is null,"Shared quota rejection leaves no new challenge");
        var nextMailHour=mailTime.AddHours(1);
        bool allNewMailSlots=true;
        for(int i=0;i<WalletSecurity.OtpSendsPerDay;i++)
        {
            var slot=nextMailHour.AddHours(i/WalletSecurity.OtpSendsPerHour).AddMinutes(i%WalletSecurity.OtpSendsPerHour);
            allNewMailSlots &= await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),mailOverflow,overflowBrowser,"123456",slot,default,limitPaidEmail:true);
        }
        check(allNewMailSlots,"Blocked global email batch leaves the full per-address daily quota untouched");
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),mailOverflow,overflowBrowser,"123456",nextMailHour.AddHours(4),default,limitPaidEmail:true),"Batched per-address daily quota remains enforced");

    }
}
