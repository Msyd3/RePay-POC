namespace RePay.WhatsAppPoc.Services;

public static class ServiceReviewEndpoints
{
    public sealed record LookupRequest(string? Token);
    public static async Task<IResult> LookupAsync(LookupRequest request,ConversationStore store,HttpContext context,CancellationToken ct)
    {
        context.Response.Headers.CacheControl="no-store, max-age=0";
        // No user identity is serialized or returned, even to the holder of the
        // short-lived capability. There is deliberately no approval/charge API.
        var review=await store.GetServiceReviewAsync(request.Token,ct);
        return review is null?Results.NotFound():Results.Ok(review);
    }
    public static IResult Page(HttpContext context,IWebHostEnvironment env)
    {
        context.Response.Headers.CacheControl="no-store, max-age=0";
        context.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        context.Response.Headers["X-Robots-Tag"]="noindex, nofollow, noarchive";
        return Results.File(Path.Combine(env.WebRootPath,"service-review","index.html"),"text/html; charset=utf-8");
    }
}
