using System.Security.Cryptography;
using System.Text;

namespace RePay.WhatsAppPoc.Services;

// Envelope encryption: a random DEK seals the card, and the configured KEK
// wraps that DEK. The KEK comes from secret storage, never from the database
// or appsettings. CVV is never accepted.
public static class VaultCardCrypto
{
    public static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var key = Convert.FromBase64String(value.Trim());
            return key.Length == 32 ? key : null;
        }
        catch (FormatException) { return null; }
    }

    public static string Fingerprint(byte[] kek, string pan)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, kek, 32, info: "repay-wallet-card-fingerprint-v1"u8.ToArray());
        try
        {
            return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(pan)));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static (byte[] WrappedDek, byte[] DekNonce, byte[] DekTag, byte[] Nonce, byte[] Ciphertext, byte[] Tag)
        Seal(byte[] kek, string ownerId, string cardId, string pan, int month, int year, string name)
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plaintext = Encoding.UTF8.GetBytes($"{pan}\n{month:00}\n{year}\n{name}");
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            try
            {
                using var aes = new AesGcm(dek, tag.Length);
                aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad(ownerId, cardId));
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }

            var dekNonce = RandomNumberGenerator.GetBytes(12);
            var wrapped = new byte[dek.Length];
            var dekTag = new byte[16];
            using (var wrap = new AesGcm(kek, dekTag.Length))
                wrap.Encrypt(dekNonce, dek, wrapped, dekTag, Aad(ownerId, cardId));
            return (wrapped, dekNonce, dekTag, nonce, ciphertext, tag);
        }
        finally { CryptographicOperations.ZeroMemory(dek); }
    }

    public static (string Pan, int Month, int Year, string Name) Open(byte[] kek, string ownerId, string cardId,
        byte[] wrappedDek, byte[] dekNonce, byte[] dekTag, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        var dek = new byte[wrappedDek.Length];
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using (var wrap = new AesGcm(kek, dekTag.Length))
                wrap.Decrypt(dekNonce, wrappedDek, dekTag, dek, Aad(ownerId, cardId));
            using var aes = new AesGcm(dek, tag.Length);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Aad(ownerId, cardId));
            var parts = Encoding.UTF8.GetString(plaintext).Split('\n');
            if (parts.Length != 4) throw new CryptographicException("vault_record_authentication_failed");
            return (parts[0], int.Parse(parts[1]), int.Parse(parts[2]), parts[3]);
        }
        catch (CryptographicException)
        {
            throw new CryptographicException("vault_record_authentication_failed");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static string Digits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());

    public static bool Luhn(string digits)
    {
        if (digits.Length is < 13 or > 19 || digits.Any(c => c is < '0' or > '9')) return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[^(i + 1)] - '0';
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return sum % 10 == 0;
    }

    public static string Brand(string pan)
    {
        // mada cards are co-badged with Visa or Mastercard, so mada is checked first.
        if (MadaBins.Matches(pan)) return "mada";
        if (pan.StartsWith("34") || pan.StartsWith("37")) return "Amex";
        if (pan.StartsWith('4')) return "Visa";
        if (pan.Length >= 2 && int.TryParse(pan[..2], out var firstTwo) && firstTwo is >= 51 and <= 55)
            return "Mastercard";
        if (pan.Length >= 4 && int.TryParse(pan[..4], out var firstFour) && firstFour is >= 2221 and <= 2720)
            return "Mastercard";
        return "Card";
    }

    public static bool ContainsCardSecret(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Contains("cvv", StringComparison.OrdinalIgnoreCase) || value.Contains("cvc", StringComparison.OrdinalIgnoreCase))
            return true;
        var digits = Digits(value);
        for (var len = 13; len <= 19 && len <= digits.Length; len++)
        {
            for (var i = 0; i + len <= digits.Length; i++)
                if (Luhn(digits.Substring(i, len))) return true;
        }
        return false;
    }

    private static byte[] Aad(string ownerId, string cardId) =>
        Encoding.UTF8.GetBytes($"repay:wallet-vault:v1:{ownerId}:{cardId}");
}
