# RePay self-hosted card vault: release gates

Status: **synthetic-only; do not enter real payment credentials.** The public
wallet card endpoints accept only fixture identifiers. `CardVaultService`
and its alias simulation are isolated core prototypes, not a deployed card
capture service or a real browser/checkout integration. The established
PostgreSQL vault host stores encrypted random synthetic credentials and is a
different implementation; it does not persist the prototype's PAN records.

## What can be verified now
- `dotnet run --project Wallet/Vault/Checks -- --card-vault-only` executes
  focused fixture-only tests without a database or network (including owner
  isolation, role, currency, origin, expiry, replay, and the real-card lock).
- The existing disposable PostgreSQL vault test job is separate and does
  not establish real capture, PCI compliance or actual production isolation.
- `RealCardsEnabled` and `PciAttested` are legacy prototype options. A
  caller-supplied flag is not attestation. The prototype rejects any attempt
  to enable real enrollment and accepts known public test fixtures only.
- The simulated swap transforms a string and is not a real payment
  authorization, authenticated service identity, or approved egress control.
  Do not expose that method to an untrusted client or the agent. Real
  payment integrations need explicit destination and structured checkout
  validation, not generic body replacement.

## Required before a real card
1. Select the enrollment/execution architecture: self-hosted by RePay, or
   a hosted provider with an approved Saudi/mada service. Obtain written
   processor, scheme and regulatory confirmation for the intended use case.
2. Separate first-party capture origin and cardholder-data environment;
   no general wallet frontend or agent response/log may receive credentials.
   Authenticate and reauthenticate the cardholder, bind the canonical user
   ID on the server, rate-limit, stop collection when a prerequisite fails.
3. Provision dedicated private vault database with TLS hostname validation,
   migration/runtime roles, separate identities and network restrictions.
   Implement durable encrypted records and deletion/audit lifecycle. The
   in-memory prototype is not durable storage. Review the separate managed
   key custody work and verify actual KMS/HSM access and key rotation,
   backup restore and incident response before collecting real card data.
4. Only verified merchant/processor destinations and orders may execute.
   Approval must bind identity, merchant, exact amount, currency, card,
   order and expiry, and be consumed atomically across retries/replicas.
   Handle 3-D Secure with direct cardholder verification, never through the
   agent. Never retain CVV for future use. Prevent real data in prompts,
   snapshots, browser agent tools, logs or analytics.
5. Obtain applicable PCI DSS assessment/validation from qualified parties,
   security testing of the actual deployed environment, and Saudi
   regulatory/payment network authorization. Validate retention, deletion,
   data residency and recovery before any real payment credential is
   entered. Maintain a documented release decision.

PCI SSC references:
- https://www.pcisecuritystandards.org/faqs/1318/
- https://www.pcisecuritystandards.org/faqs/1319/

A successful CI job, encryption at rest, or a configuration flag is not
approval for live use. Do not turn the prototype into a public PAN API.
