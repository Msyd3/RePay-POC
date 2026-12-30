using System.Formats.Cbor;
using System.Text.Json;

namespace RePay.WhatsAppPoc.Services;

internal static class WalletPasskeyLabels
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fbfc3007-154e-4ecc-8c0b-6e020557d7bd"] = "iPhone",
        ["dd4ec289-e01d-41c9-bb89-70fa845d4bf2"] = "iPhone",
        ["ea9b8d66-4d01-1d21-3ce4-b6b48cb575d4"] = "Google Password Manager",
        ["08987058-cadc-4b81-b6e1-30de50dcbe96"] = "Windows Hello",
        ["9ddd1817-af5a-4672-a2b9-3e3dd95000a9"] = "Windows Hello",
        ["6028b017-b1d4-4c02-b4b3-afcdafc96bb2"] = "Windows Hello",
        ["ee882879-721c-4913-9775-3dfcce97072a"] = "YubiKey",
        ["fa2b99dc-9e39-4257-8f92-4a30d23c4118"] = "YubiKey",
        ["cb69481e-8ff7-4039-93ec-0a2729a154a8"] = "YubiKey",
        ["2fc0579f-8113-47ea-b116-bb5a8db9202a"] = "YubiKey"
    };

    public static string? Label(string? aaguid) =>
        !string.IsNullOrWhiteSpace(aaguid) && Known.TryGetValue(aaguid, out var label) ? label : null;

    // A non-zero AAGUID is treated as the platform. Missing or all-zero AAGUIDs are not determinable.
    public static string? Platform(string? aaguid)
    {
        if (string.IsNullOrWhiteSpace(aaguid)) return null;
        return Guid.TryParse(aaguid, out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;
    }

    public static string? AaguidFromCredential(JsonElement credential)
    {
        try
        {
            if (credential.ValueKind != JsonValueKind.Object
                || !credential.TryGetProperty("response", out var response)
                || response.ValueKind != JsonValueKind.Object
                || !response.TryGetProperty("attestationObject", out var attestation)
                || attestation.ValueKind != JsonValueKind.String)
                return null;
            var encoded = attestation.GetString();
            if (string.IsNullOrWhiteSpace(encoded)) return null;
            var authData = AuthData(Base64UrlDecode(encoded));
            if (authData is null || authData.Length < 53 || (authData[32] & 0x40) == 0) return null;
            return new Guid(authData.AsSpan(37, 16), bigEndian: true).ToString("D");
        }
        catch (Exception ex) when (ex is FormatException or CborContentException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[]? AuthData(byte[] attestationObject)
    {
        var reader = new CborReader(attestationObject);
        if (reader.PeekState() != CborReaderState.StartMap) return null;
        reader.ReadStartMap();
        byte[]? authData = null;
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var key = reader.ReadTextString();
            if (key == "authData") authData = reader.ReadByteString();
            else reader.SkipValue();
        }
        reader.ReadEndMap();
        return authData;
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }
}
