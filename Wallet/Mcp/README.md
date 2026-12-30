# Wallet MCP

When `RePay__WalletMcpEnabled` and `RePay__WalletCardVaultEnabled` are on, `POST /mcp` exposes `list_saved_cards`, `repay_pay`, and `get_payment_status`. Consumer apps can connect with OAuth 2.1; see the MCP OAuth section in [docs/wallet-card-vault.md](../../docs/wallet-card-vault.md). The legacy sandbox token and agent grant still work. `repay_pay` accepts optional `productName`. The approval page shows that name and the MCP client name from `initialize`. Responses contain masked card metadata, approval status, a `reason` when the payment did not complete, a payment reference, and when a bank challenge is waiting `actionUrl` plus `fallbackUrl`. A customer denial is status `denied` with reason `customer_denied`. `list_saved_cards` returns only `id`, `brand`, and `last4`. Chat hosts can render the payment widgets from `resources/list` and `resources/read`. The agent should send `actionUrl` to the customer in the chat so they can complete their bank's verification, then keep polling `get_payment_status`. They never contain PAN, CVV, or challenge codes. See [docs/wallet-card-vault.md](../../docs/wallet-card-vault.md).

The notes below remain the long-term authorization target.
The wallet owns identity, authorization, approval and vault isolation. An MCP connection does not grant access to user data, a browsing session or payment authority.
- Proposed host: mcp.repay.sa (not yet configured).
- Use the supported remote MCP transport with OAuth, per-client consent, resource/audience-bound short-lived access tokens and revocation; no token passthrough or shared wallet session cookie.
- Initially expose only non-sensitive read-only capability discovery and public merchant search where a provider permits it. User-specific tools require explicit narrowly scoped consent and an authenticated account mapping on the server.
- A future approval-request tool can return only an opaque request reference and a first-party wallet approval URL. Amount, merchant and currency must be verified on the server, not accepted from the model as authority.
- Do not export contact data, conversation history, account IDs, bank/card data or approval credentials to external agents. Reject attempts to retrieve, change or bypass approval.
- Payment submission is not an MCP tool until the wallet policy, independent vault, provider idempotency, reconciliation and security review are complete.
No MCP server is started by this change; no DNS or authorization endpoint is active.
