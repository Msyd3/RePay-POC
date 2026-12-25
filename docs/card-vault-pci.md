# RePay card vault — self-hosted, no provider (initial phase)

Mohammed's direction (2026-12-25): initially the vault lives at RePay,
without a third-party provider. This document records what is built and the
hard gate before any real card.

## Built (local only, not published, no real PAN ever entered)

- Isolated module: `Wallet/Vault/Core/CardVault.cs` (excluded from the
  gateway build; the gateway/agent/MCP never hold decrypt capability).
- Envelope encryption: fresh AES-256-GCM data key per card encrypts the PAN;
  the data key is wrapped by a master key from `IMasterKeyProvider`
  (environment-injected key ring today: `REPAY_CARD_VAULT_MASTER_KEY_V{n}` +
  `REPAY_CARD_VAULT_ACTIVE_KEY_VERSION`; KMS/HSM provider later).
- Stored: ciphertext, nonces, tags, wrapped DEK, key version, brand, last4,
  expiry. **CVV is never accepted by any API, so it can never be stored**
  (PCI DSS Req. 3.3.1.2 prohibits storing CVV after authorization anyway).
- Decryption exists in exactly one place: redemption of a single-use,
  2-minute autofill grant bound to merchant + amount + session, by the
  filler role only. Agent APIs return masked metadata only; audit entries
  contain no PAN; errors never echo card data; DEK/plaintext buffers are
  zeroed best-effort.
- Master-key rotation re-wraps DEKs without touching PAN ciphertext.
- Wallet secure-entry page posts to the vault endpoint only
  (`POST /vault/cards`, same-origin); test fixtures are gated by env flag,
  default off.
- Checks: `dotnet run --project Wallet/Vault/Checks -- --card-vault-only`
  (20 checks: roundtrip, tamper, agent cannot redeem, single-use, binding,
  expiry, rotation, startup gates). Dev keys are generated in memory in
  tests only.

## The gate: real cards stay OFF until attestation

`RealCardsEnabled` requires `PciAttested`; startup validation refuses
real cards without it, and refuses production without a master key.
Self-hosting real PANs puts RePay itself in full PCI DSS scope — likely
Level 1/2 depending on volume — meaning before the first real card:

- QSA assessment and Attestation of Compliance (not self-assessment alone
  at higher levels), annual ROC/AOC cycle.
- HSM/KMS-backed key custody with dual control / split knowledge, key
  rotation and destruction procedures, usage monitoring.
- Network segmentation of the cardholder-data environment, separate
  database/service identities, least-privilege runtime roles, egress denial.
- Vulnerability management, quarterly ASV scans, annual penetration tests,
  file-integrity monitoring, centralized logging/SIEM, incident response.
- SAMA perimeter confirmation (payment services licensing) and PDPL
  compliance for card data as sensitive personal data, incl. residency.
- mada rules: online mada requires CVV + 3-D Secure at purchase time; the
  user enters CVV transiently at approval — it is never stored.

Until that attestation exists, the code is ready but the real-card flag
stays off, and only public test fixtures can be enrolled (flag-gated).
This is an engineering summary, not legal/compliance advice.
