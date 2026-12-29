# Wallet card vault and MCP pay

Cards are stored encrypted in the existing Tarout PostgreSQL database used by this repo. Each card gets its own data key. That data key is wrapped with `RePay__WalletCardVaultKey` from secret storage. The wrapping key is never stored in the database or in appsettings. CVV is never accepted or stored. PAN is never written to logs, MCP responses, or approval responses.

## Flags

Keep these off in production until review:

- `RePay__WalletCardVaultEnabled=false`
- `RePay__WalletMcpEnabled=false`
- `RePay__WalletCardVaultKey` = base64 of 32 random bytes, secret only
- `RePay__WalletMcpSandboxToken` = agent bearer token, secret only

Wallet auth and a durable database are required.

## Add card

`POST /api/wallet/vault/cards`

Auth: wallet session cookie on the wallet host, or split-frontend `Authorization: Bearer <session>` plus `Origin: https://wallet.repay.sa` and `X-CSRF-Token`.

```json
{ "cardholderName": "Test User", "number": "4000000000000002", "expiry": "12/30" }
```

`expiryMonth` + `expiryYear` are also accepted. Do not send `cvv`.

Response:

```json
{ "id": "…32 hex…", "brand": "Visa", "last4": "0002", "expiryMonth": 12, "expiryYear": 2030 }
```

`GET /api/wallet/vault/cards` returns `{ "cards": [ masked cards ] }`.
`GET /api/wallet/vault/status` returns `{ "enabled", "storesCvv": false, "mcp" }`.

## Delete card

`DELETE /api/wallet/vault/cards/{id}`

Same auth as add-card. Success is `204`. A missing card, or a card that belongs to another account, is `404`. Missing CSRF is `403`.

Delete removes the encrypted card row and its wrapped data key. Pending payments and approvals that reference that card are marked denied, so they cannot be approved or filled. `list_saved_cards` no longer returns the card.

## MCP

`POST /mcp` JSON-RPC 2.0.

Headers:

- `Authorization: Bearer <WalletMcpSandboxToken>`
- `X-RePay-Agent-Grant: <grant from POST /api/wallet/vault/agent-grant>`

Tools:

1. `list_saved_cards` → `{ cards: [{ id, brand, last4, expiry }] }`
2. `repay_pay` `{ merchantHost, checkoutUrl, amountMinor, currency, cardId?, merchantId?, merchantName? }` → `{ requestId, status: "pending", approvalUrl, approvalId, brand, last4, amountMinor, currency, merchantName }`
3. `get_payment_status` `{ requestId }` → same shape plus `paymentReference` after fill

The agent never receives PAN or CVV. Card data in tool arguments is rejected.

## Approval hook

Existing page: `/approval/{id}` (`/summary?id=` redirects there).

- `GET /api/wallet/approvals/{id}` returns merchant, amount, currency, quoteVersion, status, brand, last4.
- `POST /api/wallet/approvals/{id}/decision` with `{ merchantId, amountMinor, currency, quoteVersion, decision: "approve"|"deny" }`.

On approve the vault decrypts the card, fills the merchant checkout URL, submits, and returns only status and a payment reference. The approval is single-use, bound to merchant + amount, and expires in 5 minutes.

## Checkout fill today

The repo had no payment filler. `Legacy/SafeBrowserAgent` only prepares checkout and stops before payment. This PR adds `ICheckoutFiller`:

1. Headless Chrome fills common card fields and submits.
2. If Chrome is unavailable, an HTML form filler posts the same fields.

Works today for checkout pages with standard card inputs. Per-merchant work is still needed for iframes, 3-D Secure, hosted payment fields, and custom widgets. CVV is not stored, so merchants that require CVV at charge time need a later transient-CVV step.

## RePay-Wallet wiring

The separate frontend is not edited here. Its existing screens need:

1. Add card: when vault status `enabled` is true, collect name, number, expiry on the existing add-card screen and `POST /api/wallet/vault/cards`. Do not send CVV. Show returned `brand`/`last4`.
2. Cards list: `GET /api/wallet/vault/cards`. Delete control: `DELETE /api/wallet/vault/cards/{id}` with the same session, Origin, and CSRF as add-card. Success is `204`.
3. Approval page `/approval/{id}`: `GET /api/wallet/approvals/{id}`, then Approve/Deny `POST /api/wallet/approvals/{id}/decision` with the quote fields above.
4. Allow those routes in the frontend API client. Split frontend must send Bearer session, Origin, and CSRF.
5. Agent grant, if the wallet UI starts an agent session: `POST /api/wallet/vault/agent-grant`.
