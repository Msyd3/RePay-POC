using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletHandoffEndpoints
{
    public static void MapWalletHandoffApi(this WebApplication app)
    {
        app.MapGet("/api/wallet/handoff/{id}", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, ICheckoutFiller filler, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) return owner.Result;
            var payment = await db.ReadWalletVaultPaymentAsync(owner.UserId!, id, DateTimeOffset.UtcNow, ct);
            if (payment is null) return Results.NotFound();
            var session = filler.FindHandoff(id);
            if (session is null || session.OwnerId != owner.UserId) return Results.NotFound();
            return Results.Ok(new
            {
                id,
                status = payment.Status,
                reason = payment.FailureReason,
                merchantHost = payment.MerchantHost,
                expiresAt = session.ExpiresAt,
                demoStep = session.DemoStep,
                demoFields = session.DemoFields,
                merchantOriginAuthRequired = session.MerchantOriginAuthRequired,
                merchantSiteUrl = session.DemoStep is null ? WalletCardVaultRules.MerchantSiteUrl(payment.MerchantHost) : null,
                viewport = new { width = 390, height = 844 }
            });
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/handoff/{id}/input", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, ICheckoutFiller filler, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var session = filler.FindHandoff(id);
            if (session is null || session.OwnerId != owner.UserId) return Results.NotFound();
            if (session.MerchantOriginAuthRequired) return Results.Conflict(new { error = "merchant_origin_auth_required" });
            if (session.DemoStep is not null) return Results.BadRequest(new { error = "demo_step_required" });
            if (session.SendInputAsync is null) return Results.NotFound();
            if (session.CardFillActive) return Results.Conflict(new { error = "card_entry_in_progress" });
            var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
            await session.SendInputAsync(body.GetRawText());
            return Results.Ok(new { ok = true });
        }).RequireRateLimiting("wallet-auth");

        app.MapPost("/api/wallet/handoff/{id}/complete", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, ICheckoutFiller filler, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var payment = await db.ReadWalletVaultPaymentAsync(owner.UserId!, id, DateTimeOffset.UtcNow, ct);
            if (payment is null) return Results.NotFound();
            if (payment.Status != "needs_customer_action") return Results.Conflict(new { error = "handoff_not_pending" });
            var session = filler.FindHandoff(id);
            if (session is null || session.OwnerId != owner.UserId) return Results.NotFound();
            if (session.DemoStep is { } demoStep)
            {
                if (payment.Status != "needs_customer_action" || ctx.Request.ContentLength is > 256)
                    return Results.BadRequest(new { error = "invalid_demo_step" });
                var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
                if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 1
                    || !body.TryGetProperty("demoStep", out var step) || step.ValueKind != JsonValueKind.String
                    || step.GetString() != demoStep)
                    return Results.BadRequest(new { error = "invalid_demo_step" });
                if (!await ProductCheckoutBrowser.AdvanceDemoAsync(id, step.GetString()!, ct))
                    return Results.Conflict(new { error = "demo_step_changed" });
            }
            var prepared = await ProductCheckoutBrowser.ResumeAsync(id, ct);
            if (prepared.Status is "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required")
            {
                var next = filler.FindHandoff(id);
                if (next is null || payment.ActionUrl is null) return Results.NotFound();
                await db.SetWalletPaymentHandoffAsync(owner.UserId!, id, prepared.Status, payment.ActionUrl, next.ExpiresAt, ct);
                return Results.Ok(new { status = "needs_customer_action", reason = prepared.Status, demoStep = next.DemoStep, demoFields = next.DemoFields, merchantOriginAuthRequired = next.MerchantOriginAuthRequired, merchantSiteUrl = next.DemoStep is null ? WalletCardVaultRules.MerchantSiteUrl(payment.MerchantHost) : null });
            }
            if (prepared.Status != "ready")
            {
                await db.MarkWalletVaultPaymentAsync(owner.UserId!, id, "failed", null, DateTimeOffset.UtcNow, ct, reason: prepared.Status);
                return Results.Ok(new { status = "failed", reason = prepared.Status, newAmountMinor = prepared.TotalMinor });
            }
            if (prepared.TotalMinor is not > 0 || prepared.TotalMinor.Value != payment.AmountMinor)
            {
                var reason = prepared.TotalMinor is not > 0 ? "amount_unavailable" : "amount_mismatch";
                await db.MarkWalletVaultPaymentAsync(owner.UserId!, id, "failed", null, DateTimeOffset.UtcNow, ct, reason: reason);
                await filler.CloseChallengeAsync(id);
                return Results.Ok(new { status = "failed", reason, newAmountMinor = prepared.TotalMinor });
            }
            await db.SetWalletPaymentPendingAsync(owner.UserId!, id, ct);
            return Results.Ok(new { status = "pending", approvalUrl = options.Value.WalletBaseUrl.TrimEnd('/') + "/approval/" + id + "/" });
        }).RequireRateLimiting("wallet-auth");

        app.MapGet("/api/wallet/handoff/{id}/events", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, ICheckoutFiller filler, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct);
            if (owner.Result is not null) { ctx.Response.StatusCode = owner.Result is IStatusCodeHttpResult status ? status.StatusCode ?? 401 : 401; return; }
            var session = filler.FindHandoff(id);
            if (session is null || session.OwnerId != owner.UserId) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-store";
            while (!ct.IsCancellationRequested)
            {
                var live = filler.FindHandoff(id);
                if (live is null) break;
                var payload = live.CardFillActive
                    ? JsonSerializer.Serialize(new { type = "paused", reason = "card_entry" })
                    : JsonSerializer.Serialize(new { type = "frame", mime = "image/jpeg", data = live.LatestFrame });
                await ctx.Response.WriteAsync("data: " + payload + "\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
                await Task.Delay(400, ct);
            }
        }).RequireRateLimiting("wallet-auth");

        app.MapDelete("/api/wallet/merchant-sessions/{host}", async (string host, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct) =>
        {
            var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
            if (owner.Result is not null) return owner.Result;
            var normalized = WalletCardVaultRules.NormalizeHost(host);
            if (normalized is null) return Results.NotFound();
            await db.DeleteWalletMerchantSessionAsync(owner.UserId!, normalized, ct);
            return Results.NoContent();
        }).RequireRateLimiting("wallet-auth");

        app.Map("/api/wallet/handoff/{id}/stream", async (string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, ICheckoutFiller filler) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            var owner = await OwnerAsync(ctx, options.Value, db, ctx.RequestAborted);
            if (owner.Result is not null) { ctx.Response.StatusCode = 401; return; }
            var session = filler.FindHandoff(id);
            if (session is null || session.OwnerId != owner.UserId) { ctx.Response.StatusCode = 404; return; }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[8192];
            while (socket.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
            {
                var live = filler.FindHandoff(id);
                if (live is null) break;
                var outbound = live.CardFillActive
                    ? JsonSerializer.Serialize(new { type = "paused", reason = "card_entry" })
                    : JsonSerializer.Serialize(new { type = "frame", mime = "image/jpeg", data = live.LatestFrame, width = 390, height = 844 });
                await socket.SendAsync(Encoding.UTF8.GetBytes(outbound), WebSocketMessageType.Text, true, ctx.RequestAborted);
                var receive = socket.ReceiveAsync(buffer, ctx.RequestAborted);
                var finished = await Task.WhenAny(receive, Task.Delay(400, ctx.RequestAborted));
                if (finished != receive) continue;
                var result = await receive;
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (live.CardFillActive || live.MerchantOriginAuthRequired || live.SendInputAsync is null) continue;
                var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                await live.SendInputAsync(json);
            }
        });
    }

    private static async Task<(string? UserId, IResult? Result)> OwnerAsync(HttpContext ctx, RePayOptions options, ConversationStore db, CancellationToken ct, bool csrf = false)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!WalletCardVaultEndpoints.WalletReady(ctx, options, db) || !options.WalletCardVaultEnabled) return (null, Results.NotFound());
        var token = WalletSecurity.ReadWalletToken(ctx, options);
        if (csrf && !(token is not null
            && string.Equals(ctx.Request.Headers.Origin.ToString(), options.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal)
            && ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(), ConversationStore.WalletMac(token, "wallet-csrf"))))
            return (null, Results.StatusCode(403));
        if (token is null) return (null, Results.Unauthorized());
        var owner = await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
        if (owner is null) return (null, Results.Unauthorized());
        return (owner.UserId, null);
    }
}
