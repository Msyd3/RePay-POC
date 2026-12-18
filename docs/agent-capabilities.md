# Shared RePay agent capabilities and release gates

The RePay core owns conversation policy, model orchestration and grounded read-only research. WhatsApp is a channel adapter; a mobile application must resolve the same authenticated RePay customer identity and may later use its own notification adapter. Never resolve a customer from a phone number typed into an unauthenticated conversation.

## Shipped implementation

- Search: return direct answers supported by retrieved public pages/snippets and code-selected source URLs. Ask for an ambiguous match or location. Do not report an unverified time.
- WhatsApp reminders: registered user issues an explicit request with a relative time (1 minute–23 hours) and short non-sensitive text. PostgreSQL or development SQLite persists the request with a deterministic inbound-message id. A hosted worker claims one due item atomically; the provider acknowledgement and authenticated delivery receipt are distinct. Unknown delivery is not automatically retried. Reminder text is cleared after dispatch, cancellation, expiry or an abandoned claim; terminal metadata is retained for up to seven days. Explicit cancellation applies only to the requesting authenticated customer.
- A long-window WhatsApp reminder requires an approved notification template and consent before enabling it. A template/provider response does not prove delivery. The live two-minute delivery can be validated by issuing a reminder from the customer's WhatsApp and observing it arrive or checking its delivery receipt.

## Next release gates — not enabled yet

1. Choose one booking provider. Implement read-only availability, option ID, verified price/currency, conditions and expiry. Display those before action.
2. Store approval server-side for the same authenticated customer and exact option/price/currency/provider/terms. Reject confirmation when absent, expired, already consumed or materially changed. Use provider idempotency and reconciliation to avoid duplicate bookings.
3. Merchant-hosted secure checkout first; RePay prepares the URL only. Do not store card PAN, CVV or bank verification codes, and never accept them in chat. No payment on the user's behalf until a supported delegated-payment provider exists. Bind authorization to the exact merchant, amount, currency and transaction, preserve provider idempotency, and reconcile ambiguous outcomes. Test denial, expiry, mismatch, and replay before activating.
4. MCP client only to explicitly configured, authenticated servers with scoped tool allowlists; MCP server only with explicitly approved functions, separate identity/access controls and read-only tools initially. Do not expose general customer lookup or payment tools. Validate discovery/tool inputs and results as untrusted data. Use the official MCP specification for implementation and conformance tests.

The instructions are safeguards, not proof that external integrations work. Verified provider operations are the only source of success confirmations.

### Registered identity

The WhatsApp sender number is the account key in the same durable conversation/profile store exposed to OS. A valid existing full name is accepted even for legacy profiles. New or incomplete profiles are asked for their first and family name before normal chat or media interpretation. Self-identity questions (including colloquial Arabic and English) and standalone greetings resolve locally from the sender record, without forwarding the name or mobile to search or generating an identity with the model. Profile replies are excluded from semantic chat history. Forgetting chat memory does not delete registration.

### Stable account identifier

Each existing WhatsApp conversation account is backfilled with a random UUIDv4 stored in the separate `repay_user_identities` directory. New authenticated senders receive their immutable ID transactionally with their first stored conversation (registration may still be pending). The unique phone link ensures re-delivered messages do not allocate new accounts. OS sees the same ID in the existing authenticated analytics endpoint. Registered users can ask for their own ID. A UUID is an identifier, not a login token or proof of ownership. Existing phone-keyed conversations, reminders, queue ranks and avatar links remain compatible; new transfer summaries include the registered sender/recipient's userId alongside the existing fields. Unregistered transfer recipients are not registered by the sender. Future app channels must verify the same account link before accessing data. Preserve this directory during a database migration; do not regenerate or merge conflicting IDs.
