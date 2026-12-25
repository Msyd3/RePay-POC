using System.Security.Cryptography;
using System.Text;

namespace RePay.Vault;

// RePay-operated card vault (isolated module; excluded from the gateway build).
//
// Envelope encryption: every card gets a fresh random 256-bit data key (DEK).
// The PAN is encrypted with AES-256-GCM under the DEK; the DEK is wrapped
// (AES-256-GCM) under a master key supplied by an IMasterKeyProvider
// (environment today, KMS/HSM later). Only ciphertext + nonces + tags +
// wrapped DEK + brand/last4/expiry are ever stored. CVV is never accepted
// by any API here, so it can never be stored. Decryption happens only inside
// this service, only when a single-use autofill grant is redeemed by the
// filler role. Agent-facing views are masked metadata only.
//
// Fixture-only prototype. Real enrollment is not an available capability.
// Managed key custody, durable authenticated capture, release review and actual
// deployment attestation require a separate production implementation.

public enum VaultRole { User, Agent, Filler, Proxy }

public sealed record MaskedVaultCard(Guid Id, string Brand, string Last4, string Expiry, bool AgentEnabled);
public sealed record VaultFillPayload(string Number, string Expiry, string Brand); // never carries CVV
public sealed record VaultAuditEntry(DateTimeOffset At, string Event, string Actor, string Detail);

public sealed record StoredVaultCard(
    Guid Id, Guid OwnerId, string Brand, string Last4, int ExpiryMonth, int ExpiryYear,
    bool AgentEnabled, int KeyVersion,
    byte[] Ciphertext, byte[] Nonce, byte[] Tag,
    byte[] WrappedDek, byte[] WrapNonce, byte[] WrapTag);

public interface ICardVaultStore
{
    void Put(StoredVaultCard card);
    StoredVaultCard? Get(Guid cardId);
    IReadOnlyList<StoredVaultCard> ListByOwner(Guid ownerId);
    IReadOnlyList<StoredVaultCard> All();
}

public sealed class InMemoryCardVaultStore : ICardVaultStore
{
    private readonly Dictionary<Guid, StoredVaultCard> _cards = new();
    public void Put(StoredVaultCard card) => _cards[card.Id] = card;
    public StoredVaultCard? Get(Guid cardId) => _cards.GetValueOrDefault(cardId);
    public IReadOnlyList<StoredVaultCard> ListByOwner(Guid ownerId) =>
        _cards.Values.Where(c => c.OwnerId == ownerId).ToList();
    public IReadOnlyList<StoredVaultCard> All() => _cards.Values.ToList();
}

// KMS abstraction: production swaps this for a KMS/HSM-backed provider where
// master keys never leave the KMS. Wrap/Unwrap are the only operations.
public interface IMasterKeyProvider
{
    int ActiveVersion { get; }
    (byte[] Wrapped, byte[] Nonce, byte[] Tag) WrapDek(ReadOnlySpan<byte> dek, ReadOnlySpan<byte> aad);
    byte[] UnwrapDek(int version, ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag, ReadOnlySpan<byte> aad);
}

public sealed class KeyRingMasterKeyProvider : IMasterKeyProvider, IDisposable
{
    private readonly Dictionary<int, byte[]> _keys = new();
    public int ActiveVersion { get; }

    public KeyRingMasterKeyProvider(int activeVersion, IReadOnlyDictionary<int, byte[]> versions)
    {
        if (activeVersion <= 0 || !versions.ContainsKey(activeVersion) ||
            versions.Any(p => p.Key <= 0 || p.Value is not { Length: 32 }))
            throw new ArgumentException("invalid_master_key_config");
        ActiveVersion = activeVersion;
        foreach (var p in versions) _keys[p.Key] = p.Value.ToArray();
    }

    // Master keys come from the environment (secret manager / KMS injection),
    // never from code, config files, or the database:
    //   REPAY_CARD_VAULT_MASTER_KEY_V1=<base64 32 bytes>  (V2, V3... for rotation)
    //   REPAY_CARD_VAULT_ACTIVE_KEY_VERSION=1
    public static KeyRingMasterKeyProvider? FromEnvironment()
    {
        var versions = new Dictionary<int, byte[]>();
        for (var v = 1; v <= 16; v++)
        {
            var raw = Environment.GetEnvironmentVariable($"REPAY_CARD_VAULT_MASTER_KEY_V{v}");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            byte[] key;
            try { key = Convert.FromBase64String(raw.Trim()); }
            catch (FormatException) { throw new InvalidOperationException("invalid_master_key_config"); }
            if (key.Length != 32) throw new InvalidOperationException("invalid_master_key_config");
            versions[v] = key;
        }
        if (versions.Count == 0) return null;
        var activeRaw = Environment.GetEnvironmentVariable("REPAY_CARD_VAULT_ACTIVE_KEY_VERSION");
        var active = int.TryParse(activeRaw, out var parsed) ? parsed : versions.Keys.Max();
        return new KeyRingMasterKeyProvider(active, versions);
    }

    public (byte[], byte[], byte[]) WrapDek(ReadOnlySpan<byte> dek, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var wrapped = new byte[dek.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_keys[ActiveVersion], tag.Length);
        aes.Encrypt(nonce, dek, wrapped, tag, aad);
        return (wrapped, nonce, tag);
    }

    public byte[] UnwrapDek(int version, ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag, ReadOnlySpan<byte> aad)
    {
        if (!_keys.TryGetValue(version, out var key))
            throw new CryptographicException("master_key_unavailable");
        var dek = new byte[wrapped.Length];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Decrypt(nonce, wrapped, tag, dek, aad);
            return dek;
        }
        catch { CryptographicOperations.ZeroMemory(dek); throw; }
    }

    public void Dispose()
    {
        foreach (var k in _keys.Values) CryptographicOperations.ZeroMemory(k);
        _keys.Clear();
    }
}

public sealed record CardVaultOptions
{
    public bool Enabled { get; init; }
    public bool TestFixturesEnabled { get; init; } // default off
    public bool RealCardsEnabled { get; init; }    // default off; attestation gate below
    public bool PciAttested { get; init; }         // set only after QSA attestation

    // Fail startup rather than run a vault with weak/absent key custody.
    public void Validate(bool isProduction, IMasterKeyProvider? keys)
    {
        // This is an unwired, in-memory prototype, not the production capture
        // service. A boolean is not a PCI assessment or a deployment attestation.
        if (RealCardsEnabled)
            throw new InvalidOperationException("prototype_real_cards_disabled");
        if (!Enabled) return;
        if (isProduction && keys is null)
            throw new InvalidOperationException("card_vault_master_key_required_in_production");
    }
}

public sealed partial class CardVaultService
{
    // Public test fixtures; the only PANs accepted while real cards are off.
    private static readonly HashSet<string> FixturePans =
        ["4242424242424242", "5555555555554444", "5297410000000002"];

    private sealed record Grant(Guid CardId, string MerchantId, long AmountMinor, string Currency,
        string SessionId, DateTimeOffset ExpiresAt, bool Redeemed);

    private readonly ICardVaultStore _store;
    private readonly IMasterKeyProvider _keys;
    private readonly CardVaultOptions _options;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, Grant> _grantsByHash = new();
    private readonly List<VaultAuditEntry> _audit = new();

    public CardVaultService(ICardVaultStore store, IMasterKeyProvider keys,
        CardVaultOptions options, Func<DateTimeOffset>? now = null)
    {
        options.Validate(isProduction: false, keys);
        _store = store; _keys = keys; _options = options;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<VaultAuditEntry> Audit { get { lock (_gate) return _audit.ToList(); } }
    private void Log(string ev, string actor, string detail) => _audit.Add(new(_now(), ev, actor, detail));

    // Enrollment: PAN + expiry only. There is deliberately no CVV parameter.
    public MaskedVaultCard Enroll(Guid ownerId, string pan, int expiryMonth, int expiryYear,
        bool agentEnabled = false)
    {
        if (!_options.Enabled) throw new InvalidOperationException("card_vault_disabled");
        var digits = new string(pan.Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19 || !Luhn(digits))
            throw new ArgumentException("invalid_card_number"); // never echo the PAN
        var isFixture = FixturePans.Contains(digits);
        if (isFixture && !_options.TestFixturesEnabled)
            throw new InvalidOperationException("test_fixtures_disabled");
        if (!isFixture)
            throw new InvalidOperationException("real_cards_disabled");
        if (expiryMonth is < 1 or > 12 || expiryYear < _now().Year ||
            (expiryYear == _now().Year && expiryMonth < _now().Month))
            throw new ArgumentException("invalid_expiry");

        var cardId = Guid.NewGuid();
        var brand = Brand(digits);
        var aad = Aad(ownerId, cardId);
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes(digits);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(dek, tag.Length))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            var (wrapped, wrapNonce, wrapTag) = _keys.WrapDek(dek, aad);
            var stored = new StoredVaultCard(cardId, ownerId, brand, digits[^4..],
                expiryMonth, expiryYear, agentEnabled, _keys.ActiveVersion,
                ciphertext, nonce, tag, wrapped, wrapNonce, wrapTag);
            lock (_gate)
            {
                _store.Put(stored);
                Log("card_enrolled", "user", $"{brand} •••• {stored.Last4}");
            }
            return Mask(stored);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    // Agent surface: masked metadata only — no ciphertext, no PAN, no grant.
    public IReadOnlyList<MaskedVaultCard> AgentListCards(Guid ownerId)
    {
        lock (_gate) return _store.ListByOwner(ownerId).Where(c => c.AgentEnabled).Select(Mask).ToList();
    }

    // Minted only after the user approves in the wallet; returned on the
    // user/filler channel only, never to the agent.
    public string MintGrant(Guid ownerId, Guid cardId, string merchantId, long amountMinor,
        string currency, string sessionId)
    {
        lock (_gate)
        {
            var card = _store.Get(cardId);
            if (card is null || card.OwnerId != ownerId)
                throw new InvalidOperationException("card_not_found");
            if (!card.AgentEnabled) throw new InvalidOperationException("agent_disabled_for_card");
            if (amountMinor <= 0 || !ValidCurrency(currency) || string.IsNullOrWhiteSpace(merchantId) || string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("invalid_grant_binding");
            var raw = "grant_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _grantsByHash[Hash(raw)] = new(cardId, merchantId, amountMinor, currency,
                sessionId, _now().AddMinutes(2), false);
            Log("grant_minted", "user", $"{merchantId} {amountMinor} {currency}");
            return raw;
        }
    }

    // The only decryption path in the system: filler role, single-use,
    // bound to merchant+amount+session, 2-minute expiry, burned on misuse.
    public VaultFillPayload Redeem(VaultRole role, string rawGrant, string merchantId,
        long amountMinor, string currency, string sessionId)
    {
        lock (_gate)
        {
            if (role != VaultRole.Filler)
            {
                Log("redeem_denied_role", role.ToString().ToLowerInvariant(), merchantId);
                throw new UnauthorizedAccessException("filler_role_required");
            }
            var hash = Hash(rawGrant);
            if (!_grantsByHash.TryGetValue(hash, out var g))
                throw new InvalidOperationException("grant_not_found");
            if (g.Redeemed) throw new InvalidOperationException("grant_already_redeemed");
            _grantsByHash[hash] = g with { Redeemed = true }; // burn first, whatever happens next
            if (_now() > g.ExpiresAt)
            {
                Log("redeem_denied_expired", "filler", merchantId);
                throw new InvalidOperationException("grant_expired");
            }
            if (g.MerchantId != merchantId || g.AmountMinor != amountMinor ||
                g.Currency != currency || g.SessionId != sessionId)
            {
                Log("redeem_denied_binding", "filler", merchantId);
                throw new InvalidOperationException("grant_binding_mismatch");
            }
            var card = _store.Get(g.CardId) ?? throw new InvalidOperationException("card_not_found");
            if (!card.AgentEnabled) throw new InvalidOperationException("agent_disabled_for_card");
            var pan = DecryptPan(card);
            Log("grant_redeemed", "filler", $"{merchantId} {amountMinor} {g.Currency}");
            return new VaultFillPayload(pan, $"{card.ExpiryMonth:00}/{card.ExpiryYear % 100:00}", card.Brand);
        }
    }

    // Master-key rotation: re-wrap every DEK under the active version.
    // PAN ciphertext is untouched; old master versions can then be retired.
    public int RotateMasterKey()
    {
        lock (_gate)
        {
            var rotated = 0;
            foreach (var card in _store.All())
            {
                if (card.KeyVersion == _keys.ActiveVersion) continue;
                var aad = Aad(card.OwnerId, card.Id);
                var dek = _keys.UnwrapDek(card.KeyVersion, card.WrappedDek, card.WrapNonce, card.WrapTag, aad);
                try
                {
                    var (wrapped, wrapNonce, wrapTag) = _keys.WrapDek(dek, aad);
                    _store.Put(card with
                    {
                        KeyVersion = _keys.ActiveVersion,
                        WrappedDek = wrapped, WrapNonce = wrapNonce, WrapTag = wrapTag,
                    });
                    rotated++;
                }
                finally { CryptographicOperations.ZeroMemory(dek); }
            }
            if (rotated > 0) Log("master_key_rotated", "system", $"{rotated} cards re-wrapped");
            return rotated;
        }
    }

    private string DecryptPan(StoredVaultCard card)
    {
        var aad = Aad(card.OwnerId, card.Id);
        var dek = _keys.UnwrapDek(card.KeyVersion, card.WrappedDek, card.WrapNonce, card.WrapTag, aad);
        var plaintext = new byte[card.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(dek, card.Tag.Length);
            aes.Decrypt(card.Nonce, card.Ciphertext, card.Tag, plaintext, aad);
            var pan = Encoding.UTF8.GetString(plaintext);
            if (!FixturePans.Contains(pan))
                throw new CryptographicException("prototype_fixture_required");
            return pan;
        }
        catch (CryptographicException)
        {
            throw new CryptographicException("vault_record_authentication_failed"); // no PAN detail
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static MaskedVaultCard Mask(StoredVaultCard c) =>
        new(c.Id, c.Brand, c.Last4, $"{c.ExpiryMonth:00}/{c.ExpiryYear % 100:00}", c.AgentEnabled);
    private static byte[] Aad(Guid owner, Guid card) =>
        Encoding.UTF8.GetBytes($"repay:card-vault:v1:{owner:N}:{card:N}");
    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    private static bool Luhn(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[^(i + 1)] - '0';
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return sum % 10 == 0;
    }
    private static bool ValidCurrency(string currency) =>
        currency is { Length: 3 } && currency.All(c => c is >= 'A' and <= 'Z');
    private static string Brand(string digits) => digits switch
    {
        "5297410000000002" => "mada",
        _ when digits.StartsWith("4") => "Visa",
        _ when digits.StartsWith("5") || digits.StartsWith("2") => "Mastercard",
        _ => "Card",
    };
}
