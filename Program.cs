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
builder.Services.AddCors(options =>
{
    options.AddPolicy("wallet-summary", policy =>
        policy.WithOrigins(repay.WalletOrigins).WithMethods("GET", "POST", "PATCH", "DELETE")
            .WithHeaders("Accept", "Authorization", "Content-Type", "X-CSRF-Token"));
    options.AddPolicy("oauth-public", policy =>
        policy.AllowAnyOrigin().WithMethods("GET", "POST", "OPTIONS")
            .WithHeaders("Accept", "Authorization", "Content-Type", "MCP-Protocol-Version"));
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 120));
    options.AddPolicy("oauth-register", ctx => WalletSecurity.IpLimit(ctx, 20));
    options.AddPolicy("wallet-subscription-search", ctx => WalletSecurity.IpLimit(ctx, 8));
    options.AddPolicy("wallet-otp-send", ctx => WalletSecurity.IpLimit(ctx, 20));
    options.AddPolicy("wallet-otp-verify", ctx => WalletSecurity.IpLimit(ctx, 40));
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
    if (WalletSecurity.IsWalletRequest(context, repay)) WalletSecurity.ApplyHeaders(context, repay);
    await next();
});
app.UseWebSockets();
app.UseRouting();
app.UseCors("wallet-summary");
app.UseRateLimiter();
app.UseStaticFiles();
app.MapWalletPages(repay);
app.MapWalletApi();
app.MapWalletCardVaultApi();
app.MapWalletPasskeyApi();
app.MapWalletAddressApi();
app.MapWalletHandoffApi();
app.MapWalletMcp();
app.MapWalletOAuth();
app.MapGet("/analytics", () => Results.Redirect("/analytics.html"));
app.MapGet("/api/analytics/login-mode", (Microsoft.Extensions.Options.IOptions<RePayOptions> options, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { phone = false });
});
app.MapGet("/api/analytics", AnalyticsEndpoints.GetAsync).RequireRateLimiting("analytics");
app.MapGet("/order-review", ServiceReviewEndpoints.Page).RequireRateLimiting("transfer-review");
app.MapPost("/api/service-reviews/lookup", ServiceReviewEndpoints.LookupAsync).RequireRateLimiting("transfer-review");
// Anonymous masked POC reviews remain compatible until the authenticated
// wallet is switched on. After cutover these routes cannot bypass ownership.
app.MapGet("/api/transfer-reviews/{id}", (string id, ConversationStore db, HttpContext ctx, CancellationToken ct) =>
    WalletSecurity.IsLegacyPreviewAllowed(repay) && WalletSecurity.IsOpaqueReviewId(id)
        ? TransferReviewEndpoints.GetAsync(id, db, ctx, ct)
        : Task.FromResult<IResult>(Results.NotFound())).RequireRateLimiting("transfer-review");
app.MapPost("/api/transfer-reviews/{id}/opened", (string id, ConversationStore db, MetaWhatsAppClient channel, HttpContext ctx, CancellationToken ct) =>
    WalletSecurity.IsLegacyPreviewAllowed(repay) && WalletSecurity.IsOpaqueReviewId(id)
        ? DemoEndpoints.NotifyTransferReviewOpenedAsync(id, db, channel, ctx, ct)
        : Task.FromResult<IResult>(Results.NotFound())).RequireRateLimiting("transfer-review");
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/webhooks/whatsapp", WebhookEndpoints.VerifyAsync);
app.MapPost("/webhooks/whatsapp", WebhookEndpoints.ReceiveAsync);
await app.Services.GetRequiredService<ConversationStore>().InitializeAsync();
await app.Services.GetRequiredService<ConversationStore>().InitializeWalletAsync();
app.Logger.LogInformation("WhatsApp sender PhoneNumberId: {PhoneNumberId}",
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RePayOptions>>().Value.MetaPhoneNumberId);
app.Run();
