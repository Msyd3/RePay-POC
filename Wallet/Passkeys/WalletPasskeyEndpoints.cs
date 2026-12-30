using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletPasskeyEndpoints
{
    public static void MapWalletPasskeyApi(this WebApplication app)
    {
        app.MapPost("/api/wallet/passkeys/register/options", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var passkeys = ctx.RequestServices.GetService<WalletPasskeyService>();
            if (passkeys is null) return Results.StatusCode(503);
            var token = WalletSecurity.ReadWalletToken(ctx, options.Value);
            var sessionOwner = token is null ? null : await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
            var profile = sessionOwner is null ? null : await db.ReadWalletProfileAsync(sessionOwner, ct);
            var userName = !string.IsNullOrWhiteSpace(profile?.Phone) ? profile!.Phone! : profile is { EmailVerified: true, Email: { Length: > 0 } } ? profile.Email! : owner.UserId!;
            var json = await passkeys.CreateRegistrationOptionsAsync(owner.UserId!, userName, "RePay", ct);
            return json is null ? Results.StatusCode(503) : Results.Content(json, "application/json");
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/passkeys/register/verify", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var passkeys = ctx.RequestServices.GetService<WalletPasskeyService>();
            if (passkeys is null) return Results.StatusCode(503);
            JsonElement body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct); }
            catch (JsonException) { return Results.BadRequest(new { error = "webauthn_invalid" }); }
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("credential", out var credential))
                return Results.BadRequest(new { error = "webauthn_invalid" });
            return await passkeys.VerifyRegistrationAsync(owner.UserId!, credential, ct)
                ? Results.Ok(new { ok = true })
                : Results.BadRequest(new { error = "webauthn_invalid" });
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/approvals/{id}/assertion-options", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var payment = await db.ReadWalletVaultPaymentAsync(owner.UserId!, id, DateTimeOffset.UtcNow, ct);
            if (payment is null || payment.Status is not ("pending" or "needs_cvv")) return Results.NotFound();
            string? requestedCard = null;
            if (ctx.Request.ContentLength is null or > 0)
            {
                try
                {
                    var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
                    if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("cardId", out var cardEl) && cardEl.ValueKind == JsonValueKind.String)
                        requestedCard = cardEl.GetString();
                    else if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("cardId", out cardEl) && cardEl.ValueKind is not JsonValueKind.Null)
                        return Results.Json(new { error = "card_not_allowed" }, statusCode: 400);
                }
                catch (JsonException) { return Results.BadRequest(new { error = "webauthn_invalid" }); }
            }
            var cardId = string.IsNullOrWhiteSpace(requestedCard) ? payment.CardId : requestedCard;
            if (!await db.WalletVaultCardAgentEnabledAsync(owner.UserId!, cardId, ct))
                return Results.Json(new { error = "card_not_allowed" }, statusCode: 400);
            var passkeys = ctx.RequestServices.GetService<WalletPasskeyService>();
            if (passkeys is null) return Results.StatusCode(503);
            var json = await passkeys.CreateAssertionOptionsAsync(owner.UserId!, payment.Id, payment.QuoteVersion, cardId, ct);
            return json is null ? Results.BadRequest(new { error = "webauthn_required" }) : Results.Content(json, "application/json");
        }).RequireRateLimiting("wallet-auth");
    }

    private static async Task<(string? UserId, IResult? Result)> OwnerAsync(HttpContext ctx, RePayOptions options, ConversationStore db, CancellationToken ct)
    {
        if (!WalletCardVaultEndpoints.WalletReady(ctx, options, db) || !options.WalletCardVaultEnabled) return (null, Results.NotFound());
        var token = WalletSecurity.ReadWalletToken(ctx, options);
        if (!Csrf(ctx, options, token)) return (null, Results.StatusCode(403));
        if (token is null) return (null, Results.Unauthorized());
        var owner = await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
        if (owner is null) return (null, Results.Unauthorized());
        if (await db.ReadWalletProfileAsync(owner, ct) is not { RegistrationRequired: false }) return (null, Results.StatusCode(403));
        return (owner.UserId, null);
    }

    private static bool Csrf(HttpContext ctx, RePayOptions options, string? token) =>
        token is not null
        && string.Equals(ctx.Request.Headers.Origin.ToString(), options.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal)
        && ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(), ConversationStore.WalletMac(token, "wallet-csrf"));
}
