using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// The vault itself is on-device. The server only advertises whether the
// wallet UI should show device-vault screens. No PAN/CVV route exists.
public static class WalletCardVaultEndpoints
{
    public static void MapWalletCardVaultApi(this WebApplication app)
    {
        app.MapGet("/api/wallet/vault/status", (HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var ready = (WalletSecurity.IsWalletHost(ctx, options.Value) || WalletSecurity.IsSplitFrontend(ctx, options.Value))
                && options.Value.WalletAuthEnabled && db.HasDurableWebhookInbox;
            if (!ready) return Results.NotFound();
            return Results.Ok(new
            {
                enabled = options.Value.WalletCardVaultEnabled,
                deviceVault = true,
                realCards = options.Value.WalletCardVaultEnabled,
                storesCvv = false
            });
        }).RequireRateLimiting("wallet-auth");
    }
}
