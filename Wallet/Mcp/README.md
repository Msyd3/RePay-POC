# MCP boundary — planned, not exposed
The wallet owns identity, authorization, approval and vault isolation. An MCP connection does not grant access to user data, a browsing session or payment authority.
- Proposed host: mcp.repay.sa (not yet configured).
- Use the supported remote MCP transport with OAuth, per-client consent, resource/audience-bound short-lived access tokens and revocation; no token passthrough or shared wallet session cookie.
- Initially expose only non-sensitive read-only capability discovery and public merchant search where a provider permits it. User-specific tools require explicit narrowly scoped consent and an authenticated account mapping on the server.
- A future approval-request tool can return only an opaque request reference and a first-party wallet approval URL. Amount, merchant and currency must be verified on the server, not accepted from the model as authority.
- Do not export contact data, conversation history, account IDs, bank/card data or approval credentials to external agents. Reject attempts to retrieve, change or bypass approval.
- Payment submission is not an MCP tool until the wallet policy, independent vault, provider idempotency, reconciliation and security review are complete.
No MCP server is started by this change; no DNS or authorization endpoint is active.
