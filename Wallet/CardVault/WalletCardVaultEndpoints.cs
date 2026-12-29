using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletCardVaultEndpoints
{
    public static void MapWalletCardVaultApi(this WebApplication app)
    {
        app.MapGet("/api/wallet/vault/status", (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!WalletReady(ctx, options.Value, db)) return Results.NotFound();
            return Results.Ok(new
            {
                enabled = options.Value.WalletCardVaultEnabled,
                storesCvv = false,
                mcp = options.Value.WalletMcpEnabled
            });
        }).RequireRateLimiting("wallet-auth");

        app.MapGet("/api/wallet/vault/cards", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var cards = await db.ListWalletVaultCardsAsync(owner.UserId!, ct);
            return Results.Ok(new { cards = cards.Select(Masked) });
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/vault/cards", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var key = VaultCardCrypto.ParseKey(options.Value.WalletCardVaultKey);
            if (key is null) return Results.StatusCode(503);
            WalletVaultCardInput? input;
            try { input = await ctx.Request.ReadFromJsonAsync<WalletVaultCardInput>(ct); }
            catch (JsonException) { return Results.BadRequest(new { status = "invalid_card" }); }
            if (input is null) return Results.BadRequest(new { status = "invalid_card" });
            var pan = VaultCardCrypto.Digits(input.Number);
            var month = input.ExpiryMonth ?? 0;
            var year = input.ExpiryYear ?? 0;
            if ((month == 0 || year == 0) && !string.IsNullOrWhiteSpace(input.Expiry))
            {
                var digits = VaultCardCrypto.Digits(input.Expiry);
                if (digits.Length is 4 or 6)
                {
                    month = int.Parse(digits[..2]);
                    year = int.Parse(digits[2..]);
                }
            }
            if (year is > 0 and < 100) year += 2000;
            var saved = await db.SaveWalletVaultCardAsync(owner.UserId!, key, pan, month, year, (input.CardholderName ?? "").Trim(), DateTimeOffset.UtcNow, ct);
            if (saved.Status == "card_already_registered") return Results.Json(new { error = "card_already_registered" }, statusCode: 409);
            return saved.Card is null ? Results.BadRequest(new { status = "invalid_card" }) : Results.Ok(Masked(saved.Card));
        }).RequireRateLimiting("wallet-auth");

        app.MapDelete("/api/wallet/vault/cards/{id}", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            return await db.DeleteWalletVaultCardAsync(owner.UserId!, id, DateTimeOffset.UtcNow, ct)
                ? Results.NoContent() : Results.NotFound();
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/vault/agent-grant", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            if (!options.Value.WalletMcpEnabled) return Results.NotFound();
            string? label = null;
            if (ctx.Request.ContentLength is > 0)
            {
                try
                {
                    var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
                    if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String)
                        label = labelEl.GetString();
                }
                catch (JsonException) { return Results.BadRequest(new { status = "invalid_grant" }); }
            }
            if (label is not null)
            {
                label = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
                if (label.Length is 0 or > 80) return Results.BadRequest(new { status = "invalid_grant" });
            }
            var grant = await db.CreateWalletAgentGrantAsync(owner.UserId!, DateTimeOffset.UtcNow, ct, label);
            return Results.Ok(new { grant, expiresInSeconds = (int)WalletCardVaultRules.AgentGrantLifetime.TotalSeconds });
        }).RequireRateLimiting("wallet-auth");
    }

    internal static object Masked(WalletVaultCard card) => new
    {
        card.Id, card.Brand, card.Last4, card.ExpiryMonth, card.ExpiryYear
    };

    internal static bool WalletReady(HttpContext ctx, RePayOptions options, ConversationStore db) =>
        (WalletSecurity.IsWalletHost(ctx, options) || WalletSecurity.IsSplitFrontend(ctx, options))
        && options.WalletAuthEnabled && db.HasDurableWebhookInbox;

    private static async Task<(string? UserId, IResult? Result)> OwnerAsync(HttpContext ctx, RePayOptions options, ConversationStore db, CancellationToken ct, bool csrf = false)
    {
        if (!WalletReady(ctx, options, db) || !options.WalletCardVaultEnabled) return (null, Results.NotFound());
        var token = WalletSecurity.ReadWalletToken(ctx, options);
        if (csrf && !Csrf(ctx, options, token)) return (null, Results.StatusCode(403));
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
