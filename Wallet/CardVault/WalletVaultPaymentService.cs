using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class WalletVaultPaymentService(ConversationStore db, ICheckoutFiller filler, IOptions<RePayOptions> options)
{
    public async Task<WalletVaultPayment?> AcceptAsync(string ownerId, string id, WalletApprovalDecision decision, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct);
        if (payment is null || payment.Status != "pending") return null;
        if (decision.MerchantId != payment.MerchantId || decision.AmountMinor != payment.AmountMinor
            || decision.Currency != payment.Currency || decision.QuoteVersion != payment.QuoteVersion)
            return null;
        if (decision.Decision == "deny")
            return await db.DenyWalletVaultPaymentAsync(ownerId, id, decision, now, ct)
                ? await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct) : null;
        if (decision.Decision != "approve") return null;
        var key = VaultCardCrypto.ParseKey(options.Value.WalletCardVaultKey);
        if (key is null) return null;
        if (!await db.ConsumeWalletVaultPaymentAsync(ownerId, id, decision, now, ct)) return null;
        var opened = await db.OpenWalletVaultCardAsync(ownerId, payment.CardId, key, ct);
        if (opened is null)
        {
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, now, ct);
            return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
        }
        try
        {
            var fill = await filler.FillAndSubmitAsync(new CheckoutFillRequest(
                payment.CheckoutUrl, payment.MerchantHost, payment.AmountMinor, payment.Currency,
                opened.Value.Pan, opened.Value.Month, opened.Value.Year, opened.Value.Name), ct);
            var reference = fill.Completed ? "pay_" + Guid.NewGuid().ToString("N") : null;
            await db.MarkWalletVaultPaymentAsync(ownerId, id, fill.Completed ? "filled" : "failed", reference, DateTimeOffset.UtcNow, ct);
            return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
        }
        finally
        {
            // PAN remains inside the vault/filler boundary and is not returned.
        }
    }
}
