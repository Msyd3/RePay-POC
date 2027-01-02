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
        if (IsSettled(payment.Status))
        {
            if (payment.Status is "denied" or "expired" or "failed")
                await filler.CloseChallengeAsync(id);
            return decision.Decision is "approve" or "deny" ? payment : null;
        }
        if (payment.Status == "needs_cvv" && decision.Decision == "approve")
        {
            if (!WalletCardVaultRules.ValidCvv(cvv, payment.Brand)) return null;
            return await FillClaimedAsync(ownerId, payment, cvv, ct);
        }
        if (payment.Status != "pending") return await WaitForFillAsync(ownerId, id, ct);
        if (decision.Decision == "deny")
        {
            if (!await db.DenyWalletVaultPaymentAsync(ownerId, id, decision, now, ct))
                return await WaitForFillAsync(ownerId, id, ct);
            await filler.CloseChallengeAsync(id);
            return await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct);
        }
        if (decision.Decision != "approve") return null;
        if (!WalletCardVaultRules.ValidCvv(cvv, payment.Brand)) return null;
        if (!await db.ClaimWalletVaultFillAsync(ownerId, id, ct))
            return await WaitForFillAsync(ownerId, id, ct);
        if (!await db.ConsumeWalletVaultPaymentAsync(ownerId, id, decision, now, ct))
        {
            await db.ReleaseWalletVaultFillAsync(ownerId, id, ct);
            return await WaitForFillAsync(ownerId, id, ct);
        }
        try
        {
            var filled = await FillAsync(ownerId, payment, cvv, ct);
            if (filled is null) await db.ReleaseWalletVaultFillAsync(ownerId, id, ct);
            return filled;
        }
        catch
        {
            await db.ReleaseWalletVaultFillAsync(ownerId, id, ct);
            throw;
        }
    }

    // Authenticate the wallet owner before creating a short-lived browser
    // navigation grant. The agent never receives the issuer form or grant.
    public async Task<string?> AuthorizeBankBrowserLaunchAsync(string ownerId, string id, CancellationToken ct)
    {
        var payment = await ExpireIfNeeded(ownerId, id, ct);
        var cfg = options.Value;
        if (payment is null || payment.Status != "needs_customer_action"
            || !WalletCardVaultRules.IsTrustedPaymentCheckout(payment.CheckoutUrl, payment.MerchantHost, cfg.WalletPaymentCheckoutHosts))
            return null;
        var token = filler.AuthorizeBankBrowserLaunch(id);
        if (token is null) return null;
        var api = cfg.WalletSplitFrontendEnabled ? cfg.WalletSplitApiBaseUrl : cfg.WalletBaseUrl;
        return api.TrimEnd('/') + "/api/wallet/approvals/" + id + "/bank-challenge?token=" + Uri.EscapeDataString(token);
    }

    public async Task<BankChallengeLaunch?> TakeBankLaunchAsync(string id, string? token, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id) || !filler.LaunchTokenMatches(id, token)) return null;
        var launch = await filler.TakeBankLaunchAsync(id, token);
        if (launch is null) return null;
        var cfg = options.Value;
        if (WalletCardVaultRules.IsIsolatedTestCheckout(launch.Url, "127.0.0.1", cfg)) return launch;
        return LiveCheckoutPolicy.IsApprovedBankLaunch(launch, cfg.WalletBankChallengeHosts) ? launch : null;
    }

    public async Task<CheckoutChallengeView?> ReadChallengeAsync(string ownerId, string id, CancellationToken ct)
    {
        var payment = await ExpireIfNeeded(ownerId, id, ct);
        if (payment is null || payment.Status != "needs_customer_action"
            || !WalletCardVaultRules.IsIsolatedTestCheckout(payment.CheckoutUrl, payment.MerchantHost, options.Value)) return null;
        return await filler.ReadChallengeAsync(id, ct);
    }

    public async Task<WalletVaultPayment?> ContinueChallengeAsync(string ownerId, string id, string? code, IReadOnlyDictionary<string, string>? fields, CancellationToken ct)
    {
        var payment = await ExpireIfNeeded(ownerId, id, ct);
        if (payment is null || payment.Status != "needs_customer_action"
            || !WalletCardVaultRules.IsIsolatedTestCheckout(payment.CheckoutUrl, payment.MerchantHost, options.Value)) return null;
        if (string.IsNullOrWhiteSpace(code) && (fields is null || fields.Count == 0)) return null;
        if (!await db.ConsumeChallengeAsync(ownerId, id, DateTimeOffset.UtcNow, ct)) return null;
        var result = await filler.ContinueChallengeAsync(id, code, fields, ct);
        return await ApplyFillAsync(ownerId, id, result, ct);
    }

    private async Task<WalletVaultPayment?> FillAsync(string ownerId, WalletVaultPayment payment, string? cvv, CancellationToken ct)
    {
        var key = VaultCardCrypto.ParseKey(options.Value.WalletCardVaultKey);
        if (key is null) return null;
        if (!WalletCardVaultRules.ValidCvv(cvv, payment.Brand)) return null;
        var opened = await db.OpenWalletVaultCardAsync(ownerId, payment.CardId, key, ct);
        if (opened is null)
        {
            await db.MarkWalletVaultPaymentAsync(ownerId, payment.Id, "failed", null, DateTimeOffset.UtcNow, ct, reason: "fill_error");
            return await db.ReadWalletVaultPaymentAsync(ownerId, payment.Id, DateTimeOffset.UtcNow, ct);
        }
        var secret = cvv;
        try
        {
            var fill = await filler.FillAndSubmitAsync(new CheckoutFillRequest(
                payment.Id, payment.CheckoutUrl, payment.MerchantHost, payment.AmountMinor, payment.Currency,
                opened.Value.Pan, opened.Value.Month, opened.Value.Year, opened.Value.Name, secret, 0, payment.RequiresPreparedSession), ct);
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
            var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, now, ct);
            var isolated = payment is not null && WalletCardVaultRules.IsIsolatedTestCheckout(payment.CheckoutUrl, payment.MerchantHost, options.Value);
            var action = isolated
                ? api.TrimEnd('/') + "/api/wallet/approvals/" + id + "/bank-challenge?token=" + Uri.EscapeDataString(fill.LaunchToken ?? "")
                : options.Value.WalletBaseUrl.TrimEnd('/') + "/approval/" + id + "/verify/";
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "needs_customer_action", null, now, ct, action, challengeExpiresAt: now + WalletCardVaultRules.ChallengeLifetime);
            _ = WatchChallengeAsync(ownerId, id);
        }
        else
        {
            var reference = fill.Completed ? "pay_" + Guid.NewGuid().ToString("N") : null;
            await db.MarkWalletVaultPaymentAsync(ownerId, id, fill.Completed ? "filled" : "failed", reference, now, ct,
                reason: fill.Completed ? null : FillReason(fill.Status));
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
                        await db.MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, DateTimeOffset.UtcNow, default, reason: "expired");
                        return;
                    }
                    if (polled.Status is "filled" or "failed" or "checkout_outcome_unknown" || polled.Completed)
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
            await db.MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, DateTimeOffset.UtcNow, ct, reason: "expired");
            return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
        }
        if (payment?.Status == "failed") await filler.CloseChallengeAsync(id);
        return payment;
    }

    private async Task<WalletVaultPayment?> FillClaimedAsync(string ownerId, WalletVaultPayment payment, string? cvv, CancellationToken ct)
    {
        if (!await db.ClaimWalletVaultFillAsync(ownerId, payment.Id, ct))
            return await WaitForFillAsync(ownerId, payment.Id, ct);
        try
        {
            var filled = await FillAsync(ownerId, payment, cvv, ct);
            if (filled is null) await db.ReleaseWalletVaultFillAsync(ownerId, payment.Id, ct);
            return filled;
        }
        catch
        {
            await db.ReleaseWalletVaultFillAsync(ownerId, payment.Id, ct);
            throw;
        }
    }

    private async Task<WalletVaultPayment?> WaitForFillAsync(string ownerId, string id, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            var payment = await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
            if (payment is null) return null;
            if (IsSettled(payment.Status) || payment.Status == "needs_cvv") return payment;
            await Task.Delay(250, ct);
        }
        return await db.ReadWalletVaultPaymentAsync(ownerId, id, DateTimeOffset.UtcNow, ct);
    }

    private static bool IsSettled(string status) =>
        status is "filled" or "failed" or "denied" or "expired" or "needs_customer_action";

    internal static string FillReason(string? status) => status switch
    {
        "checkout_form_not_found" or "checkout_fields_missing" or "checkout_form_rejected" or "checkout_submit_missing" => "checkout_form_not_found",
        "amount_mismatch" => "amount_mismatch",
        "checkout_outcome_unknown" => "checkout_outcome_unknown",
        "out_of_stock" => "out_of_stock",
        "variant_not_found" => "variant_not_found",
        "cart_failed" => "cart_failed",
        "merchant_details_required" => "merchant_details_required",
        "failed" => "bank_declined",
        "challenge_expired" or "checkout_session_expired" => "expired",
        _ => "fill_error"
    };
}
