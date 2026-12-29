using Microsoft.AspNetCore.Http;
using System.Threading.RateLimiting;

namespace RePay.WhatsAppPoc.Services;

public static class WalletSecurity
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    // A verified login stays signed in for one month (30 days) from login,
    // then logs out automatically. No shorter idle timeout cuts it short.
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromDays(30);
    public static readonly TimeSpan SplitSessionLifetime = TimeSpan.FromDays(30);
    // Session activity (last_seen) is written at most this often per session;
    // reads inside the interval validate without a database write. Idle and
    // absolute expiry semantics are unchanged.
    public static readonly TimeSpan SessionTouchInterval = TimeSpan.FromMinutes(10);
    public const int OtpSendsPerHour = 5;
    public const int OtpSendsPerDay = 15;
    // Paid SMS pilot caps across all phones and replicas, in addition to per-phone/IP limits.
    public const int SmsSendsPerHour = 100;
    public const int SmsSendsPerDay = 500;
    public const string Cookie = "__Host-repay-wallet";

    public static bool IsWalletHost(HttpContext context, RePayOptions options) =>
        Uri.TryCreate(options.WalletBaseUrl, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && string.Equals(context.Request.Host.Host, url.IdnHost, StringComparison.OrdinalIgnoreCase)
        && (context.Request.Host.Port is null || context.Request.Host.Port == url.Port);

    public static bool IsSplitFrontend(HttpContext context, RePayOptions options) =>
        options.WalletSplitFrontendEnabled
        && Uri.TryCreate(options.WalletSplitApiBaseUrl, UriKind.Absolute, out var api)
        && api.Scheme == Uri.UriSchemeHttps
        && string.Equals(context.Request.Host.Host, api.IdnHost, StringComparison.OrdinalIgnoreCase)
        && (context.Request.Host.Port is null || context.Request.Host.Port == api.Port)
        && string.Equals(context.Request.Headers.Origin.ToString(), options.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal);

    public static string? ReadWalletToken(HttpContext context, RePayOptions options)
    {
        // The GitHub Pages mode accepts only an explicit authorization header.
        // Never fall back to ambient cookies across origins or accept query tokens.
        string? token;
        if (IsSplitFrontend(context, options))
        {
            var values = context.Request.Headers.Authorization;
            if (values.Count != 1) return null;
            var header = values.ToString();
            token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
        }
        else if (IsWalletHost(context, options))
            token = context.Request.Cookies.TryGetValue(Cookie, out var value) ? value : null;
        else return null;
        return ConversationStore.ValidWalletToken(token) ? token : null;
    }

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
            || path.StartsWithSegments("/api/session") || path.StartsWithSegments("/api/subscriptions")
            || path.StartsWithSegments("/subscriptions") || path.StartsWithSegments("/vault-checkout");
    }

    public static void ApplyHeaders(HttpContext context, RePayOptions options)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
        headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; frame-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
        headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        if (IsWalletHost(context, options)) headers["Strict-Transport-Security"] = "max-age=31536000";
        headers.CacheControl = "no-store, max-age=0";
    }
}
