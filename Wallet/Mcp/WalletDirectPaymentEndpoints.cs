using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static partial class WalletMcpEndpoints
{
    private static void MapDirectPaymentApi(WebApplication app)
    {
        app.MapPost("/api/agent/payments", DirectPrepareAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
        app.MapGet("/api/agent/payments/{id}", DirectStatusAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
        // Browser-only fallback for a signed-in wallet user, independent of an installed plugin.
        app.MapPost("/api/wallet/payments/prepare", WalletPrepareAsync).RequireCors("wallet-summary").RequireRateLimiting("wallet-auth");
    }

    private static bool DirectReady(RePayOptions cfg, ConversationStore db) =>
        cfg.WalletDirectPaymentsEnabled && cfg.WalletAuthEnabled && cfg.WalletCardVaultEnabled && db.HasDurableWebhookInbox;
    private static IResult DirectUnauthorized(HttpContext ctx, RePayOptions cfg)
    {
        ctx.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{WalletOAuthEndpoints.Issuer(cfg)}/.well-known/oauth-protected-resource/api/agent/payments\"";
        return Results.Json(new { status = "unauthorized" }, statusCode: 401);
    }
    private static async Task<IResult> DirectPrepareAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var cfg = options.Value;
        if (!DirectReady(cfg, db)) return Results.NotFound();
        var token = Bearer(ctx);
        var access = token is null ? null : await db.ReadWalletOAuthAccessAsync(token, DateTimeOffset.UtcNow, ct, WalletOAuthEndpoints.DirectResource(cfg));
        if (access is null) return DirectUnauthorized(ctx, cfg);
        return await ReadAndPrepareAsync(ctx, db, cfg, access.UserId, access.ClientName, access.Verified, access.AgentKey, ct, acceptAgentDelivery: access.Verified);
    }
    private static async Task<IResult> DirectStatusAsync(string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var cfg = options.Value;
        if (!DirectReady(cfg, db)) return Results.NotFound();
        var token = Bearer(ctx);
        var access = token is null ? null : await db.ReadWalletOAuthAccessAsync(token, DateTimeOffset.UtcNow, ct, WalletOAuthEndpoints.DirectResource(cfg));
        if (access is null) return DirectUnauthorized(ctx, cfg);
        if (!WalletSecurity.IsOpaqueReviewId(id)) return Results.NotFound();
        var payment = await db.ReadWalletVaultPaymentAsync(access.UserId, id, DateTimeOffset.UtcNow, ct);
        return payment is null ? Results.NotFound() : Results.Json(View(cfg, payment));
    }
    private static async Task<IResult> WalletPrepareAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var cfg = options.Value;
        if (!DirectReady(cfg, db) || !WalletCardVaultEndpoints.WalletReady(ctx, cfg, db)) return Results.NotFound();
        var token = WalletSecurity.ReadWalletToken(ctx, cfg);
        if (token is null || !string.Equals(ctx.Request.Headers.Origin.ToString(), cfg.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal)
            || !ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(), ConversationStore.WalletMac(token, "wallet-csrf")))
            return Results.StatusCode(403);
        var owner = await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
        if (owner is null) return Results.Unauthorized();
        if (await db.ReadWalletProfileAsync(owner, ct) is not { RegistrationRequired: false }) return Results.StatusCode(403);
        return await ReadAndPrepareAsync(ctx, db, cfg, owner.UserId, "RePay Wallet", false, null, ct);
    }
    private static async Task<IResult> ReadAndPrepareAsync(HttpContext ctx, ConversationStore db, RePayOptions cfg, string ownerId, string? agentName, bool verified, string? agentKey, CancellationToken ct, bool acceptAgentDelivery = false)
    {
        JsonDocument doc;
        try { doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct); }
        catch (JsonException) { return Results.BadRequest(new { status = "invalid_params" }); }
        using (doc)
        {
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { status = "invalid_params" });
            AgentCheckoutDelivery? delivery = null;
            if (args.TryGetProperty("delivery", out var deliveryInput))
            {
                // No personal fields from MCP transcripts or ordinary wallet requests.
                // Only authenticated, verified agents in the isolated pilot.
                if (!acceptAgentDelivery || !cfg.WalletCheckoutAllowLoopback || cfg.RequireDurableDatabase)
                    return Results.Json(new { status = "delivery_integration_required" }, statusCode: 422);
                if (!AgentCheckoutDelivery.TryParse(deliveryInput, out delivery))
                    return Results.BadRequest(new { status = "invalid_delivery" });
            }
            else if (ContainsCardArgument(args) || ContainsPersonalArgument(args))
                return Results.BadRequest(new { status = "sensitive_data_rejected" });
            var fields = new HashSet<string>(StringComparer.Ordinal) { "checkoutUrl", "amountMinor", "currency", "merchantHost", "productName", "cardId" };
            if (delivery is not null) fields.UnionWith(new[] { "delivery", "productUrl", "quantity", "variant" });
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in args.EnumerateObject())
            {
                if (!fields.Contains(property.Name) || !seen.Add(property.Name))
                    return Results.BadRequest(new { status = "invalid_params" });
                if (property.Name == "delivery") continue;
                if (property.Name is "amountMinor" or "quantity")
                {
                    if (property.Value.ValueKind != JsonValueKind.Number) return Results.BadRequest(new { status = "invalid_params" });
                    if (property.Name == "quantity" && (!property.Value.TryGetInt32(out var quantity) || quantity is < 1 or > 10))
                        return Results.BadRequest(new { status = "invalid_params" });
                }
                else if (property.Value.ValueKind != JsonValueKind.String)
                    return Results.BadRequest(new { status = "invalid_params" });
            }
            if (!args.TryGetProperty("amountMinor", out var amount) || amount.ValueKind != JsonValueKind.Number || !amount.TryGetInt64(out var minor)
                || minor is <= 0 or > 9007199254740991L)
                return Results.BadRequest(new { status = "invalid_amount" });
            return await Pay(null, ctx, db, cfg, ownerId, args, agentName, verified, agentKey, ct, directApi: true, delivery: delivery);
        }
    }
}
