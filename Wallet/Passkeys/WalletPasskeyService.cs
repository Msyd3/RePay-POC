using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class WalletPasskeyService(ConversationStore db, IOptions<RePayOptions> options)
{
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    public async Task<string?> CreateRegistrationOptionsAsync(string userId, string userName, string displayName, CancellationToken ct)
    {
        var fido = CreateFido();
        if (fido is null) return null;
        var existing = await db.ListWalletPasskeysAsync(userId, ct);
        var created = fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = Encoding.UTF8.GetBytes(userId), Name = userName, DisplayName = displayName },
            ExcludeCredentials = existing.Select(Descriptor).ToList(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Preferred,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });
        var json = created.ToJson();
        await db.SaveWalletWebAuthnChallengeAsync(new WalletWebAuthnChallenge(
            Guid.NewGuid().ToString("N"), userId, "register", null, null, json, DateTimeOffset.UtcNow + ChallengeLifetime), ct);
        return json;
    }

    public async Task<bool> VerifyRegistrationAsync(string userId, JsonElement credential, CancellationToken ct)
    {
        var fido = CreateFido();
        if (fido is null) return false;
        var challenge = await db.ConsumeWalletWebAuthnChallengeAsync(userId, "register", null, DateTimeOffset.UtcNow, ct);
        if (challenge is null) return false;
        try
        {
            var attestation = JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(credential.GetRawText());
            if (attestation is null) return false;
            var result = await fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = attestation,
                OriginalOptions = CredentialCreateOptions.FromJson(challenge.OptionsJson),
                IsCredentialIdUniqueToUserCallback = async (args, token) =>
                    await db.FindWalletPasskeyAsync(Base64Url(args.CredentialId), token) is null
            }, ct);
            var transports = result.Transports is { Length: > 0 } ? string.Join(',', result.Transports) : null;
            await db.SaveWalletPasskeyAsync(userId, Base64Url(result.Id), result.PublicKey, result.SignCount, transports, DateTimeOffset.UtcNow, ct);
            return true;
        }
        catch (Exception ex) when (ex is Fido2VerificationException or JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    public async Task<string?> CreateAssertionOptionsAsync(string userId, string approvalId, string quoteVersion, string cardId, CancellationToken ct)
    {
        var fido = CreateFido();
        if (fido is null) return null;
        var existing = await db.ListWalletPasskeysAsync(userId, ct);
        if (existing.Count == 0) return null;
        var assertion = fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = existing.Select(Descriptor).ToList(),
            UserVerification = UserVerificationRequirement.Required
        });
        var json = assertion.ToJson();
        await db.SaveWalletWebAuthnChallengeAsync(new WalletWebAuthnChallenge(
            Guid.NewGuid().ToString("N"), userId, "assertion", approvalId, quoteVersion, json, DateTimeOffset.UtcNow + ChallengeLifetime, cardId), ct);
        return json;
    }

    public async Task<bool> VerifyApprovalAssertionAsync(string userId, string approvalId, string quoteVersion, string cardId, JsonElement assertion, CancellationToken ct)
    {
        var fido = CreateFido();
        if (fido is null) return false;
        var challenge = await db.ConsumeWalletWebAuthnChallengeAsync(userId, "assertion", approvalId, DateTimeOffset.UtcNow, ct);
        if (challenge is null || !string.Equals(challenge.QuoteVersion, quoteVersion, StringComparison.Ordinal)
            || !string.Equals(challenge.CardId, cardId, StringComparison.Ordinal)) return false;
        try
        {
            var response = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(assertion.GetRawText());
            if (response?.RawId is null) return false;
            var stored = await db.FindWalletPasskeyAsync(Base64Url(response.RawId), ct);
            if (stored is null || stored.UserId != userId) return false;
            var result = await fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = AssertionOptions.FromJson(challenge.OptionsJson),
                StoredPublicKey = stored.PublicKey,
                StoredSignatureCounter = stored.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = async (args, token) =>
                {
                    var owner = await db.FindWalletPasskeyAsync(Base64Url(args.CredentialId), token);
                    return owner is not null && owner.UserId == userId
                        && (args.UserHandle is null || args.UserHandle.Length == 0 || Encoding.UTF8.GetString(args.UserHandle) == userId);
                }
            }, ct);
            await db.UpdateWalletPasskeyUseAsync(stored.CredentialId, result.SignCount, DateTimeOffset.UtcNow, ct);
            return true;
        }
        catch (Exception ex) when (ex is Fido2VerificationException or JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private Fido2? CreateFido()
    {
        var cfg = options.Value;
        var origins = (cfg.WalletWebAuthnOrigins ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (string.IsNullOrWhiteSpace(cfg.WalletWebAuthnRpId) || origins.Length == 0) return null;
        return new Fido2(new Fido2Configuration
        {
            RPID = cfg.WalletWebAuthnRpId,
            RPName = "RePay",
            Origins = origins.ToHashSet(StringComparer.Ordinal),
            Timeout = 300000
        }, null!);
    }

    private static PublicKeyCredentialDescriptor Descriptor(WalletPasskey key) =>
        new(Base64UrlDecode(key.CredentialId));

    internal static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }
}
