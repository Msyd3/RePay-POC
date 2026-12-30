using Microsoft.Extensions.FileProviders;

namespace RePay.WhatsAppPoc.Services;

public static class WalletRoutes
{
    public static void MapWalletPages(this WebApplication app, RePayOptions options)
    {
        var folder = Path.Combine(app.Environment.ContentRootPath, "wallet");
        if (!Directory.Exists(folder)) folder = Path.Combine(app.Environment.ContentRootPath, "Wallet", "public");
        IResult Page(HttpContext context)
        {
            WalletSecurity.ApplyHeaders(context, options);
            return Results.File(Path.Combine(folder, "index.html"), "text/html; charset=utf-8");
        }
        if (Directory.Exists(folder))
            app.UseStaticFiles(new StaticFileOptions {
                FileProvider = new PhysicalFileProvider(folder), RequestPath = "/wallet-static",
                OnPrepareResponse = c => {
                    WalletSecurity.ApplyHeaders(c.Context, options);
                    if (!c.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                        c.Context.Response.Headers.CacheControl = "no-cache";
                }
            });

        foreach (var route in new[] { "/wallet", "/profile", "/login", "/otp", "/cards", "/cards/add", "/addresses", "/transactions", "/approval" })
            app.MapGet(route, (HttpContext ctx) => Page(ctx));
        app.MapGet("/add-card", (HttpContext ctx) =>
            Results.Redirect(ctx.Request.Query["preview"] == "1" ? "/cards/add/?preview=1" : "/cards/add/"));
        app.MapGet("/handoff/{id}", (string id, HttpContext ctx) =>
            WalletSecurity.IsOpaqueReviewId(id) ? Page(ctx) : Results.NotFound());
        app.MapGet("/approval/{id}", (string id, HttpContext ctx) =>
            WalletSecurity.IsOpaqueReviewId(id) ? Page(ctx) : Results.NotFound());
        app.MapGet("/approval/{id}/verify", (string id, HttpContext ctx) =>
            WalletSecurity.IsOpaqueReviewId(id) ? Page(ctx) : Results.NotFound());
        app.MapGet("/transactions/{id}", (string id, HttpContext ctx) =>
            WalletSecurity.IsOpaqueReviewId(id) ? Page(ctx) : Results.NotFound());
        app.MapGet("/summary", (HttpContext ctx) =>
        {
            var id = ctx.Request.Query["id"].ToString();
            return WalletSecurity.IsOpaqueReviewId(id)
                ? Results.Redirect("/approval/" + id + "/")
                : Results.Redirect("/approval/");
        });
        app.MapGet("/", (HttpContext ctx) => WalletSecurity.IsWalletHost(ctx, options)
            ? Page(ctx) : Results.Ok(new { status = "ok" }));
    }
}
