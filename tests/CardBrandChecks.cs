using RePay.WhatsAppPoc.Services;

internal static class CardBrandChecks
{
    public static void Run(Action<bool, string> check)
    {
        check(MadaBins.Count == 157, "mada BIN table contains the 157 published Checkout.com prefixes");
        check(MadaBins.Prefixes.All(prefix => prefix.Length is 6 or 8 && prefix.All(char.IsDigit)), "mada BIN prefixes are 6 or 8 digits");

        Expect(check, "4406470000000007", "mada", "mada 6-digit BIN 440647 is detected before Visa");
        Expect(check, "5297410000000002", "mada", "mada 6-digit BIN 529741 is detected before Mastercard");
        Expect(check, "9682010000000005", "mada", "mada 6-digit BIN 968201 is detected");
        Expect(check, "5888450000000003", "mada", "mada 6-digit BIN 588845 is detected");
        Expect(check, "2233790200000009", "mada", "mada 8-digit BIN 22337902 is detected before Mastercard");
        Expect(check, "5069681100000003", "mada", "mada 8-digit BIN 50696811 is detected");
        Expect(check, "4017780000000000", "mada", "mada 8-digit BIN 40177800 is detected before Visa");
        Expect(check, "4017789900000002", "Visa", "A Visa PAN that shares the 401778 parent but not the mada 8-digit BIN stays Visa");

        Expect(check, "340000000000009", "Amex", "American Express PAN starting with 34 is Amex");
        Expect(check, "378282246310005", "Amex", "American Express PAN starting with 37 is Amex");
        check(VaultCardCrypto.Luhn("340000000000009") && VaultCardCrypto.Luhn("378282246310005"), "15-digit American Express PANs pass Luhn");
        check(WalletCardVaultRules.ValidCvv("1234", "Amex") && !WalletCardVaultRules.ValidCvv("123", "Amex"), "Amex CVV rule still requires 4 digits");

        Expect(check, "5100000000000008", "Mastercard", "Mastercard PAN starting with 51 is Mastercard");
        Expect(check, "5500000000000004", "Mastercard", "Mastercard PAN starting with 55 is Mastercard");
        Expect(check, "2221000000000009", "Mastercard", "Mastercard 2-series lower edge 2221 is Mastercard");
        Expect(check, "2720000000000005", "Mastercard", "Mastercard 2-series upper edge 2720 is Mastercard");
        Expect(check, "2721000000000004", "Card", "PAN starting with 2721 is outside Mastercard and returns Card");
        Expect(check, "2220000000000000", "Card", "PAN starting with 2220 is outside Mastercard and returns Card");
        Expect(check, "5000000000000009", "Card", "PAN starting with 50 is not Mastercard");
        Expect(check, "5600000000000003", "Card", "PAN starting with 56 is not Mastercard");

        Expect(check, "4000000000000002", "Visa", "Visa PAN starting with 4 is Visa");
        Expect(check, "6011000000000004", "Card", "Unknown Discover-range PAN returns Card");
        Expect(check, "3500000000000009", "Card", "Unknown JCB-range PAN returns Card");
    }

    private static void Expect(Action<bool, string> check, string pan, string brand, string label) =>
        check(VaultCardCrypto.Luhn(pan) && VaultCardCrypto.Brand(pan) == brand, label);
}
