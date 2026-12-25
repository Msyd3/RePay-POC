using System.Globalization;
using System.Security.Cryptography;
using Google.Cloud.Kms.V1;
using Google.Protobuf;
using RePay.Vault;

namespace RePay.Vault.Host;

internal static class GoogleWrappedKeySource
{
    internal static async Task<VaultKeyRing> LoadAsync(CancellationToken ct)
    {
        // Never accept a plaintext-key fallback in managed mode. Authenticate
        // using Application Default Credentials from a dedicated workload identity.
        if (Environment.GetEnvironmentVariable("REPAY_VAULT_KEY_V1") is not null)
            throw new InvalidOperationException("Plaintext key configuration is forbidden in KMS mode.");
        var resource = Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_KEY") ?? "";
        var context = Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_CONTEXT") ?? "";
        var json = Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_WRAPPED_KEYS") ?? "";
        if (!int.TryParse(Environment.GetEnvironmentVariable("REPAY_VAULT_KMS_ACTIVE_VERSION"),
            NumberStyles.None, CultureInfo.InvariantCulture, out var activeVersion))
            throw new InvalidOperationException("Missing active wrapped key version.");
        // Lazy client creation occurs only after the loader validates the
        // complete bounded configuration. Keep one client per startup.
        KeyManagementServiceClient? client = null;
        return await WrappedKeyLoader.LoadAsync(resource, context, activeVersion, json,
            async (name, ciphertext, aad, cancellationToken) =>
            {
                client ??= await KeyManagementServiceClient.CreateAsync(cancellationToken);
                var response = await client.DecryptAsync(new DecryptRequest
                {
                    Name = name,
                    Ciphertext = ByteString.CopyFrom(ciphertext),
                    CiphertextCrc32C = WrappedKeyLoader.Crc32C(ciphertext),
                    AdditionalAuthenticatedData = ByteString.CopyFrom(aad),
                    AdditionalAuthenticatedDataCrc32C = WrappedKeyLoader.Crc32C(aad)
                }, cancellationToken);
                var key = response.Plaintext.ToByteArray();
                if (response.PlaintextCrc32C != (long)WrappedKeyLoader.Crc32C(key))
                {
                    CryptographicOperations.ZeroMemory(key);
                    throw new CryptographicException("KMS response checksum mismatch.");
                }
                return key;
            }, ct);
    }
}
