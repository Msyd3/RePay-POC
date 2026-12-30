using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletAddressEndpoints
{
    public static void MapWalletAddressApi(this WebApplication app)
    {
        app.MapGet("/api/wallet/addresses", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var addresses = await db.ListWalletAddressesAsync(owner.UserId!, ct);
            return Results.Ok(new { addresses = addresses.Select(Public) });
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/addresses", async (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var input = await ReadAsync(ctx, ct);
            if (input is null) return Results.BadRequest(new { error = "invalid_address" });
            var saved = await db.SaveWalletAddressAsync(owner.UserId!, input, DateTimeOffset.UtcNow, ct);
            return saved is null ? Results.BadRequest(new { error = "invalid_address" }) : Results.Ok(Public(saved));
        }).RequireRateLimiting("wallet-auth");

        app.MapPatch("/api/wallet/addresses/{id}", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var input = await ReadAsync(ctx, ct);
            if (input is null) return Results.BadRequest(new { error = "invalid_address" });
            var saved = await db.UpdateWalletAddressAsync(owner.UserId!, id, input, ct);
            return saved is null ? Results.NotFound() : Results.Ok(Public(saved));
        }).RequireRateLimiting("wallet-auth");

        app.MapDelete("/api/wallet/addresses/{id}", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            return await db.DeleteWalletAddressAsync(owner.UserId!, id, ct) ? Results.NoContent() : Results.NotFound();
        }).RequireRateLimiting("wallet-auth");

        app.MapDelete("/api/wallet/merchant-sessions/{host}", async (string host, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var normalized = WalletCardVaultRules.NormalizeHost(host);
            if (normalized is null) return Results.NotFound();
            await db.DeleteWalletMerchantSessionAsync(owner.UserId!, normalized, ct);
            return Results.NoContent();
        }).RequireRateLimiting("wallet-auth");
    }

    private static object Public(WalletAddress address) => new
    {
        address.Id, address.FullName, address.Phone, address.City, address.District, address.Street, address.Details, address.PostalCode, address.IsDefault
    };

    private static async Task<WalletAddress?> ReadAsync(HttpContext ctx, CancellationToken ct)
    {
        try
        {
            var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
            if (body.ValueKind != JsonValueKind.Object) return null;
            string? Text(string name) => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var isDefault = body.TryGetProperty("isDefault", out var flag) && flag.ValueKind == JsonValueKind.True;
            return new WalletAddress("", Text("fullName") ?? "", Text("phone") ?? "", Text("city") ?? "", Text("district"), Text("street") ?? "", Text("details"), Text("postalCode"), isDefault);
        }
        catch (JsonException) { return null; }
    }

    private static async Task<(string? UserId, IResult? Result)> OwnerAsync(HttpContext ctx, RePayOptions options, ConversationStore db, CancellationToken ct, bool csrf = false)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!WalletCardVaultEndpoints.WalletReady(ctx, options, db) || !options.WalletCardVaultEnabled) return (null, Results.NotFound());
        var token = WalletSecurity.ReadWalletToken(ctx, options);
        if (csrf && !(token is not null
            && string.Equals(ctx.Request.Headers.Origin.ToString(), options.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal)
            && ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(), ConversationStore.WalletMac(token, "wallet-csrf"))))
            return (null, Results.StatusCode(403));
        if (token is null) return (null, Results.Unauthorized());
        var owner = await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
        if (owner is null) return (null, Results.Unauthorized());
        if (await db.ReadWalletProfileAsync(owner, ct) is not { RegistrationRequired: false }) return (null, Results.StatusCode(403));
        return (owner.UserId, null);
    }
}
