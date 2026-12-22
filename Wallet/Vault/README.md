# RePay-operated vault — phase 1 (isolated sandbox)

The vault is owned and operated by RePay, not a third-party card vault. Phase 1
introduced a separate .NET 10 core project and PostgreSQL persistence
for **synthetic fixtures only**. No real PAN, expiry, CVV, PIN, bank OTP or
customer-entered payment credential is accepted. There is no payment executor,
real-card HTTP route, public capture form, or access
from chat, agents, MCP or OS. Phase 2 below adds an optional synthetic-only wallet bridge; the live setting remains off by default.

## Implemented
- Dedicated schema intended for a separate database and service identity;
  project is excluded from the wallet/WhatsApp gateway build and container.
- Fixed Visa, Mastercard and mada test fixtures; cryptographically random
  opaque synthetic credential generated inside the vault, never returned.
- AES-256-GCM authenticated encryption with fresh 96-bit random nonce and
  128-bit authentication tag. Associated data binds owner UUID, card UUID,
  fixture and key version. No plaintext export method.
- Versioned key ring injected by the caller; offline transactional rotation per
  owner using both old and new keys. Missing key or tampered envelope fails
  closed. No keys in code or database.
- Owner-scoped list, idempotent add, exactly one primary among nonempty cards,
  agent enable/revoke as a preference only, delete and primary promotion.
  Concurrent changes serialize on the owner row. Audit events contain only
  identifiers, action and timestamp and commit in the same transaction.

The authenticated canonical UUID must come from a trusted RePay identity
service, never directly from an untrusted request. The core library itself has no
network listener or user authentication; the sandbox host exposes health and an opt-in signed fixture bridge. A production private API must enforce that
boundary, step-up authentication on sensitive mutations, rate limits and
service-to-service authentication before connecting it to the wallet.

## Run sandbox checks
Use a disposable PostgreSQL database named `repay_vault_ci`. Set
`REPAY_VAULT_TEST_POSTGRES` to its connection string in the test environment,
then run:

```sh
dotnet run --project Wallet/Vault/Checks/RePay.Vault.Checks.csproj
```

The independent GitHub Actions job creates its own disposable PostgreSQL
instance. Do not run these checks against user data. Test keys are generated
in memory; never reuse them. The gateway has no reference to the vault project.

## Before live card enrollment (not implemented; do not enable)
1. Provision a dedicated RePay vault process and separate database on private
   networking. Create migration and least-privilege runtime identities; runtime
   must not own tables, alter schema, or update/remove audit records. Deny
   access from the gateway/AI database and restrict network ingress/egress.
2. Implement managed key custody with independent key access, rotation and
   destruction, key usage limits, monitoring and tested backup/recovery.
   The in-memory sandbox key ring is not production key management.
3. Implement an authenticated first-party capture flow and private API with
   strict request schemas, reauthentication, no request-body/credential logging,
   explicit permissions, owner binding and audit monitoring. Expose only
   opaque IDs, brand and last four to the wallet (not to agent/MCP by default).
4. Select an authorized payment execution method; bind merchant, amount,
   currency, card, expiry and single-use approval; reconcile duplicate/ambiguous
   outcomes. Agent preference is never payment approval. No generic browser
   autofill/general credential forwarding.
5. Establish retention/deletion and backup purge policy (row deletion is not
   secure erasure of historical backups), incident response, threat model,
   penetration test and independent PCI/security/compliance review of the
   actual deployed environment and payment method before receiving real data.
   Never retain CVV for future use; never send PAN/CVV to an LLM.

PCI SSC references:
- https://www.pcisecuritystandards.org/faqs/1318/
- https://www.pcisecuritystandards.org/faqs/1319/

This phase is neither PCI certification nor authorization to collect real
payment data. Production enrollment and payments remain disabled.

## Dedicated sandbox host (Tarout)
The separate Dockerfile builds the vault host only. Deploy this directory to a
new sandbox application in Saudi Arabia with a dedicated PostgreSQL database;
never reuse the gateway database or its application. Set
`REPAY_VAULT_MODE=synthetic-only` and inject a newly generated 256-bit key as
base64 in secret `REPAY_VAULT_KEY_V1` before starting the application. Database
connection details come from its own Tarout database attachment. The host
requires encrypted PostgreSQL transport; set `REPAY_VAULT_DB_CA_PATH` to a trusted
database CA file to enforce full certificate and hostname verification. The
sandbox initializes its isolated schema and exposes only generic read-only
readiness at / and /health. Database readiness is sampled in the background.
No real-card or payment route exists. The optional signed synthetic bridge is described below.
Do not interpret this sandbox container or a public health endpoint as a
production-ready private service. Production network policy, roles, key
management, certificate verification and compliance remain release gates.

## Phase 2: optional wallet bridge (sandbox only)

The host now supports an optional signed server-to-server test-fixture bridge.
It stays absent unless `REPAY_VAULT_BRIDGE_KEY_V1` is a valid, independently
generated 32-byte base64 key. The wallet gateway must be configured with the
same value as `RePay__WalletVaultSandboxBridgeKey` and explicitly opt in via
`RePay__WalletVaultSandboxEnabled=true` (plus the existing wallet auth and test
card flags). No bridge key is sent to the browser or included in source control.

The gateway validates its wallet session, registration, origin and CSRF for
mutations, obtains the immutable account UUID server-side, and signs strictly
bounded requests to the pinned RePay sandbox HTTPS endpoint. The vault checks
HMAC-SHA256, timestamp, nonce/replay, action schema and ownership. The list
contains only test-card ID, brand, last four, primary and agent preference.
No card data entry, payment execution, agent credentials, or external-agent API
is enabled. The replay cache is single-instance, in-memory and not suitable
for production. Production requires a private network, durable replay
protection, independent service identity, least-privilege database role,
reauthentication, managed keys, and compliance reviews described above.

If the bridge is enabled but unavailable, card routes fail closed (no fallback
writes to the chat database). With the flag disabled, the existing test-card
store remains unchanged. Existing legacy test fixtures are not migrated or
deleted; switching stores may temporarily hide them. Keep the flag disabled
until tested with the approved sandbox, and confirm the cutover separately
before restarting the shared gateway.
