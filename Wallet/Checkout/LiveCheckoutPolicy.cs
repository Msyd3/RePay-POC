using System.Text.Json;
using Microsoft.Playwright;

namespace RePay.WhatsAppPoc.Services;

// Conservative browser-checkout contract for independently reviewed HTTPS
// destinations. Never infer an issuer from a page's title, iframe or redirect.
public static class LiveCheckoutPolicy
{
    public static bool IsApprovedBankLaunch(BankChallengeLaunch? launch, IReadOnlyList<string> issuerHosts)
    {
        if (launch is null || launch.Method != "POST"
            || !Uri.TryCreate(launch.Url, UriKind.Absolute, out var target)
            || !WalletCardVaultRules.IsTrustedPaymentCheckout(launch.Url, target.IdnHost, issuerHosts)
            || target.Fragment.Length != 0 || launch.Url.Length > 2048 || target.Query.Length != 0)
            return false;

        // Only the understood EMV 3DS browser challenge request fields.
        // Never forward an arbitrary form, password, code or challenge response.
        if (launch.Fields.Count is < 1 or > 2
            || launch.Fields.Keys.Any(k => k is not ("creq" or "threeDSSessionData"))
            || !launch.Fields.TryGetValue("creq", out var creq)
            || !Base64Url(creq, 4096)
            || launch.Fields.TryGetValue("threeDSSessionData", out var sessionData)
                && (!Base64Url(sessionData, 1024) || sessionData.All(char.IsAsciiDigit)
                    || System.Text.RegularExpressions.Regex.IsMatch(sessionData, "[0-9]{13,}")))
            return false;
        try
        {
            var normalized = creq.Replace('-', '+').Replace('_', '/');
            normalized = normalized.PadRight((normalized.Length + 3) / 4 * 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(normalized));
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in obj.EnumerateObject())
            {
                if (!seen.Add(field.Name) || field.Name is not ("messageType" or "messageVersion" or "threeDSServerTransID" or "acsTransID" or "challengeWindowSize")
                    || field.Value.ValueKind != JsonValueKind.String)
                    return false;
            }
            return Read(obj, "messageType") == "CReq"
                && Read(obj, "messageVersion") is ("2.1.0" or "2.2.0" or "2.3.1")
                && Guid.TryParseExact(Read(obj, "threeDSServerTransID"), "D", out var server) && server != Guid.Empty
                && Guid.TryParseExact(Read(obj, "acsTransID"), "D", out var acs) && acs != Guid.Empty
                && Read(obj, "challengeWindowSize") is ("01" or "02" or "03" or "04" or "05");
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return false; }
    }

    private static bool Base64Url(string s, int max) =>
        s.Length is > 0 && s.Length <= max && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? Read(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    // Receipt success must be conservative: a thank-you path, generic
    // success text, or "authorized" alone is not proof of a captured payment.
    public static bool IsVerifiedReceipt(string? body, long amountMinor, string currency)
    {
        if (body is null || body.Length > 16384 || amountMinor <= 0 || currency != "SAR") return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in obj.EnumerateObject())
                if (!seen.Add(field.Name)) return false;
            var order = Read(obj, "orderId");
            return Read(obj, "paymentStatus") is ("paid" or "captured" or "succeeded")
                && Read(obj, "currency") == currency
                && obj.TryGetProperty("amountMinor", out var amount) && amount.ValueKind == JsonValueKind.Number
                && amount.TryGetInt64(out var minor) && minor == amountMinor
                && order is { Length: >= 1 and <= 100 } && order.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                && !VaultCardCrypto.ContainsCardSecret(order);
        }
        catch (JsonException) { return false; }
    }

    internal static async Task<bool> VerifyReceiptAsync(IPage page, string merchantHost, long amountMinor, string currency)
    {
        if (!WalletCardVaultRules.IsTrustedPaymentCheckout(page.Url, merchantHost, new[] { merchantHost })) return false;
        try
        {
            return IsVerifiedReceipt(await page.Locator("body").InnerTextAsync(new LocatorInnerTextOptions { Timeout = 3000 }), amountMinor, currency);
        }
        catch { return false; }
    }
}
