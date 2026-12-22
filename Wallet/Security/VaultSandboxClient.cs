using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using RePay.Vault.Bridge;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

// A server-to-server adapter, never an agent tool. URL is pinned to the
// isolated RePay-owned sandbox. No identity data other than the canonical UUID.
public sealed class VaultSandboxClient(HttpClient client, IOptions<RePayOptions> options)
{
    private static readonly Uri Destination = new("https://repay-vault-sandbox-xafzm7.tarout.app" + VaultBridgeProtocol.Path);
    public async Task<IResult> ExecuteAsync(string userId, string operation, CancellationToken ct, string? fixture = null, string? card = null, bool? enabled = null)
    {
        if (!options.Value.WalletVaultSandboxEnabled || !Guid.TryParse(userId, out var owner) || owner == Guid.Empty)
            return Results.StatusCode(503);
        Guid? cardId = null;
        if (card is not null)
        {
            if (!WalletSecurity.IsOpaqueReviewId(card) || !Guid.TryParseExact(card, "N", out var parsed)) return Results.BadRequest();
            cardId = parsed;
        }
        var request = new VaultBridgeRequest(owner, operation, fixture, cardId, enabled);
        if (!request.Valid()) return Results.BadRequest();
        var key = VaultBridgeProtocol.ParseKey(options.Value.WalletVaultSandboxBridgeKey);
        if (key is null) return Results.StatusCode(503);
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(request, VaultBridgeProtocol.Json);
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var nonce = VaultBridgeProtocol.NewNonce();
            using var message = new HttpRequestMessage(HttpMethod.Post, Destination);
            message.Content = new ByteArrayContent(body);
            message.Content.Headers.ContentType = new("application/json");
            message.Headers.Add(VaultBridgeProtocol.TimestampHeader, time);
            message.Headers.Add(VaultBridgeProtocol.NonceHeader, nonce);
            message.Headers.Add(VaultBridgeProtocol.SignatureHeader, VaultBridgeProtocol.Sign(key, time, nonce, body));
            using var response = await client.SendAsync(message, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && operation != "list") return Results.NotFound();
            if (operation != "list") return response.StatusCode == System.Net.HttpStatusCode.NoContent ? Results.NoContent() : Results.StatusCode(503);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return Results.StatusCode(503);
            var data = await response.Content.ReadAsByteArrayAsync(ct);
            if (data.Length > 8192) return Results.StatusCode(503);
            var list = JsonSerializer.Deserialize<VaultBridgeList>(data, VaultBridgeProtocol.Json);
            if (list is null || !list.Valid()) return Results.StatusCode(503);
            return Results.Ok(new { backend = "vault", cards = list.Cards });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return Results.StatusCode(503); } // no upstream detail or credentials exposed
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
