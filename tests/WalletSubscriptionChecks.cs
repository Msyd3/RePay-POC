using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

internal static class WalletSubscriptionChecks
{
    internal static async Task RunAsync(ConversationStore db,string owner,Action<bool,string> check)
    {
        var today=new DateOnly(2027,1,1);
        var input=new WalletSubscriptionInput("netflix","Netflix",3500,"SAR","monthly","2027-01-01","2027-01-07",null);
        check(WalletSubscriptionValidator.TryValidate(input,today,out var data,out _),"Subscription validates exact ISO currency and dates");
        check(WalletSubscriptionValidator.TryValidate(input with {ServiceId=null,StartedDate=null,AmountMinor=0},today,out var free,out _)&&free!.StartedDate=="2027-01-01","Manual free subscription, start date defaults in Riyadh");
        check(WalletSubscriptionValidator.TryValidate(input with {TrialEndDate="2027-01-07",Currency="KWD"},today,out _,out _),"Trial ends on next charge; supports 3-decimal currencies");
        check(!WalletSubscriptionValidator.TryValidate(input with {Currency="XXX"},today,out _,out var currencyField)&&currencyField=="currency","Unknown/non-transactional currency rejected");
        check(!WalletSubscriptionValidator.TryValidate(input with {AmountMinor=-1},today,out _,out _)
            &&!WalletSubscriptionValidator.TryValidate(input with {AmountMinor=1_000_000_000},today,out _,out _),"Negative and excessive amounts rejected");
        check(!WalletSubscriptionValidator.TryValidate(input with {NextPaymentDate="2027-02-30"},today,out _,out _)
            &&!WalletSubscriptionValidator.TryValidate(input with {StartedDate="2027-01-08"},today,out _,out _)
            &&!WalletSubscriptionValidator.TryValidate(input with {TrialEndDate="2027-01-06"},today,out _,out _),"Impossible or inconsistent renewal/trial dates rejected");
        check(!WalletSubscriptionValidator.TryValidate(input with {Name="<script>"},today,out _,out _)
            &&!WalletSubscriptionValidator.TryValidate(input with {ServiceId="https://tracking.com"},today,out _,out _),"Names and curated keys cannot carry markup or remote assets");
        check(WalletSubscriptionValidator.CurrencyMinorDigits("JPY")==0&&WalletSubscriptionValidator.CurrencyMinorDigits("KWD")==3
            &&WalletSubscriptionValidator.CurrencyMinorDigits("SAR")==2,"Currency amount semantics explicit");
        check(WalletSubscriptionValidator.RiyadhToday(new DateTimeOffset(2026,12,31,21,0,0,TimeSpan.Zero))==today,"Calendar defaults follow Riyadh midnight");
        check(WalletSubscriptionValidator.TryCompanyQuery("  Adobe   Creative Cloud ",out var normalized)&&normalized=="Adobe Creative Cloud"
            &&WalletSubscriptionValidator.TryCompanyQuery("شاهد",out _),"Company search supports Arabic/English names only");
        foreach(var bad in new[]{"person@example.com","https://tracking.com","Netflix 0541234567","card 4242 4242 4242 4242","site:evil.com","a\nname","Netflix.com"})
            check(!WalletSubscriptionValidator.TryCompanyQuery(bad,out _),"Search rejects URL, address, number or control/operator expression");
        try
        {
            _=JsonSerializer.Deserialize<WalletSubscriptionInput>("""{"Name":"Netflix","AgentAuthorized":true}""");
            check(false,"Client-supplied agent grant must be rejected");
        }
        catch(JsonException){check(true,"Client-supplied agent grant rejected");}
        var item=await db.CreateWalletSubscriptionAsync(owner,data!,default);
        check(item is {Id.Length:32,AgentAuthorized:false},"Durable subscription uses opaque id and no agent authorization");
        var other=Guid.NewGuid().ToString("N");
        check((await db.ListWalletSubscriptionsAsync(other,default)).Count==0,"Owner-only list");
        check(await db.UpdateWalletSubscriptionAsync(other,item!.Id,data! with {AmountMinor=1},default) is null
            &&!await db.DeleteWalletSubscriptionAsync(other,item.Id,default),"Cross-owner edit/delete denied");
        var edited=await db.UpdateWalletSubscriptionAsync(owner,item.Id,data! with {AmountMinor=1299,Currency="USD"},default);
        check(edited is {AmountMinor:1299,Currency:"USD"}&&(await db.ListWalletSubscriptionsAsync(owner,default)).Any(x=>x==edited),"Store retains owner's currency/amount and update");
        check(await db.DeleteWalletSubscriptionAsync(owner,item.Id,default)
            &&!(await db.ListWalletSubscriptionsAsync(owner,default)).Any(x=>x.Id==item.Id),"Owner can remove local tracking record");
        var quota=await Task.WhenAll(Enumerable.Range(0,22).Select(_=>db.ConsumeWalletSubscriptionSearchAsync(owner,"2031-01-01",default)));
        check(quota.Count(x=>x)==20,"Durable search quota caps concurrent provider calls");
        check(await db.ConsumeWalletSubscriptionSearchAsync(owner,"2031-01-02",default),"Riyadh next-day search quota resets");
        check(!await db.ConsumeWalletSubscriptionSearchAsync(owner,"2031-01-01",default),"Delayed previous-day request cannot reset the newer search window");

        using var payload=JsonDocument.Parse("""
            {"success":true,"data":{"web":[
              {"url":"https://www.adobe.com/pricing?tracker=private#frag","title":"Adobe official subscription"},
              {"url":"http://insecure.example.net","title":"Not secure"},
              {"url":"https://127.0.0.1/","title":"Internal address"},
              {"url":"https://host.internal/a","title":"Internal host"},
              {"url":"https://user@unsafe.net/","title":"Credential URL"},
              {"url":"https://evil.net","title":"<script>alert(1)</script>"},
              {"url":"https://www.adobe.com/another","title":"Duplicate result"},
              {"url":"https://zoom.us/pricing","title":"Zoom pricing"}
            ]}}
            """);
        var results=WalletSubscriptionSearchClient.Parse(payload.RootElement);
        check(results.Available&&results.Results.Count==2&&results.Results[0].Url=="https://www.adobe.com/"&&results.Results[1].Domain=="zoom.us","Only sanitized, deduplicated HTTPS source domains returned; no tracking, markup, private host");
        using var malformed=JsonDocument.Parse("""{"success":true,"data":{"news":[]}}""");
        check(!WalletSubscriptionSearchClient.Parse(malformed.RootElement).Available,"Malformed provider data degrades gracefully");
        var handler=new SubscriptionSearchNoNetworkHandler();
        var disabled=new WalletSubscriptionSearchClient(new HttpClient(handler),Options.Create(new RePayOptions()));
        check(!(await disabled.SearchAsync("Adobe",default)).Available&&handler.Calls==0,"Unconfigured provider never contacted");
        var synthetic=new SubscriptionSearchMockHandler();
        var configured=new WalletSubscriptionSearchClient(new HttpClient(synthetic),Options.Create(new RePayOptions
            {WalletSubscriptionSearchEnabled=true,WalletSubscriptionSearchApiKey="fc-test-only-0123456789"}));
        var suggestions=await configured.SearchAsync("Adobe",default);
        check(suggestions.Available&&suggestions.Results.Count==1&&synthetic.ValidEnvelope,"Opt-in query posts only validated company search to pinned provider");
        check(!(await configured.SearchAsync("email@example.com",default)).Available&&synthetic.Calls==1,"Invalid company query does not call provider");

        check(new RePayOptionsValidator().Validate(null,new RePayOptions{WalletSubscriptionSearchEnabled=true}).Failed,"Enabled provider requires a server-only key");
    }
}
internal sealed class SubscriptionSearchNoNetworkHandler : HttpMessageHandler
{
    public int Calls{get;private set;}
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        Calls++;
        throw new InvalidOperationException("Synthetic test does not permit network delivery.");
    }
}

internal sealed class SubscriptionSearchMockHandler : HttpMessageHandler
{
    public int Calls{get;private set;}
    public bool ValidEnvelope{get;private set;}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        Calls++;
        using var payload=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var p=payload.RootElement;
        ValidEnvelope=request.Method==HttpMethod.Post&&request.RequestUri?.AbsoluteUri=="https://api.firecrawl.dev/v2/search"
            &&request.Headers.Authorization?.Scheme=="Bearer"&&request.Headers.Authorization.Parameter=="fc-test-only-0123456789"
            &&p.EnumerateObject().Count()==3&&p.GetProperty("query").GetString()=="Adobe official service subscription"
            &&p.GetProperty("limit").GetInt32()==5&&p.GetProperty("sources")[0].GetString()=="web";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content=new StringContent("""{"success":true,"data":{"web":[{"url":"https://www.adobe.com/plans","title":"Adobe plans"}]}}""",System.Text.Encoding.UTF8,"application/json")
        };
    }
}
