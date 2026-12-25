using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RePay.Vault;
using RePay.Vault.Host;

internal static class WrappedKeyChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string resource = "projects/test-project/locations/me-central2/keyRings/repay/cryptoKeys/vault";
        const string context = "isolated-ci";
        var ciphertext1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var ciphertext2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["1"] = ciphertext1, ["2"] = ciphertext2 });
        var returned = new List<byte[]>();
        var aadValues = new List<string>();
        Task<byte[]> Unwrap(string name, byte[] ciphertext, byte[] aad, CancellationToken ct)
        {
            check(name == resource && ciphertext.Length == 64, "KMS resource and ciphertext are bounded");
            aadValues.Add(Encoding.UTF8.GetString(aad));
            var key = RandomNumberGenerator.GetBytes(32);
            returned.Add(key);
            return Task.FromResult(key);
        }
        var provider = new FakeProvider(resource, Unwrap);
        using var ring = await WrappedKeyLoader.LoadAsync(resource, context, 2, json, provider, CancellationToken.None);
        check(ring.ActiveVersion == 2 && ring.HasVersion(1) && ring.HasVersion(2), "Managed key ring includes active and historical versions");
        check(aadValues.ToHashSet().SetEquals(new[] { "repay:vault:synthetic-keyring:v1:isolated-ci:1", "repay:vault:synthetic-keyring:v1:isolated-ci:2" }), "Wrapped keys bind deployment and version");
        check(returned.All(key => key.All(b => b == 0)), "Temporary unwrapped key buffers are cleared");
        var owner = Guid.NewGuid(); var card = Guid.NewGuid();
        var value = RandomNumberGenerator.GetBytes(32);
        var envelope = VaultCryptography.Encrypt(ring, owner, card, VaultFixture.Visa, value);
        var roundTrip = VaultCryptography.Decrypt(ring, owner, card, VaultFixture.Visa, envelope);
        check(envelope.Version == 2 && roundTrip.SequenceEqual(value), "Unwrapped active key encrypts and decrypts synthetic fixtures");
        CryptographicOperations.ZeroMemory(value); CryptographicOperations.ZeroMemory(roundTrip);
        check(WrappedKeyLoader.Crc32C("123456789"u8) == 0xE3069283u, "CRC32C standard check vector");
        async Task RejectAsync(Func<Task<VaultKeyRing>> work, string label)
        {
            try { using var unexpectedlyLoaded = await work(); }
            catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or FormatException or JsonException or OperationCanceledException)
            { check(true, label); return; }
            throw new InvalidOperationException(label);
        }
        var callsBefore = returned.Count;
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 3, json, provider, default), "Missing active key fails closed");
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 1, $"{{\"1\":\"{ciphertext1}\",\"1\":\"{ciphertext2}\"}}", provider, default), "Duplicate version rejected before unwrap");
        await RejectAsync(() => WrappedKeyLoader.LoadAsync("https://untrusted.invalid/key", context, 1, json, provider, default), "Arbitrary KMS endpoint rejected");
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, "bad:context", 1, json, provider, default), "Ambiguous key context rejected");
        check(returned.Count == callsBefore, "Invalid configuration makes no KMS calls");
        byte[] shortKey = [1, 2, 3];
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 1, json,
            new FakeProvider(resource, (_, _, _, _) => Task.FromResult(shortKey)), default), "Invalid key length fails closed");
        check(shortKey.All(b => b == 0), "Rejected key buffer cleared");
        byte[] first = RandomNumberGenerator.GetBytes(32); int count = 0;
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 1, json, new FakeProvider(resource, (_, _, _, _) =>
            ++count == 1 ? Task.FromResult(first) : throw new CryptographicException("Unwrap failed")), default), "Second unwrap failure aborts entire key ring");
        check(first.All(b => b == 0), "Previously unwrapped key cleared after partial failure");
        byte[] duplicate = RandomNumberGenerator.GetBytes(32);
        try
        {
            await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 1, json,
                new FakeProvider(resource, (_, _, _, _) => Task.FromResult(duplicate.ToArray())), default), "Same data key cannot be reused as separate versions");
        }
        finally { CryptographicOperations.ZeroMemory(duplicate); }
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await RejectAsync(() => WrappedKeyLoader.LoadAsync(resource, context, 1, json, provider, canceled.Token), "Canceled startup never unwraps a key");
        // Rewrap the exact same data key using a differently named provider.
        // Stored card ciphertext and AAD are independent of the wrapping KMS.
        byte[] portableKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            const string migratedReference = "local-kms:repay-stage-key";
            string oneVersion = JsonSerializer.Serialize(new Dictionary<string, string> { ["1"] = ciphertext1 });
            string rewrapped = JsonSerializer.Serialize(new Dictionary<string, string> { ["1"] = ciphertext2 });
            var original = new FakeProvider(resource, (_, _, _, _) => Task.FromResult(portableKey.ToArray()));
            var destination = new FakeProvider(migratedReference, (_, _, _, _) => Task.FromResult(portableKey.ToArray()));
            using var sourceRing = await WrappedKeyLoader.LoadAsync(resource, context, 1, oneVersion, original, default);
            using var targetRing = await WrappedKeyLoader.LoadAsync(migratedReference, context, 1, rewrapped, destination, default);
            byte[] payload = RandomNumberGenerator.GetBytes(32);
            var stored = VaultCryptography.Encrypt(sourceRing, owner, card, VaultFixture.Visa, payload);
            byte[] recovered = VaultCryptography.Decrypt(targetRing, owner, card, VaultFixture.Visa, stored);
            check(recovered.SequenceEqual(payload), "Same data key rewrapped under another provider preserves encrypted fixture");
            CryptographicOperations.ZeroMemory(payload); CryptographicOperations.ZeroMemory(recovered);
        }
        finally { CryptographicOperations.ZeroMemory(portableKey); }
    }

    private sealed class FakeProvider(string expectedReference,
        Func<string, byte[], byte[], CancellationToken, Task<byte[]>> unwrap) : IWrappedKeyProvider
    {
        public void ValidateReference(string reference)
        {
            if (reference != expectedReference) throw new InvalidOperationException("Unexpected test key reference.");
        }
        public Task<byte[]> UnwrapAsync(string reference, byte[] ciphertext, byte[] aad, CancellationToken ct) =>
            unwrap(reference, ciphertext, aad, ct);
    }
}
