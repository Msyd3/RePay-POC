using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RePay.Vault;

namespace RePay.Vault.Host;

// The loader owns the format, deployment/version binding, and key lifetime.
// Provider-specific key references, identity and transport stay in adapters.
internal interface IWrappedKeyProvider
{
    void ValidateReference(string reference);
    Task<byte[]> UnwrapAsync(string reference, byte[] ciphertext, byte[] aad, CancellationToken ct);
}

// Loads only versioned, KMS-wrapped synthetic data keys.
internal static partial class WrappedKeyLoader
{
    internal static Task<VaultKeyRing> LoadFromEnvironmentAsync(IWrappedKeyProvider provider, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("REPAY_VAULT_KEY_V1") is not null)
            throw new InvalidOperationException("Plaintext key configuration is forbidden in KMS mode.");
        if (!int.TryParse(Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_ACTIVE_VERSION"),
            NumberStyles.None, CultureInfo.InvariantCulture, out var activeVersion))
            throw new InvalidOperationException("Missing active wrapped key version.");
        return LoadAsync(Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_KEY") ?? "",
            Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_CONTEXT") ?? "", activeVersion,
            Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_WRAPPED_KEYS") ?? "", provider, ct);
    }

    internal static async Task<VaultKeyRing> LoadAsync(string resource, string context, int activeVersion,
        string json, IWrappedKeyProvider provider, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(resource) || resource.Length > 512 || resource.Any(char.IsControl) ||
            !ContextName().IsMatch(context) || activeVersion <= 0 || json.Length > 32768)
            throw new InvalidOperationException("Invalid wrapped key configuration.");
        provider.ValidateReference(resource);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Invalid wrapped key configuration.");
        var wrapped = new Dictionary<int, byte[]>();
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (!int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
                version <= 0 || property.Value.ValueKind != JsonValueKind.String || wrapped.Count >= 8 ||
                wrapped.ContainsKey(version)) throw new InvalidOperationException("Invalid wrapped key version.");
            var ciphertext = property.Value.GetBytesFromBase64();
            if (ciphertext.Length is < 48 or > 2048) throw new InvalidOperationException("Invalid wrapped key size.");
            wrapped.Add(version, ciphertext);
        }
        if (!wrapped.ContainsKey(activeVersion)) throw new InvalidOperationException("Active key missing.");
        var plaintext = new Dictionary<int, byte[]>();
        try
        {
            foreach (var pair in wrapped)
            {
                ct.ThrowIfCancellationRequested();
                var aad = Encoding.UTF8.GetBytes(FormattableString.Invariant($"repay:vault:synthetic-keyring:v1:{context}:{pair.Key}"));
                var key = await provider.UnwrapAsync(resource, pair.Value, aad, ct);
                if (key.Length != 32)
                {
                    CryptographicOperations.ZeroMemory(key);
                    throw new CryptographicException("Invalid unwrapped key size.");
                }
                plaintext.Add(pair.Key, key);
            }
            // Distinct versions must use independently generated data keys.
            foreach (var pair in plaintext)
                foreach (var other in plaintext)
                    if (pair.Key < other.Key && CryptographicOperations.FixedTimeEquals(pair.Value, other.Value))
                        throw new CryptographicException("Duplicate unwrapped data key.");
            return new VaultKeyRing(activeVersion, plaintext);
        }
        finally
        {
            foreach (var key in plaintext.Values) CryptographicOperations.ZeroMemory(key);
        }
    }

    // CRC32C (Castagnoli), used to verify transport checksums.
    internal static uint Crc32C(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0x82F63B78u : 0u);
        }
        return ~crc;
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContextName();
}
