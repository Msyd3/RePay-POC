using Microsoft.Extensions.Options;
using System.Globalization;

namespace RePay.WhatsAppPoc.Services;

public static partial class WalletEndpoints
{
    // Same registration/session/origin/CSRF boundary as existing wallet
    // APIs. No external-agent route, authorization flag, or token issuance.
    private static async Task<(WalletPrincipal? Owner,IResult? Error)> SubscriptionOwnerAsync(
        HttpContext ctx,RePayOptions options,ConversationStore db,bool mutation,CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl="no-store";
        if(!Enabled(ctx,options,db))return (null,Results.StatusCode(503));
        var token=Token(ctx,options);
        if(token is null)return (null,Reason("session_expired",401));
        if(mutation&&!Csrf(ctx,options,token))return (null,Results.StatusCode(403));
        var owner=await db.ReadWalletSessionAsync(token,DateTimeOffset.UtcNow,ct);
        if(owner is null)return (null,Reason("session_expired",401));
        if((await db.ReadWalletProfileAsync(owner,ct)) is not {RegistrationRequired:false})return (null,Results.StatusCode(403));
        return (owner,null);
    }

    private static void MapSubscriptions(RouteGroupBuilder routes)
    {
        routes.MapGet("/subscriptions",async (HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>
        {
            var (owner,error)=await SubscriptionOwnerAsync(ctx,options.Value,db,false,ct);
            if(error is not null)return error;
            return Results.Ok(new{subscriptions=await db.ListWalletSubscriptionsAsync(owner!.UserId,ct)});
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/subscriptions",async (WalletSubscriptionInput input,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>
        {
            var (owner,error)=await SubscriptionOwnerAsync(ctx,options.Value,db,true,ct);
            if(error is not null)return error;
            if(!WalletSubscriptionValidator.TryValidate(input,WalletSubscriptionValidator.RiyadhToday(DateTimeOffset.UtcNow),out var value,out var field))
                return Reason("invalid_format",400,field:field);
            var result=await db.CreateWalletSubscriptionAsync(owner!.UserId,value!,ct);
            return result is null?Reason("subscription_limit",409):Results.Json(new{subscription=result},statusCode:201);
        }).RequireRateLimiting("wallet-auth");
        routes.MapPatch("/subscriptions/{id}",async (string id,WalletSubscriptionInput input,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>
        {
            var (owner,error)=await SubscriptionOwnerAsync(ctx,options.Value,db,true,ct);
            if(error is not null)return error;
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            if(!WalletSubscriptionValidator.TryValidate(input,WalletSubscriptionValidator.RiyadhToday(DateTimeOffset.UtcNow),out var value,out var field))
                return Reason("invalid_format",400,field:field);
            var result=await db.UpdateWalletSubscriptionAsync(owner!.UserId,id,value!,ct);
            return result is null?Results.NotFound():Results.Ok(new{subscription=result});
        }).RequireRateLimiting("wallet-auth");
        routes.MapDelete("/subscriptions/{id}",async (string id,HttpContext ctx,IOptions<RePayOptions> options,ConversationStore db,CancellationToken ct)=>
        {
            var (owner,error)=await SubscriptionOwnerAsync(ctx,options.Value,db,true,ct);
            if(error is not null)return error;
            if(!WalletSecurity.IsOpaqueReviewId(id))return Results.NotFound();
            return await db.DeleteWalletSubscriptionAsync(owner!.UserId,id,ct)?Results.Ok(new{deleted=true}):Results.NotFound();
        }).RequireRateLimiting("wallet-auth");
        routes.MapPost("/subscriptions/search",async (WalletSubscriptionSearchInput input,HttpContext ctx,IOptions<RePayOptions> options,
            ConversationStore db,WalletSubscriptionSearchClient client,CancellationToken ct)=>
        {
            var (owner,error)=await SubscriptionOwnerAsync(ctx,options.Value,db,true,ct);
            if(error is not null)return error;
            if(!WalletSubscriptionValidator.TryCompanyQuery(input.Query,out var query))return Reason("invalid_format",400,field:"query");
            if(!WalletSubscriptionSearchClient.IsConfigured(options.Value))return Results.Ok(new WalletSubscriptionSearchResponse(false,[]));
            var day=WalletSubscriptionValidator.RiyadhToday(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            if(!await db.ConsumeWalletSubscriptionSearchAsync(owner!.UserId,day,ct))return Reason("rate_limited",429);
            return Results.Ok(await client.SearchAsync(query,ct));
        }).RequireRateLimiting("wallet-subscription-search");
    }
}
