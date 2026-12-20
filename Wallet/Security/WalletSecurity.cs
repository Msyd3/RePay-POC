using Microsoft.AspNetCore.Http;
using System.Threading.RateLimiting;

namespace RePay.WhatsAppPoc.Services;

public static class WalletSecurity
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(30);
    public const int OtpSendsPerHour = 5;
    public const int OtpSendsPerDay = 15;
    public const string Cookie = "__Host-repay-wallet";

    public static bool IsWalletHost(HttpContext context, RePayOptions options) =>
        Uri.TryCreate(options.WalletBaseUrl, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && string.Equals(context.Request.Host.Host, url.IdnHost, StringComparison.OrdinalIgnoreCase)
        && (context.Request.Host.Port is null || context.Request.Host.Port == url.Port);

    public static bool IsLegacyPreviewAllowed(RePayOptions options) =>
        options.LegacyTransferPreviewEnabled && !options.WalletAuthEnabled;

    public static bool IsOpaqueReviewId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Use the connection IP, not an untrusted X-Forwarded-For header. Configure
    // host-managed trusted proxy forwarding before using per-client IP limits.
    public static RateLimitPartition<string> IpLimit(HttpContext context, int limit) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions {
                PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            });

    public static bool IsWalletRequest(HttpContext ctx, RePayOptions options)
    {
        var path = ctx.Request.Path;
        return IsWalletHost(ctx, options) || path.StartsWithSegments("/wallet")
            || path.StartsWithSegments("/wallet-static") || path.StartsWithSegments("/profile")
            || path.StartsWithSegments("/login") || path.StartsWithSegments("/otp")
            || path.StartsWithSegments("/cards") || path.StartsWithSegments("/add-card")
            || path.StartsWithSegments("/transactions") || path.StartsWithSegments("/approval")
            || path.StartsWithSegments("/summary") || path.StartsWithSegments("/api/wallet")
            || path.StartsWithSegments("/api/auth") || path.StartsWithSegments("/api/profile")
            || path.StartsWithSegments("/api/session");
    }

    public static void ApplyHeaders(HttpContext context, RePayOptions options)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
        headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
        headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        if (IsWalletHost(context, options)) headers["Strict-Transport-Security"] = "max-age=31536000";
        headers.CacheControl = "no-store, max-age=0";
    }
}
