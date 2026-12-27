using System.Security.Cryptography;
using System.Text;

namespace RePay.Vault;

// Versioned keys injected by the vault's own runtime, never by callers.
// This is a sandbox key ring; production requires independently managed keys.
public sealed class VaultKeyRing : IDisposable
{
    private readonly Dictionary<int, byte[]> keys = new();
    public int ActiveVersion { get; }

    public VaultKeyRing(int activeVersion, IReadOnlyDictionary<int, byte[]> versions)
    {
        if (activeVersion <= 0 || !versions.ContainsKey(activeVersion) ||
            versions.Any(p => p.Key <= 0 || p.Value is not { Length: 32 }))
            throw new ArgumentException("Invalid vault key configuration.");
        ActiveVersion = activeVersion;
        foreach (var pair in versions) keys.Add(pair.Key, pair.Value.ToArray());
    }

    internal bool HasVersion(int version) => keys.ContainsKey(version);

    internal byte[] Read(int version) => keys.TryGetValue(version, out var key)
        ? key : throw new CryptographicException("Vault key unavailable.");

    public void Dispose()
    {
        foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key);
        keys.Clear();
    }
}

internal sealed record VaultEnvelope(int Version, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

internal static class VaultCryptography
{
    internal static VaultEnvelope Encrypt(VaultKeyRing keys, Guid owner, Guid card, VaultFixture fixture, ReadOnlySpan<byte> value)
    {
        if (value.Length != 32) throw new ArgumentException("Invalid synthetic credential.");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[value.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(keys.Read(keys.ActiveVersion), tag.Length);
        aes.Encrypt(nonce, value, ciphertext, tag, Aad(owner, card, fixture, keys.ActiveVersion));
        return new VaultEnvelope(keys.ActiveVersion, nonce, ciphertext, tag);
    }

    internal static byte[] Decrypt(VaultKeyRing keys, Guid owner, Guid card, VaultFixture fixture, VaultEnvelope envelope)
    {
        if (envelope.Ciphertext.Length != 32 || envelope.Nonce.Length != 12 || envelope.Tag.Length != 16)
            throw new CryptographicException("Invalid vault envelope.");
        var plaintext = new byte[32];
        try
        {
            using var aes = new AesGcm(keys.Read(envelope.Version), envelope.Tag.Length);
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext,
                Aad(owner, card, fixture, envelope.Version));
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private static byte[] Aad(Guid owner, Guid card, VaultFixture fixture, int version) =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"repay:synthetic:v1:{owner:N}:{card:N}:{(int)fixture}:{version}"));
}
