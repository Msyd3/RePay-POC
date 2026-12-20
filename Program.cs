using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.RateLimiting;
using RePay.WhatsAppPoc.Services;

var builder = WebApplication.CreateBuilder(args);
// Cloud Run supplies PORT; Render can continue using the container default.
if (int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var port) && port is > 0 and <= 65535)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 1024 * 1024);
builder.Services.AddRePayPlatform(builder.Configuration);
var repay = builder.Configuration.GetSection(RePayOptions.SectionName).Get<RePayOptions>() ?? new RePayOptions();
builder.Services.AddCors(options => options.AddPolicy("wallet-summary", policy =>
    policy.WithOrigins(repay.WalletOrigins).WithMethods("GET", "POST").AllowAnyHeader()));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("wallet-auth", limiter =>
    {
        limiter.PermitLimit = 120;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("analytics", limiter =>
    {
        limiter.PermitLimit = 30;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("transfer-review", limiter =>
    {
        limiter.PermitLimit = 60;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
});
var app = builder.Build();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler(handler =>
    handler.Run(context => { context.Response.StatusCode = 500; return context.Response.WriteAsync("Request failed."); }));
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    if(context.Request.Path.StartsWithSegments("/service-review")||context.Request.Path=="/order-review")
    {
        context.Response.Headers.CacheControl="no-store, max-age=0";
        context.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        context.Response.Headers["X-Robots-Tag"]="noindex, nofollow, noarchive";
    }
    await next();
});
app.UseCors("wallet-summary");
app.UseRateLimiter();
app.UseStaticFiles();
var walletFolder = Path.Combine(app.Environment.ContentRootPath, "wallet");
if (!Directory.Exists(walletFolder)) walletFolder = Path.Combine(app.Environment.ContentRootPath, "Wallet", "public");
if (Directory.Exists(walletFolder))
{
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(walletFolder), RequestPath = "/wallet-static", OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache" });
}
IResult WalletPage(HttpContext ctx) {
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.File(Path.Combine(walletFolder, "index.html"), "text/html; charset=utf-8");
}
app.MapWalletApi();
foreach (var route in new[] { "/wallet", "/profile", "/login", "/otp", "/cards", "/transactions", "/add-card", "/approval" })
    app.MapGet(route, (HttpContext ctx) => WalletPage(ctx));
app.MapGet("/summary", (HttpContext ctx) => Results.Redirect("/approval/" + ctx.Request.QueryString));

app.MapGet("/analytics", () => Results.Redirect("/analytics.html"));
app.MapGet("/api/analytics/login-mode", (Microsoft.Extensions.Options.IOptions<RePayOptions> options, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { phone = false });
});
app.MapGet("/api/analytics", AnalyticsEndpoints.GetAsync).RequireRateLimiting("analytics");
app.MapGet("/order-review", ServiceReviewEndpoints.Page).RequireRateLimiting("transfer-review");
app.MapPost("/api/service-reviews/lookup", ServiceReviewEndpoints.LookupAsync).RequireRateLimiting("transfer-review");
app.MapGet("/api/transfer-reviews/{id}", TransferReviewEndpoints.GetAsync).RequireRateLimiting("transfer-review");
app.MapPost("/api/transfer-reviews/{id}/opened", DemoEndpoints.NotifyTransferReviewOpenedAsync).RequireRateLimiting("transfer-review");
// Tarout probes the application root by default. Keep the explicit health
// endpoint for external monitoring and serve the same non-sensitive status at
// the root so the hosting provider needs no product-specific configuration.
app.MapGet("/", (HttpContext ctx) => Uri.TryCreate(repay.WalletBaseUrl, UriKind.Absolute, out var uri)
    && string.Equals(ctx.Request.Host.Host,uri.Host,StringComparison.OrdinalIgnoreCase)
    ? WalletPage(ctx) : Results.Ok(new { status = "ok" }));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/webhooks/whatsapp", WebhookEndpoints.VerifyAsync);
app.MapPost("/webhooks/whatsapp", WebhookEndpoints.ReceiveAsync);
await app.Services.GetRequiredService<ConversationStore>().InitializeAsync();
await app.Services.GetRequiredService<ConversationStore>().InitializeWalletAsync();
app.Logger.LogInformation("WhatsApp sender PhoneNumberId: {PhoneNumberId}",
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RePayOptions>>().Value.MetaPhoneNumberId);
app.Run();
