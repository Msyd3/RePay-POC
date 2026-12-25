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
is enabled. Authenticated bridge requests claim a nonce durably in PostgreSQL before dispatch.
A unique DB constraint rejects a replay across replicas and restarts; database time
independently enforces the signature window. Expired claims are cleaned in bounded
batches, retaining no request payload. Database errors fail closed. Production still
requires a private network, independent service identity, deployment of the least-
privilege role, reauthentication, managed keys, and compliance reviews.

If the bridge is enabled but unavailable, card routes fail closed (no fallback
writes to the chat database). With the flag disabled, the existing test-card
store remains unchanged. Existing legacy test fixtures are not migrated or
deleted; switching stores may temporarily hide them. Keep the flag disabled
until tested with the approved sandbox, and confirm the cutover separately
before restarting the shared gateway.

## Phase 3: durable nonce claims and separate database identities

Every schema mode still requires the vault's synthetic-only application mode.
- `REPAY_VAULT_SCHEMA_MODE=sandbox-bootstrap` (default) preserves the existing
  isolated test deployment. It initializes schema on startup and must NOT be
  used for real card data.
- `REPAY_VAULT_SCHEMA_MODE=migrate-only` runs a one-shot migration under the
  dedicated migration identity, verifies the database name and TLS, and exits.
  It does not require the vault encryption or bridge key and never opens an HTTP
  listener. Run as a migration job, not a continuously restarted web service.
- `REPAY_VAULT_SCHEMA_MODE=managed-runtime` performs no DDL and rejects elevated
  database credentials, table/schema/database owner roles, schema creation rights,
  missing operation grants and audit modification/read privileges at startup.
  It needs a separately provisioned runtime role and a successfully migrated schema.
  It is opt-in; the deployed sandbox can continue to bootstrap until the hosting
  administrator provisions separate roles. This startup check is defense in depth,
  not a complete security/authorization audit.

After the dedicated database is migrated, a database administrator can create a
new login role (no superuser, createdb, createrole, replication, bypass RLS, or
membership in privileged/owner roles) using private credential management. Apply
`runtime-grants.sql` **only** in the isolated vault database using `psql` with the
role name variable `vault_runtime_role` (never a password on the command line).
Assign the separate runtime connection secret to the service and set
`managed-runtime`. Do not assign the migration identity or its credentials to
runtime. The migration job must not receive the AES or bridge keys. Runtime needs
its own key custody separately; separate secret roles do not replace managed KMS.
Test restoration, access review, monitoring, and private-network policy in the
actual environment before enabling real credentials. Existing deployments are
not automatically switched to this mode or granted new permissions.

## Phase 4 candidate: independently wrapped key custody (synthetic only)

This change is an **opt-in production-preparation step**, not live enrollment.
The existing sandbox path stays unchanged. `REPAY_VAULT_MODE=synthetic-only`
remains mandatory; no PAN, CVV, payment credential or real-card HTTP route is
introduced. Use a separate staging vault and database; never switch the live
wallet gateway or restart it just to test this feature.

The vault can now unwrap versioned 256-bit synthetic data-encryption keys
using RePay's own Google Cloud KMS key. The KMS wrapping key is non-exportable;
the data keys are available in vault process memory after startup (this is
**not** per-card HSM encryption, automatic cryptographic erasure, or a claim
of PCI compliance). A dedicated workload identity must have decrypt-only
permission on the exact KMS key, with separate administrative and wrapping
identities. Do not copy service-account private keys into the repo or chat;
use an approved workload identity / Application Default Credentials mechanism.
The Tarout environment's ability to supply such identity has not been verified.
Use the jurisdiction/location approved for the actual deployment.

### Prepare a staging deployment

1. Provision a dedicated test KMS symmetric encryption key, separate migration
   and runtime DB identities, private network policy and verified DB TLS.
   Review the operator IAM assignments, audit logging, and key lifecycle.
2. Under a separate authorized wrapping identity, generate independent random
   32-byte data keys for every version. Encrypt each under KMS with UTF-8
   additional authenticated data exactly:
   `repay:vault:synthetic-keyring:v1:<deployment-context>:<integer-version>`.
   Store only the base64-wrapped ciphertexts in the vault app configuration;
   never print or put unwrapped keys in shell history, deployment variables,
   source control, logs or chat. Delete transient plaintext according to the
   approved key ceremony. For staged migration of existing records, wrap the
   existing historical key using an approved key ceremony; do not regenerate
   a key under a version that already protects stored records.
3. Configure a **new** managed-runtime staging host (not the existing live
   gateway) with `REPAY_VAULT_MODE=synthetic-only`,
   `REPAY_VAULT_SCHEMA_MODE=managed-runtime`,
   `REPAY_VAULT_KEY_MODE=gcp-kms-wrapped`,
   `REPAY_VAULT_KMS_KEY=projects/<project>/locations/<location>/keyRings/<ring>/cryptoKeys/<key>`,
   `REPAY_VAULT_KMS_CONTEXT=<stable-deployment-context>` (letters, digits, `-`, `_`),
   `REPAY_VAULT_KMS_ACTIVE_VERSION=<positive-integer>`, and
   `REPAY_VAULT_KMS_WRAPPED_KEYS={"1":"<wrapped-base64>","2":"<wrapped-base64>"}`
   (at most eight versions). **Remove** `REPAY_VAULT_KEY_V1` in this mode. Keep
   the synthetic wallet bridge disabled until staging checks succeed. A missing
   key, ambiguous version, invalid KMS checksum, KMS error, bad role or missing
   historical key causes startup to fail before serving traffic. The legacy
   sandbox defaults are deliberately preserved without these new opt-in settings.
4. Run the existing isolated database suite plus wrapped-key checks. In staging,
   verify actual workload identity, correct/incorrect AAD, KMS outage/revoked
   permission, historical fixtures and key rotation/restore. Quiesce writes
   during a key-version cutover; every replica must know the versions that can
   appear in the database before activating new writes. Perform a verified full
   rotation and backup/restore review before retiring any old data key or KMS
   key version. Do not delete a key or switch production without an approved
   migration and rollback plan. KMS revocation blocks a subsequent startup; it
   does not remove data keys already resident in a running process.

References: [Google Cloud KMS encryption and decryption](https://docs.cloud.google.com/kms/docs/encrypt-decrypt),
[Google Cloud KMS key management](https://docs.cloud.google.com/kms/docs/key-management),
[PCI DSS](https://www.pcisecuritystandards.org/standards/pci-dss/).

### Live release gates (still not met)

- Review the design and provider/acquirer authorization for a live, tokenized
  enrollment and payment method before building a real credential capture path;
  the fixture API must never be reinterpreted as a real-card API. Keep CVV,
  PIN, OTP and agent access out of persistent storage.
- Verify actual runtime isolation, least privilege, private networking, KMS
  workload identity and audited key rotation/restoration on hosting. A unit
  test of the loader is not evidence that those controls are configured.
- Implement and verify authenticated enrollment with reauthentication, owner
  binding and no credential logging; maintain separate synthetic and live
  stores and identifiers. Test idempotency, cross-owner denial, deletion and
  revocation, backpressure, abuse monitoring and independent security review.
- Obtain applicable provider, PCI/security and regulatory review with evidence
  for the deployed environment. Keep live enrollment disabled meanwhile.

### Portability: Tarout today, another host or key custodian later

RePay owns the database, card identifiers and encrypted envelope format. The
`IWrappedKeyProvider` boundary keeps provider-specific resource formats,
credentials and transport out of the loader and the core project. Google KMS
is one optional adapter; adding another custodian requires a separately
reviewed adapter, not a change to card records or the wallet API. KMS does not
receive card contents; it handles the wrapped data keys. The container and
PostgreSQL schema are host-neutral; on a different host supply the target's
trusted CA using `REPAY_VAULT_DB_CA_PATH`, a verified database identity and
new least-privilege roles rather than reusing Tarout credentials. The existing
Tarout-specific pooler compatibility case does not apply to other hosts.

For a planned transfer (synthetic staging rehearsal first):

1. Inventory every persisted encryption-key version, vault/identity storage,
   deployment context and bridge settings. Use stable user UUIDs and card IDs;
   migrating the identity system must preserve UUIDs, not regenerate them.
2. Create an isolated destination service and database with separate migration,
   runtime and backup identities. Verify the region, TLS/private network,
   restore access and key administration before transferring anything.
3. In a controlled key ceremony, rewrap each **same** historical data key with
   the destination custodian under the same context/version AAD. The wrapping
   key and ciphertext change; the historical data-key bytes and version do not.
   Do not copy plaintext keys through logs, databases or deployment secrets.
   Retain the source custodian and recovery materials until the recovery window
   closes; no key deletion or irreversible source shutdown as part of testing.
4. Quiesce writes for cutover; encrypt and transfer a database backup using
   approved `pg_dump`/`pg_restore` (including audit and nonce state). Restore
   destination schema and identities, revoke unintended privileges and compare
   row counts and integrity. Verify every key version exists, decrypt test
   fixtures for every version under the destination adapter, cross-owner denial,
   primary/agent preference consistency, deletion, API and readiness. A fake
   adapter test proves record-format portability, not an operational provider
   migration or backup/restore drill. Do that drill independently before real
   cutover. Never run the fixture checks against customer data.
5. Test rollback with both data and identity cutover coordinated. Keep one
   writer at a time; a stale snapshot is not a rollback once new writes exist.
   Do not enable live card collection until the live migration and continuity
   runbook has been tested and independently reviewed.
