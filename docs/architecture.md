# Architecture

## File ownership

| Directory | Responsibility |
| --- | --- |
| `Program.cs` | Dependency registration, HTTP pipeline, routes and startup |
| `Configuration/` | One configuration contract, startup validation and service registration |
| `Application/Ports/` | Provider-neutral contracts used by application workflows |
| `Endpoints/` | Meta webhook validation and authenticated aggregate API |
| `Application/` | WhatsApp orchestration, checkpoints, retries and sequencing |
| `Domain/Conversations/` | Language, transfer slots, edits, names, amount parsing and lifecycle |
| `Infrastructure/WhatsApp/` | Meta Graph API HTTP payloads |
| `Infrastructure/AI/` | Groq/Gemini clients, provider selection and fallback |
| `Infrastructure/Persistence/` | PostgreSQL/SQLite conversations, aggregate metrics, local locks |
| `Legacy/` | Compatibility helpers and old providers; not registered as active providers |
| `wwwroot/` | Dashboard and bundled font |
| `tests/` | Deterministic conversation, storage, payload and UI regression checks |
| `docs/` | Operational handover and migration guidance |

The existing C# namespace is preserved during this directory refactor to avoid changing callers and stored model types. Some compatibility types remain referenced by persisted state; do not delete Legacy blindly.

## Configuration boundary

`RePayOptions` is the one place application code reads platform configuration. Public addresses, provider base URLs and CORS origins are defined once under the `RePay` section. Secrets (Meta tokens, database strings, AI keys and verification tokens) are environment-only and never belong in source code, `appsettings.json`, logs, health checks or client bundles.

| Need | Stable configuration |
| --- | --- |
| Meta callback and public API | `https://api.repay.sa` |
| Wallet confirmation links | `https://wallet.repay.sa` |

The host behind `api.repay.sa` can move from Render to Tarout, or again later, through DNS/edge routing after health checks. Meta should keep one callback URL.

## Data ownership boundary

| Data | Current owner | Long-term owner | Code boundary |
| --- | --- | --- | --- |
| Conversation context, agent memory, model traces and tool runs | Tarout | Tarout | `ConversationStore` and `Infrastructure/AI/` |
| Customer profile, identity, permissions and financial operation records | Tarout temporarily | Google Cloud | `IUserProfileDirectory` |
| Card details and payment credentials | Customer device (encrypted vault) | Customer device | `Wallet/public/js/device-vault.js` |

`IUserProfileDirectory` is a boundary rather than a database query inside the chat flow. The existing Tarout implementation is a temporary compatibility adapter. When customer data moves to Google Cloud, add a Google implementation and replace its single registration in `ServiceRegistration`; the WhatsApp workflow and AI memory remain unchanged.

## Message path

1. Meta POSTs `/webhooks/whatsapp`.
2. Endpoint verifies `X-Hub-Signature-256` using the app secret; malformed/unsigned requests fail closed, then queues the event and returns HTTP 200.
3. A hosted worker processes queued events. PostgreSQL stores a durable inbox when configured; otherwise the bounded in-memory queue can lose pending events on restart.
4. Orchestrator ignores status-only payloads and stale messages, locks per user, loads state and deduplicates IDs.
5. Domain code extracts deterministic slots and asks the model for contextual interpretation where needed. Shared phone numbers are withheld from model context.
6. Pending response is saved before sending. Meta client sends the text or website button; delivery checkpoint is saved after acceptance.
7. Meta may later report failed delivery even after accepting a send request. Acceptance is not delivery; current code does not persist delivery statuses.

## Persistence and concurrency limits

State is JSON keyed by sender phone in `repay_conversations`. Parameterized SQL is used. PostgreSQL preserves data between revisions; container-local SQLite does not.

Locks are process-local and deduplication history is bounded. This POC is not safe for unrestricted horizontal scaling, and sending plus saving a checkpoint is not an atomic transaction with Meta. For production implement distributed per-user serialization, durable PostgreSQL inbox/outbox, message status persistence, retention/deletion and authenticated administrative identities. Cloud Run max-instance settings are operational limits, not a distributed-lock guarantee (revision overlap may still happen).
