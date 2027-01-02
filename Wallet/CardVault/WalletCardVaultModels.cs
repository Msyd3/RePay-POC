using System.Text.Json.Serialization;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletVaultCard(string Id, string Brand, string Last4, int ExpiryMonth, int ExpiryYear, bool AgentEnabled = false);

public sealed record WalletVaultPayment(
    string Id, string OwnerId, string CardId, string MerchantId, string MerchantName, string MerchantHost,
    string CheckoutUrl, long AmountMinor, string Currency, string QuoteVersion, string Status, DateTimeOffset ExpiresAt,
    string Brand, string Last4, string? PaymentReference, string? ActionUrl = null, bool? RequiresCvv = null,
    DateTimeOffset? ChallengeExpiresAt = null, string? FallbackUrl = null, string? AgentName = null, string? ProductName = null,
    string? FailureReason = null, bool AgentVerified = false, string? AgentKey = null,
    DateTimeOffset? CreatedAt = null, DateTimeOffset? UpdatedAt = null, bool RequiresPreparedSession = false,
    long? RequestedAmountMinor = null);

public static class WalletPaymentReasons
{
    public static (string Ar, string En)? Label(string? code) => code switch
    {
        "customer_denied" => ("رفض المستخدم الموافقة", "The user declined the approval"),
        "card_removed" => ("حُذفت البطاقة", "The card was removed"),
        "expired" => ("انتهت صلاحية الطلب", "The request expired"),
        "checkout_form_not_found" => ("صفحة الدفع لا تحتوي على نموذج بطاقة", "The checkout page has no card form"),
        "checkout_outcome_unknown" => ("لم نتأكد من نتيجة الدفع، لا تعِد المحاولة قبل التحقق من المتجر", "Payment outcome is unknown; do not retry before verifying with the merchant"),
        "bank_declined" => ("رفض البنك العملية", "The bank declined the payment"),
        "fill_error" => ("تعذر تعبئة بيانات الدفع", "Card details could not be filled"),
        "merchant_login_required" => ("يلزم تسجيل الدخول إلى المتجر", "Sign in to the store to continue"),
        "merchant_signup_required" => ("يلزم إنشاء حساب في المتجر", "Create a store account to continue"),
        "merchant_verification_required" => ("يلزم إكمال تحقق المتجر", "Complete the store verification to continue"),
        "merchant_details_required" => ("يلزم إدخال بيانات التوصيل في المتجر", "Enter the delivery details on the store checkout"),
        "amount_mismatch" => ("المبلغ النهائي أعلى من المبلغ المعتمد", "The checkout total is higher than the approved amount"),
        "out_of_stock" => ("المنتج غير متوفر", "The product is out of stock"),
        "variant_not_found" => ("الخيار المطلوب غير موجود", "The requested option was not found"),
        "cart_failed" => ("تعذر إضافة المنتج إلى السلة", "The product could not be added to the cart"),
        "variant_required" => ("يلزم اختيار خيار المنتج", "A product option must be selected"),
        "merchant_unsupported" => ("صفحة المتجر غير مدعومة", "This store page is not supported"),
        _ => null
    };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletVaultCardInput(string? CardholderName, string? Number, int? ExpiryMonth, int? ExpiryYear, string? Expiry);

public sealed record AgentCardView(string Id, string Brand, string Last4);

public static class WalletCardSelection
{
    // The current wallet displays the first saved card (created_at order) as primary.
    // Do not silently select a disabled card or an ambiguous alternative.
    public static WalletVaultCard? Select(IReadOnlyList<WalletVaultCard> saved, string? requestedId)
    {
        if (!string.IsNullOrWhiteSpace(requestedId)) return saved.FirstOrDefault(c => c.Id == requestedId && c.AgentEnabled);
        if (saved.FirstOrDefault() is { AgentEnabled: true } primary) return primary;
        var enabled = saved.Where(c => c.AgentEnabled).Take(2).ToArray();
        return enabled.Length == 1 ? enabled[0] : null;
    }
}

public sealed record AgentPaymentView(
    string RequestId, string Status, string? ApprovalUrl, string ApprovalId, string MerchantName,
    long AmountMinor, string Currency, string? Brand, string? Last4, string? PaymentReference, string? ActionUrl, string? FallbackUrl, string? CustomerInstruction,
    string? ProductName, string? Reason, string? CheckoutMode = null, bool TestMode = false, string? MerchantSiteUrl = null,
    long? NewAmountMinor = null);

public sealed record CheckoutFillRequest(string PaymentId, string CheckoutUrl, string MerchantHost, long AmountMinor, string Currency,
    string Pan, int ExpiryMonth, int ExpiryYear, string CardholderName, string? Cvv, long OverageCapMinor = 0, bool RequiresPreparedSession = false);

public sealed record CheckoutPrepareRequest(string PaymentId, string OwnerId, string ProductUrl, string MerchantHost, int Quantity,
    string? Variant, string? Notes, long AmountMinor, long OverageCapMinor, string? CookiesJson, bool PreparedCheckoutOnly = false, bool SandboxOnly = false, AgentCheckoutDelivery? Delivery = null);

public sealed record CheckoutOption(string Name, string[] Values);

public sealed record CheckoutPrepareResult(string Status, long? TotalMinor = null, string? CookiesJson = null, bool NeedsShipping = false, CheckoutOption[]? Options = null);

public sealed class ProductHandoffSession
{
    public required string PaymentId { get; init; }
    public required string OwnerId { get; init; }
    public required string MerchantHost { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public string? DemoStep { get; init; }
    public string[] DemoFields { get; init; } = [];
    public string? LatestFrame { get; set; }
    public bool CardFillActive { get; set; }
    public Func<string, Task>? SendInputAsync { get; init; }
}

public sealed record CheckoutChallengeField(string Name, string Label, string Type);

public sealed record CheckoutChallengeView(string Type, string Prompt, IReadOnlyList<CheckoutChallengeField> Fields, string? ScreenshotDataUrl);

public sealed record CheckoutFillResult(bool Completed, string Status, CheckoutChallengeView? Challenge = null, string? LaunchToken = null);

public sealed record BankChallengeLaunch(string Method, string Url, IReadOnlyDictionary<string, string> Fields);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletChallengeInput(string? Code, Dictionary<string, string>? Fields);

public interface ICheckoutFiller
{
    Task<CheckoutFillResult> FillAndSubmitAsync(CheckoutFillRequest request, CancellationToken ct);
    Task<CheckoutPrepareResult> PrepareProductAsync(CheckoutPrepareRequest request, CancellationToken ct);
    Task<bool> ResumeHandoffAsync(string paymentId, CancellationToken ct);
    ProductHandoffSession? FindHandoff(string paymentId);
    Task<CheckoutChallengeView?> ReadChallengeAsync(string paymentId, CancellationToken ct);
    Task<CheckoutFillResult> ContinueChallengeAsync(string paymentId, string? code, IReadOnlyDictionary<string, string>? fields, CancellationToken ct);
    Task CloseChallengeAsync(string paymentId);
    Task<BankChallengeLaunch?> TakeBankLaunchAsync(string paymentId, string? token);
    string? AuthorizeBankBrowserLaunch(string paymentId);
    Task<CheckoutFillResult?> PollChallengeAsync(string paymentId, CancellationToken ct);
    bool LaunchTokenMatches(string paymentId, string? token);
}

public static class WalletCardVaultRules
{
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AgentGrantLifetime = TimeSpan.FromHours(12);
    public const int MaxCards = 8;

    public static bool ValidMerchantId(string? value) =>
        value is { Length: >= 1 and <= 100 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool ValidMerchantName(string? value) =>
        value is { Length: >= 1 and <= 120 } && !value.Any(char.IsControl);

    public static bool ValidCvv(string? value, string? brand) =>
        value is not null && value.Length == (brand == "Amex" ? 4 : 3) && value.All(char.IsDigit);

    public static bool ValidCardholder(string? value) =>
        value is { Length: >= 1 and <= 80 } && !value.Any(char.IsControl);

    public static string? NormalizeHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s.Contains("://", StringComparison.Ordinal)) s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
        s = s.Split('/')[0].Split('?')[0].Split('#')[0];
        if (s.Contains('@')) s = s[(s.LastIndexOf('@') + 1)..];
        if (s.Contains(':')) s = s[..s.IndexOf(':')];
        if (s.Length is 0 or > 253 || s.Contains(' ') || !s.Contains('.') || s.StartsWith('.') || s.EndsWith('.') || s.Contains(".."))
            return null;
        return s;
    }

    // A navigation link, never a credential-submission endpoint. Bind it to
    // the checkout's canonical DNS host; never take a link from merchant text.
    public static string? MerchantSiteUrl(string host)
    {
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.')
            || host.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return null;
        return TryCheckoutUrl("https://" + host + "/", host, false, out var url) ? url : null;
    }

    // Live checkout hosts must be exact, explicitly reviewed public DNS names.
    // No live checkout or issuer is authorized by an empty list.
    public static bool IsTrustedPaymentHostShape(string? host) =>
        host is { Length: > 0 and <= 120 } && Uri.CheckHostName(host) == UriHostNameType.Dns
        && host.Equals(host.Trim().ToLowerInvariant(), StringComparison.Ordinal)
        && host.Contains('.') && !host.EndsWith('.')
        && !new[] { ".test", ".local", ".localhost", ".internal", ".invalid", ".example", ".onion" }.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal));

    public static bool IsTrustedPaymentCheckout(string url, string host, IReadOnlyList<string> trustedHosts) =>
        IsTrustedPaymentHostShape(host)
        && trustedHosts.Contains(host, StringComparer.Ordinal)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443 && uri.UserInfo.Length == 0 && uri.IdnHost.Equals(host, StringComparison.Ordinal);

    public static bool IsIsolatedTestCheckout(string? url, string host, RePayOptions cfg) =>
        cfg.WalletCheckoutAllowLoopback && !cfg.RequireDurableDatabase && host == "127.0.0.1"
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
        && uri.IdnHost == "127.0.0.1" && uri.UserInfo.Length == 0;

    public static bool TryCheckoutUrl(string? raw, string merchantHost, bool allowLoopback, out string url)
    {
        url = "";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && !(allowLoopback && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (host != merchantHost && !host.EndsWith("." + merchantHost, StringComparison.Ordinal)) return false;
        url = uri.GetLeftPart(UriPartial.Path) + uri.Query;
        return url.Length <= 500;
    }
}
