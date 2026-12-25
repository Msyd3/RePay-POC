using RePay.WhatsAppPoc.Services;
using Microsoft.AspNetCore.Http;

internal static class WalletSecurityChecks
{
    public static async Task RunAsync(ConversationStore db,string owner,string phone,Action<bool,string> check)
    {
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
        // For the isolated test database, exhaust the durable shared quota with
        // different phones. No actual SMS transport is used in this check.
        var paidTime=now.AddYears(1);
        bool allPaidSlots=true;
        for(int i=0;i<WalletSecurity.SmsSendsPerHour;i++)
            allPaidSlots &= await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),"9665"+(i+10000000).ToString(),ConversationStore.NewWalletToken(),"123456",paidTime,default,limitPaidSms:true);
        check(allPaidSlots,"Paid SMS quota accepts all slots before limit");
        check(!await db.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),"966599999999",ConversationStore.NewWalletToken(),"123456",paidTime,default,limitPaidSms:true),"Shared paid SMS quota blocks rotation across unrelated phones");
    }
}
