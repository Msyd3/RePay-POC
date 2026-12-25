using System.Security.Cryptography;
using System.Text;

namespace RePay.Vault;

// VGS Agent Web Gateway model, adapted to the RePay-operated vault:
//
//   user enrolls card once -> vault stores ciphertext only (CardVault.cs)
//   user approves a purchase (merchant host + amount + session)
//     -> vault issues FORMAT-PRESERVING session aliases (PAN alias is
//        Luhn-valid, same length, same BIN + last4, so merchant checkout
//        validation/network detection work; CVC alias same length)
//     -> the AGENT autofills the merchant UI with the aliases; it never
//        sees the real PAN/CVC, in context, DOM, screenshots, or logs
//   browser traffic routes through the outbound proxy
//     -> on submission to the APPROVED destination host only, the proxy
//        intercepts, swaps alias -> real value over the wire, forwards
//     -> the alias is burned on first swap attempt, success or misuse
//
// CVC is never stored: the user enters it at approval time, it lives only
// as AES-GCM ciphertext under an ephemeral per-session key in vault
// memory, and both are zeroed when the session burns/expires. There is
// no persistence path for CVC anywhere in this module.
//
// Prototype scope: fixtures only (real-card gate in CardVault.cs still
// applies), in-memory sessions, swap simulated on a request-body string.
// Operating a real TLS-intercepting proxy ourselves puts RePay in full
// PCI DSS scope for the proxy + vault (see docs/card-vault-pci.md and
// docs/secure-autofill-architecture.md) — that is the trade vs VGS /
// Evervault, where the provider operates the proxy inside its own PCI
// Level 1 environment.

/// What the agent is allowed to see and type into the merchant UI.
public sealed record AgentSessionAliases(
    string PanAlias, string? CvcAlias, string Expiry, string Brand, string Last4,
    string MerchantHost, DateTimeOffset ExpiresAt);

public sealed partial class CardVaultService
{
    private sealed class AliasSession
    {
        public required Guid CardId;
        public required string MerchantHost;   // the ONE approved destination
        public required long AmountMinor;
        public required string Currency;
        public required string SessionId;
        public required string PanAlias;
        public string? CvcAlias;
        public byte[]? CvcCipher;              // transient, memory-only
        public byte[]? CvcNonce;
        public byte[]? CvcTag;
        public byte[]? CvcKey;                 // ephemeral, zeroed on burn
        public required DateTimeOffset ExpiresAt;
        public bool Burned;
    }

    private readonly Dictionary<string, AliasSession> _aliasSessionsByHash = new();
    public static readonly TimeSpan AliasSessionTtl = TimeSpan.FromMinutes(10);

    // Issued only after the user approves in the wallet. cvcAtApproval is
    // typed by the user in the approval sheet (never by the agent, never
    // persisted); pass null when the merchant does not need a CVC.
    public AgentSessionAliases IssueAliases(Guid ownerId, Guid cardId, string merchantHost,
        long amountMinor, string currency, string sessionId, string? cvcAtApproval = null)
    {
        lock (_gate)
        {
            var card = _store.Get(cardId);
            if (card is null || card.OwnerId != ownerId)
                throw new InvalidOperationException("card_not_found");
            if (!card.AgentEnabled) throw new InvalidOperationException("agent_disabled_for_card");
            var host = NormalizeHost(merchantHost);
            if (host is null || amountMinor <= 0 || !ValidCurrency(currency) || string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("invalid_alias_binding");
            string? cvc = null;
            if (cvcAtApproval is not null)
            {
                cvc = new string(cvcAtApproval.Where(char.IsDigit).ToArray());
                if (cvc.Length is < 3 or > 4) throw new ArgumentException("invalid_cvc");
            }

            var pan = DecryptPan(card); // inside vault only; never returned
            try
            {
                string alias;
                do { alias = FormatPreservingAlias(pan); }
                while (alias == pan || _aliasSessionsByHash.ContainsKey(Hash(alias)));

                var session = new AliasSession
                {
                    CardId = cardId, MerchantHost = host, AmountMinor = amountMinor,
                    Currency = currency, SessionId = sessionId, PanAlias = alias,
                    ExpiresAt = _now().Add(AliasSessionTtl),
                };
                if (cvc is not null)
                {
                    do { session.CvcAlias = RandomDigits(cvc.Length); }
                    while (session.CvcAlias == cvc);
                    session.CvcKey = RandomNumberGenerator.GetBytes(32);
                    session.CvcNonce = RandomNumberGenerator.GetBytes(12);
                    var plain = Encoding.UTF8.GetBytes(cvc);
                    session.CvcCipher = new byte[plain.Length];
                    session.CvcTag = new byte[16];
                    using var aes = new AesGcm(session.CvcKey, session.CvcTag.Length);
                    aes.Encrypt(session.CvcNonce, plain, session.CvcCipher, session.CvcTag);
                    CryptographicOperations.ZeroMemory(plain);
                }
                _aliasSessionsByHash[Hash(alias)] = session;
                Log("aliases_issued", "user", $"{host} {amountMinor} {currency} •••• {card.Last4}");
                return new AgentSessionAliases(alias, session.CvcAlias,
                    $"{card.ExpiryMonth:00}/{card.ExpiryYear % 100:00}",
                    card.Brand, card.Last4, host, session.ExpiresAt);
            }
            finally { /* pan is a managed string; drop the reference promptly */ pan = ""; }
        }
    }

    // Simulated outbound-proxy swap only. This string substitution is NOT a
    // production egress or payment authorization mechanism. In production this runs inside the
    // proxy at TLS interception time; here it transforms a request body.
    // Only the Proxy role, only to the approved host, only once: any
    // attempt (wrong role/host/amount/session, expired, replay) burns
    // the alias and the real values are never emitted.
    public string ProxySwap(VaultRole role, string destinationHost, string sessionId,
        long amountMinor, string currency, string requestBody)
    {
        lock (_gate)
        {
            var session = FindSessionInBody(requestBody)
                ?? throw new InvalidOperationException("alias_not_found");
            Burn(session); // single-use whatever happens next
            if (role != VaultRole.Proxy)
            {
                ZeroTransientCvc(session);
                Log("swap_denied_role", role.ToString().ToLowerInvariant(), session.MerchantHost);
                throw new UnauthorizedAccessException("proxy_role_required");
            }
            if (_now() > session.ExpiresAt)
            {
                ZeroTransientCvc(session);
                Log("swap_denied_expired", "proxy", session.MerchantHost);
                throw new InvalidOperationException("alias_expired");
            }
            var host = NormalizeHost(destinationHost);
            if (host != session.MerchantHost || session.SessionId != sessionId ||
                session.AmountMinor != amountMinor || session.Currency != currency)
            {
                ZeroTransientCvc(session);
                Log("swap_denied_binding", "proxy", host ?? "invalid-host");
                throw new InvalidOperationException("alias_binding_mismatch");
            }
            try
            {
                var card = _store.Get(session.CardId)
                    ?? throw new InvalidOperationException("card_not_found");
                if (!card.AgentEnabled) throw new InvalidOperationException("agent_disabled_for_card");
                var pan = DecryptPan(card);
                var swapped = ReplaceAliasForms(requestBody, session.PanAlias, pan);
                if (session.CvcAlias is not null)
                    swapped = ReplaceStandalone(swapped, session.CvcAlias, DecryptTransientCvc(session));
                Log("alias_swapped", "proxy", $"{session.MerchantHost} {amountMinor} {session.Currency}");
                return swapped;
            }
            finally { ZeroTransientCvc(session); }
        }
    }

    private AliasSession? FindSessionInBody(string body)
    {
        foreach (var s in _aliasSessionsByHash.Values)
        {
            if (s.Burned) continue;
            if (BodyContainsAlias(body, s.PanAlias)) return s;
        }
        // Also match burned sessions so replay is reported as burned,
        // not silently forwarded with a dead alias.
        foreach (var s in _aliasSessionsByHash.Values)
            if (BodyContainsAlias(body, s.PanAlias))
                throw new InvalidOperationException("alias_already_burned");
        return null;
    }

    private void Burn(AliasSession s)
    {
        s.Burned = true;
        if (s.CvcKey is not null && _now() > s.ExpiresAt) ZeroTransientCvc(s);
    }

    private static void ZeroTransientCvc(AliasSession s)
    {
        if (s.CvcKey is not null) CryptographicOperations.ZeroMemory(s.CvcKey);
        if (s.CvcCipher is not null) CryptographicOperations.ZeroMemory(s.CvcCipher);
        s.CvcKey = s.CvcCipher = s.CvcNonce = s.CvcTag = null;
    }

    private static string DecryptTransientCvc(AliasSession s)
    {
        var plain = new byte[s.CvcCipher!.Length];
        try
        {
            using var aes = new AesGcm(s.CvcKey!, s.CvcTag!.Length);
            aes.Decrypt(s.CvcNonce!, s.CvcCipher, s.CvcTag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Same length, same BIN (first 6) + last4, random middle, Luhn-valid:
    // merchant forms validate it like a real card, network detection works.
    private static string FormatPreservingAlias(string pan)
    {
        var chars = pan.ToCharArray();
        for (var i = 6; i < chars.Length - 4; i++)
            chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        // Fix Luhn by searching one middle digit (position len-5).
        var fix = chars.Length - 5;
        for (var d = 0; d <= 9; d++)
        {
            chars[fix] = (char)('0' + d);
            if (Luhn(new string(chars))) break;
        }
        return new string(chars);
    }

    private static string RandomDigits(int length) =>
        string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        });

    private static bool BodyContainsAlias(string body, string alias) =>
        body.Contains(alias) || body.Contains(Grouped(alias, ' ')) || body.Contains(Grouped(alias, '-'));

    private static string ReplaceAliasForms(string body, string alias, string real) =>
        body.Replace(alias, real)
            .Replace(Grouped(alias, ' '), Grouped(real, ' '))
            .Replace(Grouped(alias, '-'), Grouped(real, '-'));

    private static string Grouped(string digits, char sep)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < digits.Length; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append(sep);
            sb.Append(digits[i]);
        }
        return sb.ToString();
    }

    // CVC alias is short, so only replace it as a standalone token to
    // avoid mangling unrelated numbers in the body.
    private static string ReplaceStandalone(string body, string alias, string real)
    {
        var sb = new StringBuilder(body.Length);
        var i = 0;
        while (i < body.Length)
        {
            if (i + alias.Length <= body.Length &&
                string.CompareOrdinal(body, i, alias, 0, alias.Length) == 0 &&
                (i == 0 || !char.IsDigit(body[i - 1])) &&
                (i + alias.Length == body.Length || !char.IsDigit(body[i + alias.Length])))
            {
                sb.Append(real);
                i += alias.Length;
            }
            else sb.Append(body[i++]);
        }
        return sb.ToString();
    }

    // Exact HTTPS origin only; refuse userinfo, paths, query, alternate
    // ports, IP addresses and non-HTTPS schemes. Not a production egress guard.
    private static string? NormalizeHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 253 ||
            raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\' || c == '%'))
            return null;
        var value = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            return null;
        var host = uri.IdnHost.ToLowerInvariant();
        if (!host.Contains('.') || host.EndsWith('.') || host.Contains(".."))
            return null;
        return host;
    }
}
