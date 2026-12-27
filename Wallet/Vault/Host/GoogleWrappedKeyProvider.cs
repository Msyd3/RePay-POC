using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Google.Cloud.Kms.V1;
using Google.Protobuf;

namespace RePay.Vault.Host;

// Google Cloud is the first adapter, not a dependency of the card model or
// the PostgreSQL schema. Another independently managed KMS may implement the
// same contract after reviewing identity, AEAD binding and error handling.
internal sealed partial class GoogleWrappedKeyProvider : IWrappedKeyProvider
{
    private KeyManagementServiceClient? client;

    public void ValidateReference(string reference)
    {
        if (!KmsResource().IsMatch(reference))
            throw new InvalidOperationException("Invalid Google KMS key resource.");
    }

    public async Task<byte[]> UnwrapAsync(string reference, byte[] ciphertext, byte[] aad, CancellationToken ct)
    {
        ValidateReference(reference);
        // ADC must be a dedicated workload identity. Client setup is lazy so
        // invalid config never makes an external KMS call.
        client ??= await KeyManagementServiceClient.CreateAsync(ct);
        var response = await client.DecryptAsync(new DecryptRequest
        {
            Name = reference,
            Ciphertext = ByteString.CopyFrom(ciphertext),
            CiphertextCrc32C = WrappedKeyLoader.Crc32C(ciphertext),
            AdditionalAuthenticatedData = ByteString.CopyFrom(aad),
            AdditionalAuthenticatedDataCrc32C = WrappedKeyLoader.Crc32C(aad)
        }, ct);
        var key = response.Plaintext.ToByteArray();
        if (response.PlaintextCrc32C != (long)WrappedKeyLoader.Crc32C(key))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("KMS response checksum mismatch.");
        }
        return key;
    }

    [GeneratedRegex(@"\Aprojects/[a-zA-Z0-9_-]{1,100}/locations/[a-z0-9-]{1,63}/keyRings/[a-zA-Z0-9_-]{1,63}/cryptoKeys/[a-zA-Z0-9_-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KmsResource();
}
