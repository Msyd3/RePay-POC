using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class WalletVaultPaymentService(ConversationStore db, ICheckoutFiller filler, IOptions<RePayOptions> options)
{
    public async Task<WalletVaultPayment?> AcceptAsync(string ownerId, string id, WalletApprovalDecision decision, string? cvv, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct);
        if (payment is null) return null;
        if (decision.MerchantId != payment.MerchantId || decision.AmountMinor != payment.AmountMinor
            || decision.Currency != payment.Currency || decision.QuoteVersion != payment.QuoteVersion)
            return null;
        if (payment.Status == "needs_cvv" && decision.Decision == "approve")
            return await FillAsync(ownerId, payment, cvv, ct);
        if (payment.Status != "pending") return null;
        if (decision.Decision == "deny")
            return await db.DenyWalletVaultPaymentAsync(ownerId, id, decision, now, ct)
                ? await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct) : null;
        if (decision.Decision != "approve") return null;
        if (!string.IsNullOrWhiteSpace(cvv) && !WalletCardVaultRules.ValidCvv(cvv, payment.Brand)) return null;
        if (!await db.ConsumeWalletVaultPaymentAsync(ownerId, id, decision, now, ct)) return null;
        return await FillAsync(ownerId, payment, cvv, ct);
    }

    public async Task<BankChallengeLaunch?> TakeBankLaunchAsync(string id, string? token, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id) || !filler.LaunchTokenMatches(id, token)) return null;
        return await filler.TakeBankLaunchAsync(id);
    }

    public async Task<CheckoutChallengeView?> ReadChallengeAsync(string ownerId, string id, CancellationToken ct)
    {
        var payment = await ExpireIfNeeded(ownerId, id, ct);
        if (payment is null || payment.Status != "needs_customer_action") return null;
        return await filler.ReadChallengeAsync(id, ct);
    }

    public async Task<WalletVaultPayment?> ContinueChallengeAsync(string ownerId, string id, string? code, IReadOnlyDictionary<string, string>? fields, CancellationToken ct)
    {
        var payment = await ExpireIfNeeded(ownerId, id, ct);
        if (payment is null || payment.Status != "needs_customer_action") return null;
        if (string.IsNullOrWhiteSpace(code) && (fields is null || fields.Count == 0)) return null;
        if (!await db.ConsumeChallengeAsync(ownerId, id, DateTimeOffset.UtcNow, ct)) return null;
        var result = await filler.ContinueChallengeAsync(id, code, fields, ct);
        return await ApplyFillAsync(ownerId, id, result, ct);
    }

    private async Task<WalletVaultPayment?> FillAsync(string ownerId, WalletVaultPayment payment, string? cvv, CancellationToken ct)
    {
        var key = VaultCardCrypto.ParseKey(options.Value.WalletCardVaultKey);
        if (key is null) return null;
        if (!string.IsNullOrWhiteSpace(cvv) && !WalletCardVaultRules.ValidCvv(cvv, payment.Brand)) return null;
        var opened = await db.OpenWalletVaultCardAsync(ownerId, payment.CardId, key, ct);
        if (opened is null)
        {
            await db.MarkWalletVaultPaymentAsync(ownerId, payment.Id, "failed", null, DateTimeOffset.UtcNow, ct);
            return await db.ReadWalletVaultPaymentAsync(ownerId, payment.Id, DateTimeOffset.UtcNow, ct);
        }
        var secret = cvv;
        try
        {
            var fill = await filler.FillAndSubmitAsync(new CheckoutFillRequest(
                payment.Id, payment.CheckoutUrl, payment.MerchantHost, payment.AmountMinor, payment.Currency,
                opened.Value.Pan, opened.Value.Month, opened.Value.Year, opened.Value.Name, secret), ct);
            return await ApplyFillAsync(ownerId, payment.Id, fill, ct);
        }
        finally
        {
            secret = null;
            cvv = null;
        }
    }

    private async Task<WalletVaultPayment?> ApplyFillAsync(string ownerId, string id, CheckoutFillResult fill, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (fill.Status == "needs_cvv")
        {
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "needs_cvv", null, now, ct, requiresCvv: true);
        }
        else if (fill.Status == "needs_customer_action")
        {
            var api = options.Value.WalletSplitFrontendEnabled ? options.Value.WalletSplitApiBaseUrl : options.Value.WalletBaseUrl;
            var action = api.TrimEnd('/') + "/api/wallet/approvals/" + id + "/bank-challenge?token=" + Uri.EscapeDataString(fill.LaunchToken ?? "");
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "needs_customer_action", null, now, ct, action, challengeExpiresAt: now + WalletCardVaultRules.ChallengeLifetime);
            _ = WatchChallengeAsync(ownerId, id);
        }
        else
        {
            var reference = fill.Completed ? "pay_" + Guid.NewGuid().ToString("N") : null;
            await db.MarkWalletVaultPaymentAsync(ownerId, id, fill.Completed ? "filled" : "failed", reference, now, ct);
            await filler.CloseChallengeAsync(id);
        }
        return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
    }

    private async Task WatchChallengeAsync(string ownerId, string id)
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000);
                var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, default);
                if (payment is null || payment.Status != "needs_customer_action") return;
                try
                {
                    var polled = await filler.PollChallengeAsync(id, default);
                    if (polled is null)
                    {
                        await db.MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, DateTimeOffset.UtcNow, default);
                        return;
                    }
                    if (polled.Status is "filled" or "failed" || polled.Completed)
                    {
                        await ApplyFillAsync(ownerId, id, polled.Completed ? polled with { Status = "filled" } : polled, default);
                        return;
                    }
                }
                catch
                {
                    // Keep watching until the challenge expires or the merchant page settles.
                }
            }
        }
        catch
        {
            // The challenge session is closed by expiry or a later status read.
        }
    }

    private async Task<WalletVaultPayment?> ExpireIfNeeded(string ownerId, string id, CancellationToken ct)
    {
        var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
        if (payment?.Status == "needs_customer_action" && payment.ChallengeExpiresAt is { } until && until <= DateTimeOffset.UtcNow)
        {
            await filler.CloseChallengeAsync(id);
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, DateTimeOffset.UtcNow, ct);
            return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
        }
        if (payment?.Status == "failed") await filler.CloseChallengeAsync(id);
        return payment;
    }
}
