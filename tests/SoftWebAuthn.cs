using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class SoftWebAuthn
{
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] credentialId = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] aaguid;
    private uint signCount;

    public SoftWebAuthn(Guid? aaguid = null) => this.aaguid = (aaguid ?? Guid.Empty).ToByteArray(bigEndian: true);

    public string CredentialId => Base64Url(credentialId);

    public object CreateCredential(string optionsJson, string origin)
    {
        var options = JsonDocument.Parse(optionsJson).RootElement;
        var challenge = options.GetProperty("challenge").GetString()!;
        var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;
        var clientData = ClientData("webauthn.create", challenge, origin);
        var cose = CoseKey();
        var authData = AuthData(rpId, flags: 0x45, signCount: 0, attested: true, cose);
        var attestation = AttestationObject(authData);
        return new
        {
            id = CredentialId,
            rawId = CredentialId,
            type = "public-key",
            response = new
            {
                clientDataJSON = Base64Url(clientData),
                attestationObject = Base64Url(attestation),
                transports = new[] { "internal" }
            },
            clientExtensionResults = new { }
        };
    }

    public object CreateAssertion(string optionsJson, string origin, string? challengeOverride = null)
    {
        var options = JsonDocument.Parse(optionsJson).RootElement;
        var challenge = challengeOverride ?? options.GetProperty("challenge").GetString()!;
        var rpId = options.GetProperty("rpId").GetString()!;
        signCount++;
        var clientData = ClientData("webauthn.get", challenge, origin);
        var authData = AuthData(rpId, flags: 0x05, signCount, attested: false, cose: null);
        var signed = authData.Concat(SHA256.HashData(clientData)).ToArray();
        var signature = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new
        {
            id = CredentialId,
            rawId = CredentialId,
            type = "public-key",
            response = new
            {
                clientDataJSON = Base64Url(clientData),
                authenticatorData = Base64Url(authData),
                signature = Base64Url(signature),
                userHandle = (string?)null
            },
            clientExtensionResults = new { }
        };
    }

    private byte[] CoseKey()
    {
        var p = key.ExportParameters(false);
        var writer = new CborWriter();
        writer.WriteStartMap(5);
        writer.WriteInt32(1); writer.WriteInt32(2);
        writer.WriteInt32(3); writer.WriteInt32(-7);
        writer.WriteInt32(-1); writer.WriteInt32(1);
        writer.WriteInt32(-2); writer.WriteByteString(p.Q.X!);
        writer.WriteInt32(-3); writer.WriteByteString(p.Q.Y!);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private byte[] AuthData(string rpId, byte flags, uint signCount, bool attested, byte[]? cose)
    {
        using var stream = new MemoryStream();
        stream.Write(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        stream.WriteByte(flags);
        stream.Write(BitConverter.GetBytes(signCount).Reverse().ToArray());
        if (attested)
        {
            stream.Write(aaguid);
            stream.Write([(byte)(credentialId.Length >> 8), (byte)credentialId.Length]);
            stream.Write(credentialId);
            stream.Write(cose!);
        }
        return stream.ToArray();
    }

    private static byte[] AttestationObject(byte[] authData)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("fmt"); writer.WriteTextString("none");
        writer.WriteTextString("attStmt"); writer.WriteStartMap(0); writer.WriteEndMap();
        writer.WriteTextString("authData"); writer.WriteByteString(authData);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static byte[] ClientData(string type, string challenge, string origin) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin }));

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
