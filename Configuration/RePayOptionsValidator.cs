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
