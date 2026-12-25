using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RePay.Vault;

namespace RePay.Vault.Host;

// Loads only versioned, KMS-wrapped synthetic data keys. The unwrap function
// is injected so the actual production provider is never contacted by tests.
internal static partial class WrappedKeyLoader
{
    internal static async Task<VaultKeyRing> LoadAsync(string resource, string context, int activeVersion,
        string json, Func<string, byte[], byte[], CancellationToken, Task<byte[]>> unwrap, CancellationToken ct)
    {
        if (!KmsResource().IsMatch(resource) || !ContextName().IsMatch(context) || activeVersion <= 0 || json.Length > 32768)
            throw new InvalidOperationException("Invalid wrapped key configuration.");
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
                var key = await unwrap(resource, pair.Value, aad, ct);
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

    // GCP KMS requests and responses use CRC32C (Castagnoli), not CRC32.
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

    [GeneratedRegex(@"\Aprojects/[a-zA-Z0-9_-]{1,100}/locations/[a-z0-9-]{1,63}/keyRings/[a-zA-Z0-9_-]{1,63}/cryptoKeys/[a-zA-Z0-9_-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KmsResource();
    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContextName();
}
