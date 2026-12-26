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
        var (status,list)=await ExchangeAsync(userId,operation,ct,fixture,card,enabled);
        return status==200&&list is not null?Results.Ok(new{backend="vault",cards=list.Cards}):Results.StatusCode(status);
    }
    public async Task<VaultBridgeList?> ReadCardsAsync(string userId,CancellationToken ct)
        =>(await ExchangeAsync(userId,"list",ct)).List;
    public async Task<string[]?> ReadCardIdsAsync(string userId,CancellationToken ct)
        =>(await ReadCardsAsync(userId,ct))?.Cards.Select(card=>card.Id).ToArray();
    public async Task<int> RemoveCardAsync(string userId,string card,CancellationToken ct)
        =>(await ExchangeAsync(userId,"remove",ct,card:card)).Status;

    private async Task<(int Status,VaultBridgeList? List)> ExchangeAsync(string userId, string operation, CancellationToken ct, string? fixture = null, string? card = null, bool? enabled = null)
    {
        if (!options.Value.WalletVaultSandboxEnabled || !Guid.TryParse(userId, out var owner) || owner == Guid.Empty)
            return (503,null);
        Guid? cardId = null;
        if (card is not null)
        {
            if (!WalletSecurity.IsOpaqueReviewId(card) || !Guid.TryParseExact(card, "N", out var parsed)) return (400,null);
            cardId = parsed;
        }
        var request = new VaultBridgeRequest(owner, operation, fixture, cardId, enabled);
        if (!request.Valid()) return (400,null);
        var key = VaultBridgeProtocol.ParseKey(options.Value.WalletVaultSandboxBridgeKey);
        if (key is null) return (503,null);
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
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && operation != "list") return (404,null);
            if (operation != "list") return response.StatusCode == System.Net.HttpStatusCode.NoContent ? (204,null) : (503,null);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return (503,null);
            var data = await response.Content.ReadAsByteArrayAsync(ct);
            if (data.Length > 8192) return (503,null);
            var list = JsonSerializer.Deserialize<VaultBridgeList>(data, VaultBridgeProtocol.Json);
            if (list is null || !list.Valid()) return (503,null);
            return (200,list);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (503,null); } // no upstream detail or credentials exposed
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
