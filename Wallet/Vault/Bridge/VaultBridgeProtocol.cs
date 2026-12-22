using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePay.Vault.Bridge;

// This protocol is intentionally restricted to synthetic test-card metadata.
// The gateway signs the exact body. No credentials, phone, payment or approval fields.
public static class VaultBridgeProtocol
{
    public const string Path = "/internal/sandbox/v1/cards";
    public const string TimestampHeader = "X-RePay-Vault-Time";
    public const string NonceHeader = "X-RePay-Vault-Nonce";
    public const string SignatureHeader = "X-RePay-Vault-Signature";
    public const int MaxBodyBytes = 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var key = Convert.FromBase64String(value);
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
        }
        catch (FormatException) { }
        return null;
    }
    public static string Sign(ReadOnlySpan<byte> key, string timestamp, string nonce, ReadOnlySpan<byte> body)
    {
        var canonical = Encoding.ASCII.GetBytes("repay-vault-sandbox/v1\nPOST\n" + Path + "\n" + timestamp + "\n" + nonce + "\n" + Convert.ToHexString(SHA256.HashData(body)));
        return Convert.ToHexString(HMACSHA256.HashData(key, canonical)).ToLowerInvariant();
    }
    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public static bool LowerHex(string? value, int length) => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public sealed record VaultBridgeRequest(Guid Owner, string Operation, string? Fixture = null, Guid? Card = null, bool? Enabled = null)
{
    public bool Valid()
    {
        if (Owner == Guid.Empty || Card == Guid.Empty) return false;
        return Operation switch
        {
            "list" => Fixture is null && Card is null && Enabled is null,
            "add" => Fixture is "visa" or "mastercard" or "mada" && Card is null && Enabled is null,
            "primary" or "remove" => Fixture is null && Card is not null && Enabled is null,
            "agent" => Fixture is null && Card is not null && Enabled is not null,
            _ => false
        };
    }
}
public sealed record VaultBridgeCard(string Id, string Brand, string Last4, bool IsPrimary, bool AgentEnabled, bool IsTest)
{
    public bool Valid() => VaultBridgeProtocol.LowerHex(Id, 32) && IsTest && (Brand, Last4) is ("Visa", "4242") or ("Mastercard", "4444") or ("mada", "0002");
}
public sealed record VaultBridgeList(VaultBridgeCard[] Cards)
{
    public bool Valid() => Cards is { Length: <= 3 } && Cards.All(c => c is not null && c.Valid())
        && Cards.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == Cards.Length
        && Cards.Select(c => c.Brand).Distinct(StringComparer.Ordinal).Count() == Cards.Length
        && Cards.Count(c => c.IsPrimary) == (Cards.Length == 0 ? 0 : 1);
}

// Single-instance sandbox replay guard. A real deployment must use durable
// distributed replay protection; this class deliberately isn't production auth.
public sealed class VaultBridgeVerifier(byte[] key) : IDisposable
{
    private readonly byte[] secret = key.ToArray();
    private readonly Dictionary<string, long> used = new(StringComparer.Ordinal);
    public bool Accept(string? timestamp, string? nonce, string? signature, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (secret.Length != 32 || body.Length is 0 or > VaultBridgeProtocol.MaxBodyBytes
            || timestamp is null || !long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || timestamp != seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || !VaultBridgeProtocol.LowerHex(nonce, 32) || !VaultBridgeProtocol.LowerHex(signature, 64)) return false;
        var current = now.ToUnixTimeSeconds();
        if (seconds < current - 45 || seconds > current + 5) return false;
        var expected = VaultBridgeProtocol.Sign(secret, timestamp, nonce!, body);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature!))) return false;
        lock (used)
        {
            foreach (var expired in used.Where(p => p.Value < current).Select(p => p.Key).ToArray()) used.Remove(expired);
            if (used.Count >= 4096 || used.ContainsKey(nonce!)) return false;
            used.Add(nonce!, seconds + 45);
            return true;
        }
    }
    public void Dispose() => CryptographicOperations.ZeroMemory(secret);
}
