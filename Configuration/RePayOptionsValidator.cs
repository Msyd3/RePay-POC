using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// Validates only names and URL shapes. Secret values never appear in errors.
public sealed class RePayOptionsValidator : IValidateOptions<RePayOptions>
{
    public ValidateOptionsResult Validate(string? name, RePayOptions options)
    {
        var errors = new List<string>();
        CheckHttps(options.PublicApiBaseUrl, nameof(options.PublicApiBaseUrl), errors);
        CheckHttps(options.ServiceReviewBaseUrl, nameof(options.ServiceReviewBaseUrl), errors);
        CheckHttps(options.WalletBaseUrl, nameof(options.WalletBaseUrl), errors);
        CheckHttps(options.McpBaseUrl, nameof(options.McpBaseUrl), errors);
        if (Uri.TryCreate(options.WalletBaseUrl, UriKind.Absolute, out var wallet)
            && (wallet.AbsolutePath != "/" || !string.IsNullOrEmpty(wallet.Query) || !string.IsNullOrEmpty(wallet.Fragment) || !string.IsNullOrEmpty(wallet.UserInfo)))
            errors.Add("WalletBaseUrl must be an HTTPS origin without any path or credentials.");
        if (options.WalletAuthEnabled && string.IsNullOrWhiteSpace(options.DatabaseConnectionString))
            errors.Add("Wallet authentication requires durable database.");
        if (!string.Equals(options.WalletOtpProvider,"disabled",StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.WalletOtpProvider,"meta",StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase))
            errors.Add("WalletOtpProvider must be disabled, meta, or bevatel.");
        if (string.Equals(options.WalletOtpProvider,"meta",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(options.MetaAccessToken) || string.IsNullOrWhiteSpace(options.MetaPhoneNumberId)))
            errors.Add("Meta verification requires its configured channel.");
        if (string.Equals(options.WalletOtpProvider,"bevatel",StringComparison.OrdinalIgnoreCase)
            && !BevatelOtpClient.IsConfigured(options))
            errors.Add("Bevatel verification requires a configured API key and approved sender ID.");
        if (options.WalletSubscriptionSearchEnabled && !WalletSubscriptionSearchClient.IsConfigured(options))
            errors.Add("Subscription search requires a configured Firecrawl API key.");
        if (options.WalletEmailOtpEnabled && !ResendOtpClient.IsConfigured(options))
            errors.Add("Email verification requires a configured Resend API key and sender address.");
        if (options.WalletSplitFrontendEnabled)
        {
            if (!options.WalletAuthEnabled)
                errors.Add("Split wallet frontend requires wallet authentication.");
            if (!Uri.TryCreate(options.WalletSplitApiBaseUrl, UriKind.Absolute, out var api)
                || api.Scheme != Uri.UriSchemeHttps || api.AbsolutePath != "/"
                || api.Query.Length != 0 || api.Fragment.Length != 0 || api.UserInfo.Length != 0
                || string.Equals(api.GetLeftPart(UriPartial.Authority),options.WalletBaseUrl.TrimEnd('/'),StringComparison.OrdinalIgnoreCase))
                errors.Add("Split wallet API must be a distinct HTTPS origin.");
            if (!options.WalletOrigins.Contains(options.WalletBaseUrl.TrimEnd('/'),StringComparer.Ordinal))
                errors.Add("Split wallet frontend must be explicitly allowed by CORS.");
            if (options.WalletApprovalReadEnabled)
                errors.Add("Split frontend is for the identity and transfer-preview pilot only.");
        }
        if (options.WalletApprovalReadEnabled && !options.WalletAuthEnabled)
            errors.Add("Wallet approval reads require wallet authentication.");
        if (options.WalletCardVaultEnabled && !options.WalletAuthEnabled)
            errors.Add("The card vault requires wallet authentication.");
        if (options.WalletCardVaultEnabled && VaultCardCrypto.ParseKey(options.WalletCardVaultKey) is null)
            errors.Add("The card vault requires a 32-byte base64 wrapping key from secret storage.");
        if (options.WalletMcpEnabled && !options.WalletCardVaultEnabled)
            errors.Add("Wallet MCP payments require the card vault.");
        if (options.WalletMcpEnabled && (string.IsNullOrWhiteSpace(options.WalletMcpSandboxToken) || options.WalletMcpSandboxToken.Length < 16))
            errors.Add("Wallet MCP requires a sandbox token of at least 16 characters.");
        if (options.WalletCheckoutAllowLoopback && options.RequireDurableDatabase)
            errors.Add("Loopback checkout URLs are not allowed when a durable database is required.");
        if (options.WalletPaymentCheckoutHosts.Any(h => !WalletCardVaultRules.IsTrustedPaymentHostShape(h)))
            errors.Add("WalletPaymentCheckoutHosts must contain exact public DNS host names, not URLs, wildcards, or IP addresses.");
        if (options.WalletBankChallengeHosts.Any(h => !WalletCardVaultRules.IsTrustedPaymentHostShape(h)))
            errors.Add("WalletBankChallengeHosts must contain exact independently verified issuer DNS host names.");
        CheckHttps(options.MetaGraphBaseUrl, nameof(options.MetaGraphBaseUrl), errors);
        CheckHttps(options.GroqBaseUrl, nameof(options.GroqBaseUrl), errors);
        CheckHttps(options.GeminiBaseUrl, nameof(options.GeminiBaseUrl), errors);
        if (options.RequireDurableDatabase && string.IsNullOrWhiteSpace(options.DatabaseConnectionString))
            errors.Add("A durable database connection is required.");
        if (!string.IsNullOrEmpty(options.DatabaseSchema)
            && !System.Text.RegularExpressions.Regex.IsMatch(options.DatabaseSchema, @"\A[a-z][a-z0-9_]{0,62}\z"))
            errors.Add("DatabaseSchema must be a valid lowercase PostgreSQL identifier.");
        if (!string.IsNullOrEmpty(options.DatabaseSchema) && string.IsNullOrWhiteSpace(options.DatabaseConnectionString))
            errors.Add("DatabaseSchema requires a PostgreSQL connection.");
        if (!string.IsNullOrWhiteSpace(options.AgentCoreBaseUrl))
            CheckHttps(options.AgentCoreBaseUrl, nameof(options.AgentCoreBaseUrl), errors);
        if (!string.IsNullOrWhiteSpace(options.AgentChannelPath)
            && (!options.AgentChannelPath.StartsWith('/') || options.AgentChannelPath.Contains("://", StringComparison.Ordinal)))
            errors.Add($"{nameof(options.AgentChannelPath)} must be a relative path starting with '/'.");
        if (options.WalletOrigins.Length == 0 || options.WalletOrigins.Any(origin =>
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            errors.Add("WalletOrigins must contain HTTPS origins only.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckHttps(string value, string name, List<string> errors)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            errors.Add($"{name} must be an absolute HTTPS URL.");
    }
}
