# Wallet subscription tracking (local release candidate)

Authenticated wallet API only. Records are schedule metadata, not payment instructions, authorization, funds, or a merchant account connection. A record marked as a trial means its next stated payment is due on the trial end date; this does not call or cancel a merchant.

## Routes

The existing wallet session bearer/cookie and origin checks apply to every route. Mutations (including search) also require `X-CSRF-Token`; all routes reject a session whose account registration is incomplete. Account identity is derived server-side. There are no user-id request fields.

- `GET /api/subscriptions` — `{subscriptions:[...]}`, ordered by next payment date.
- `POST /api/subscriptions` — 201 and `{subscription:{...}}`.
- `PATCH /api/subscriptions/{id}` — complete editable record, same payload as POST, returns `{subscription:{...}}`.
- `DELETE /api/subscriptions/{id}` — `{deleted:true}`; deletes tracking metadata only, not the merchant's real subscription.
- `POST /api/subscriptions/search` — `{"query":"Adobe"}` returns `{available:boolean,results:[{name,domain,url}]}`. Empty/unavailable is a supported outcome; manual entry remains available.

POST/PATCH example (synthetic):

```json
{
  "serviceId": "netflix",
  "name": "Netflix",
  "amountMinor": 3500,
  "currency": "SAR",
  "interval": "monthly",
  "startedDate": "2027-01-01",
  "nextPaymentDate": "2027-01-07",
  "trialEndDate": null
}
```

Response adds server-generated 32-character hex `id` and `agentAuthorized:false`. The latter is read-only; send neither field in the input. `serviceId` may be null, is a curated frontend asset key only, and may not be an external image URL. PATCH is an entire replacement, so the client should submit existing start/date fields unless changing them.

Amounts are integer minor units, 0–999,999,999 inclusive. ISO 4217 codes: SAR USD EUR GBP AED QAR CAD AUD CHF INR CNY EGP (2 decimals), KWD BHD OMR JOD (3), JPY (0). Different currencies must never be combined into one total without explicit rate conversion. The API does not compute a combined total. Allowed recurrence is daily, weekly, monthly, yearly. Dates are ISO calendar dates; default start date is today in Riyadh (UTC+3), start must not follow next payment date, trial end must match next payment if specified. The date is user-entered schedule metadata; no automatic charge or cancellation.

Each owner is limited to 250 records. Data lives in two additive tables with ownership foreign keys and cascade deletion, `repay_wallet_subscriptions` and `repay_wallet_subscription_search_budget`, qualified by the configured database schema. PostgreSQL create quota and deletion-marker mutation guards are transactionally serialized per account; SQLite is test-only. If the runtime login cannot create new tables/indexes, execute the additive schema setup with the migration/owner role before boot. Verify both fresh and existing DB startup.

## Optional discovery provider

Default: off. Only after verifying processing/data-residency, privacy terms and setting a suitable account-level provider quota, configure `RePay__WalletSubscriptionSearchEnabled=true` and `RePay__WalletSubscriptionSearchApiKey` in the server secret environment; no browser or source key. The existing RePayControl search may use Firecrawl but its credentials are not automatically shared with the wallet gateway. This client uses the documented v2 search endpoint (https://docs.firecrawl.dev/features/search); no arbitrary fetches, remote images, website scraping, LLM prompt, personal/financial metadata or merchant login. The user explicitly searches a company name; no URLs, emails or long number sequences. Search sends only this validated name plus a fixed official-service search suffix, limit 5; the provider can be unavailable, slow, rate-limited or give irrelevant results. The UI should label results as unverified discovery suggestions, never verified companies or payment authorization. Server enforces HTTPS source-host format, strips path/query/fragments, rejects internal/IP-like domains and markup, deduplicates, and makes no network request to returned domains. Do not automatically load any image or navigate to these locations. Limit 8 requests/IP/minute and 20 provider calls per account/day; provider is subject to its own limits. Credential, query and responses are not logged by this client. Do not send real subscription details in the query.

## Future external agent grant

No third-party agent OAuth/MCP has been enabled by this patch. Before adding an MCP tool, implement issuer-validated short-lived, audience-bound OAuth 2.1 access tokens with user-specific grants and explicit `subscriptions:read` / `subscriptions:write` scopes. Grant must be issued by RePay only after user-visible consent, revocable, bounded to a specific client and account and checked at each tool invocation. Never accept owner ID or agent grant from request JSON, or pass wallet session tokens/provider keys to the model. Limit write to subscription tracking metadata, require idempotency and maintain an audit trail of agent identity, grants/revocations and changes. Payment/merchant cancellation remains separate and requires its own scoped approval and a verified provider. Current `agentAuthorized:false` does not claim that any external agent is linked.
