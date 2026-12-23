using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using RePay.Vault.Bridge;

namespace RePay.Vault;

internal static class VaultBridgeEndpoints
{
    public static void MapSandboxCardBridge(this WebApplication app, VaultStore store, VaultBridgeVerifier verifier)
    {
        // Not CORS-enabled, not a public wallet API. Every request is signed by
        // the wallet server after checking its authenticated owner and CSRF.
        app.MapPost(VaultBridgeProtocol.Path, async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength is > VaultBridgeProtocol.MaxBodyBytes)
                return Results.BadRequest();
            byte[] body;
            try
            {
                using var buffer = new MemoryStream();
                var block = new byte[VaultBridgeProtocol.MaxBodyBytes + 1];
                int n;
                while ((n = await ctx.Request.Body.ReadAsync(block.AsMemory(), ct)) > 0)
                {
                    if (buffer.Length + n > VaultBridgeProtocol.MaxBodyBytes) return Results.BadRequest();
                    buffer.Write(block, 0, n);
                }
                body = buffer.ToArray();
            }
            catch (BadHttpRequestException) { return Results.BadRequest(); }
            string? Header(string name) => ctx.Request.Headers[name].Count == 1 ? ctx.Request.Headers[name].ToString() : null;
            if (!verifier.TryAuthenticate(Header(VaultBridgeProtocol.TimestampHeader), Header(VaultBridgeProtocol.NonceHeader),
                Header(VaultBridgeProtocol.SignatureHeader), body, DateTimeOffset.UtcNow, out var nonce, out var signedSeconds))
                return Results.Unauthorized();
            try
            {
                if (!await store.TryClaimBridgeNonceAsync(nonce, signedSeconds, ct))
                    return Results.Unauthorized();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return Results.StatusCode(503); } // fail closed; no in-memory fallback
            VaultBridgeRequest? request;
            try { request = JsonSerializer.Deserialize<VaultBridgeRequest>(body, VaultBridgeProtocol.Json); }
            catch (JsonException) { return Results.BadRequest(); }
            if (request is null || !request.Valid()) return Results.BadRequest();
            try
            {
                switch (request.Operation)
                {
                    case "list":
                        var cards = await store.ListAsync(request.Owner, ct);
                        return Results.Json(new VaultBridgeList(cards.Select(c => new VaultBridgeCard(c.Id.ToString("N"), c.Brand, c.Last4, c.IsPrimary, c.AgentEnabled, c.IsTest)).ToArray()), VaultBridgeProtocol.Json);
                    case "add":
                        var fixture = request.Fixture switch { "visa"=>VaultFixture.Visa, "mastercard"=>VaultFixture.Mastercard, "mada"=>VaultFixture.Mada, _=>throw new InvalidOperationException() };
                        await store.AddFixtureAsync(request.Owner, fixture, ct);
                        return Results.NoContent();
                    case "primary":
                        return await store.SetPrimaryAsync(request.Owner, request.Card!.Value, ct) ? Results.NoContent() : Results.NotFound();
                    case "agent":
                        return await store.SetAgentEnabledAsync(request.Owner, request.Card!.Value, request.Enabled!.Value, ct) ? Results.NoContent() : Results.NotFound();
                    case "remove":
                        return await store.DeleteAsync(request.Owner, request.Card!.Value, ct) ? Results.NoContent() : Results.NotFound();
                    default: return Results.BadRequest();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return Results.StatusCode(503); } // do not log credentials or database details
        }).RequireRateLimiting("vault-bridge");
    }
}
