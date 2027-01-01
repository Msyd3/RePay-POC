# Wallet card vault and MCP pay

Cards are stored encrypted in the existing Tarout PostgreSQL database used by this repo. Each card gets its own data key. That data key is wrapped with `RePay__WalletCardVaultKey` from secret storage. The wrapping key is never stored in the database or in appsettings. CVV is never stored. It may be sent once on approval, kept in memory for that fill, then cleared. PAN and CVV are never written to logs, MCP responses, or approval responses.

## Flags

Keep these off in production until review:

- `RePay__WalletCardVaultEnabled=false`
- `RePay__WalletMcpEnabled=false`
- `RePay__WalletCardVaultKey` = base64 of 32 random bytes, secret only
- `RePay__WalletWebAuthnRpId` default `wallet.repay.sa`
- `RePay__WalletWebAuthnOrigins` default `https://wallet.repay.sa`
- `RePay__WalletApprovalWebAuthnRequired` default `true`
- `RePay__WalletMcpSandboxToken` = agent bearer token, secret only
- `RePay__WalletOAuthIssuer` default `https://repay-whatsapp-gateway-xtnyng.tarout.app`

Wallet auth and a durable database are required.

## Add card

`POST /api/wallet/vault/cards`

Auth: wallet session cookie on the wallet host, or split-frontend `Authorization: Bearer <session>` plus `Origin: https://wallet.repay.sa` and `X-CSRF-Token`.

```json
{ "cardholderName": "Test User", "number": "4000000000000002", "expiry": "12/30" }
```

`expiryMonth` + `expiryYear` are also accepted. Do not send `cvv`.

If that card number is already saved, by this account or any other, the response is `409 {"error":"card_already_registered"}`. The response does not say which account holds it. Deleting the card frees the number.

Response:

```json
{ "id": "…32 hex…", "brand": "Visa", "last4": "0002", "expiryMonth": 12, "expiryYear": 2030, "agentEnabled": false }
```

`brand` is one of `mada`, `Visa`, `Mastercard`, `Amex`, or `Card`. mada is detected from the published BIN list before Visa or Mastercard, because mada cards are co-badged.

`GET /api/wallet/vault/cards` returns `{ "cards": [ masked cards ] }`. Each card includes `agentEnabled`. New cards start with `agentEnabled: false`.

`PATCH /api/wallet/vault/cards/{id}` with `{ "agentEnabled": true }` or `{ "agentEnabled": false }` uses the same session, Origin, and CSRF rules as add-card. Success returns the masked card. A missing card, or a card that belongs to another account, is `404`. Missing CSRF is `403`. A body without a boolean `agentEnabled` is `400 {"error":"invalid_agent_enabled"}`.
`GET /api/wallet/vault/status` returns `{ "enabled", "storesCvv": false, "mcp" }`.

## Delete card

`DELETE /api/wallet/vault/cards/{id}`

Same auth as add-card. Success is `204`. A missing card, or a card that belongs to another account, is `404`. Missing CSRF is `403`.

`GET /api/wallet/payments?limit=&cursor=` and `GET /api/wallet/payments/{id}` return the signed-in owner's agent payments, newest first. Another account receives `404` for a payment id. The response includes status, failure reason and labels, agent name, verified flag, agent key, merchant, amount, card brand and last4, and `approvalUrl` while the payment is still `pending` or `needs_cvv`. It never includes PAN or expiry.

Delete removes the encrypted card row and its wrapped data key. Pending payments and approvals that reference that card are marked denied, so they cannot be approved or filled. `list_saved_cards` no longer returns the card.

## MCP OAuth

Consumer agents connect with OAuth 2.1 and PKCE. The issuer is `RePay__WalletOAuthIssuer`. The MCP resource is `{issuer}/mcp`.

- `GET /.well-known/oauth-protected-resource` and `GET /.well-known/oauth-protected-resource/mcp`
- `GET /.well-known/oauth-authorization-server`
- `POST /oauth/register`, `GET /oauth/authorize`, `POST /oauth/token`, `POST /oauth/revoke`
- Wallet consent: `GET /api/wallet/oauth/requests/{requestId}` returns `clientName`, `registeredName`, `verified`, `agentKey`, `clientUri`, `logoUri`, `redirectHost`, `scopes`, and `expiresAt`. `POST /api/wallet/oauth/requests/{requestId}/decision` with `{ "decision": "allow"|"deny" }` returns `{ "redirectUrl" }`.
- `GET /api/wallet/agents/connections` returns `{ id, clientName, registeredName, verified, agentKey, createdAt, lastUsedAt }`. `DELETE /api/wallet/agents/connections/{id}` revokes one connection.
- Agent identity is derived from the registered HTTPS redirect hosts, not from `client_name`. Known hosts: `chatgpt.com` and `chat.openai.com` (`chatgpt`), `claude.ai` and `claude.com` (`claude`), `grok.com` and `x.ai` (`grok`), `gemini.google.com` and `oauth-redirect.googleusercontent.com` plus the sandbox and test Google redirect hosts (`gemini`), and `cursor.com` (`cursor`, including Grok Bot). A verified client is shown under that agent's name. Any other client is `verified: false`, `agentKey: null`, and `clientName` is `Unverified: ` plus the registered name.

`POST /mcp` accepts `Authorization: Bearer <oauth access token>` alone. The legacy sandbox token plus `X-RePay-Agent-Grant` still works. A 401 includes `WWW-Authenticate: Bearer resource_metadata="{issuer}/.well-known/oauth-protected-resource"`.

## Merchant handoff

RePay does not store delivery addresses. `DELETE /api/wallet/merchant-sessions/{host}` clears the encrypted store cookies saved for that owner and merchant. Those cookies let the next purchase reuse the address already saved in the customer's store account.

When a store asks the customer to sign in, create an account, finish a captcha, or enter checkout contact and shipping details that are not already filled, payment status is `needs_customer_action` and `actionUrl` is `https://wallet.repay.sa/handoff/{id}/`. The reason is `merchant_login_required`, `merchant_signup_required`, `merchant_verification_required`, or `merchant_details_required`.

- `GET /api/wallet/handoff/{id}` returns status, reason, merchantHost, expiresAt, and viewport.
- `GET /api/wallet/handoff/{id}/events` is an SSE stream of `{ type: "frame", mime, data }` or `{ type: "paused", reason: "card_entry" }`.
- `GET /api/wallet/handoff/{id}/stream` is a WebSocket with the same frames. The wallet sends `{ type: "tap", x, y }`, `{ type: "scroll", deltaY }`, or `{ type: "text", text }`.
- `POST /api/wallet/handoff/{id}/input` accepts the same input object and needs CSRF.
- `POST /api/wallet/handoff/{id}/complete` resumes checkout in the same browser session. Success returns `{ status: "pending", approvalUrl, amountMinor, newAmountMinor }` and starts a fresh 5-minute approval quote for the final checkout total.

Handoff requires the owner session. Another account gets `404`. Navigation stays on the merchant host. Card fields are not shown.

Product search uses `RePay__WalletProductSearchProvider=brave` and `RePay__WalletProductSearchApiKey` when a search API is configured. Otherwise it reads `RePay__WalletProductSearchStores`, a comma-separated list of store origins. Payment fill refuses a checkout total above the approved amount.

## MCP

`POST /mcp` JSON-RPC 2.0.

Headers:

- `Authorization: Bearer <WalletMcpSandboxToken>`
- `X-RePay-Agent-Grant: <grant from POST /api/wallet/vault/agent-grant>`

Tools:

1. `list_saved_cards` returns enabled cards as `{ id, brand, last4 }`. `addCardUrl` is included only when the customer has no saved cards. If cards exist but none are enabled, the result is `agent_purchase_disabled` with `cardsUrl` only.
2. `repay_pay` fails with `agent_purchase_disabled` when the chosen card is not agent-enabled, or when no saved card is agent-enabled. The error tells the agent the customer must enable `الشراء عبر الوكيل` on the card in the wallet and includes `cardsUrl`.
3. `repay_pay` `{ amountMinor, currency, checkoutUrl?, productUrl?, quantity?, variant?, notes?, merchantHost?, cardId?, productName? }` → `{ requestId, status: "pending", approvalUrl, approvalId, brand, last4, amountMinor, currency, merchantName, productName, reason, newAmountMinor? }`. Pass `checkoutUrl` when it carries the cart; otherwise pass `productUrl` so RePay builds the cart. `productName` is optional, at most 200 characters, and shown on the approval page. For an OAuth connection, `agentName` is the verified agent name, or `Unverified: ` plus the registered name. The legacy sandbox grant still uses the MCP client name or the grant label.
4. `get_payment_status` `{ requestId }` → same shape plus `paymentReference` after fill. `reason` is stored on the payment and is one of `customer_denied`, `card_removed`, `expired`, `checkout_form_not_found`, `bank_declined`, or `fill_error` when the payment did not complete. A repeated approval decision for the same quote returns the current status and does not fill the checkout again. If the bank asks for a challenge, `status` is `needs_customer_action`, `actionUrl` is the one-time bank launcher, `fallbackUrl` is `https://wallet.repay.sa/approval/{id}/verify/`, and `customerInstruction` says: send actionUrl to the customer in the chat so they can complete their bank's verification. After `repay_pay`, keep polling this status.

Chat hosts that support MCP Apps or the OpenAI Apps SDK receive HTML widgets from `resources/list` and `resources/read`. Tools declare `_meta.ui.resourceUri` and `_meta["openai/outputTemplate"]`. The confirm card opens `approvalUrl` on `wallet.repay.sa`. Approval and Face ID stay on that page. Plain clients still receive the JSON text fallback.

The agent never receives PAN, CVV, or challenge codes. Card data in tool arguments is rejected.

## Approval hook

Existing page: `/approval/{id}` (`/summary?id=` redirects there).

- `GET /api/wallet/approvals/{id}` returns merchant, amount, currency, quoteVersion, status, `cardId`, brand, last4, optional `requiresCvv`, `agentName` (string|null), `productName` (string|null), `passkeyRegistered` (bool), and when a challenge is waiting `actionUrl` plus `fallbackUrl`.
- `GET /api/wallet/passkeys` returns the signed-in owner's passkeys, newest first: `[{ "id", "createdAt", "lastUsedAt", "label" }]`. `id` is the WebAuthn credential id. `lastUsedAt` is null until the passkey approves a payment. `label` is a known authenticator name such as `iPhone` when the stored AAGUID is recognized, otherwise null. Session auth only; CSRF is not required.
- `DELETE /api/wallet/passkeys/{id}` requires the wallet session, `Origin`, and `X-CSRF-Token`. Success is `204`. Another owner's id, or an unknown id, returns `404`. While `RePay__WalletApprovalWebAuthnRequired` is true, deleting the owner's last passkey returns `409 {"error":"last_passkey"}`. A replacement registration may remove older credentials in the same verify call because the new passkey is stored first.
- `POST /api/wallet/passkeys/register/options` returns PublicKeyCredentialCreationOptions. `user.name` is the owner's phone, or the verified email when no phone is stored. `user.displayName` is `RePay`. `authenticatorSelection.residentKey` is `preferred` and `userVerification` is `required`. When `replaceExisting` is false, existing credentials are excluded. When `replaceExisting=true`, `excludeCredentials` is empty so the same device can create a new passkey. The challenge is single-use and expires in 5 minutes. Optional `replaceExisting=true` as a query flag or JSON body field is stored on that challenge.
- `POST /api/wallet/passkeys/register/verify` with `{ credential }` returns `{ ok: true }` and records `passkey.registered`. When the matching options call, or this verify call, set `replaceExisting=true`, the new credential is stored and then the owner's other credentials are deleted: credentials with the same non-zero AAGUID if that platform is known, or every other credential if the new AAGUID is missing or all zeros. Each removal records `passkey.deleted`. `DELETE /api/wallet/passkeys/{id}` also records `passkey.deleted`.
- `POST /api/wallet/approvals/{id}/assertion-options` with optional `{ "cardId": "…" }` returns PublicKeyCredentialRequestOptions. `allowCredentials` is the user's credentials and `userVerification` is `required`. The challenge is bound to the approval id, quoteVersion, and card id, single-use, and expires in 5 minutes. If `cardId` is omitted, the challenge is bound to the payment's current card. A card that is not the signed-in user's saved vault card returns `400 {"error":"card_not_allowed"}`.
- `GET /api/wallet/approvals/{id}` also returns `agentEnabled` for the payment's current card. Approval can use only a card with `agentEnabled: true`. A disabled card returns `400 {"error":"card_not_allowed"}`.
- `POST /api/wallet/approvals/{id}/decision` with `{ merchantId, amountMinor, currency, quoteVersion, decision: "approve"|"deny", cvv?, webauthn?, cardId? }`. Approving a `pending` or `needs_cvv` payment requires `cvv`: 3 digits, or 4 digits when the chosen card brand is Amex. A missing or invalid CVV returns `400 {"status":"invalid_cvv"}`. The CVV is used only for that fill and is never stored or returned. When `decision` is `approve` and `RePay__WalletApprovalWebAuthnRequired` is true (the default), `webauthn` must be the assertion response. Missing assertion returns `400 {"error":"webauthn_required"}`. A bad, expired, or reused assertion, or a `cardId` that does not match the bound assertion, returns `400 {"error":"webauthn_invalid"}`. Optional `cardId` must be the same card bound by assertion-options and must belong to the same wallet user; otherwise `400 {"error":"card_not_allowed"}`. If `cardId` is omitted, the payment keeps its current card. If it is present and valid, autofill uses that card and the stored payment brand and last4 update. Deny does not require `webauthn`.
- WebAuthn RP ID defaults to `wallet.repay.sa` (`RePay__WalletWebAuthnRpId`). RP name is `RePay`. Allowed origins default to `https://wallet.repay.sa` (`RePay__WalletWebAuthnOrigins`, comma-separated).

On approve the vault decrypts the card, fills the merchant checkout URL, submits, and returns only status and a payment reference. The filler submits only when one payment form, or a payment iframe, has a visible card-number field and expiry. Otherwise the payment fails with `checkout_form_not_found` and nothing is clicked. `filled` requires an order-received or thank-you URL path, a confirmation element, or a gateway JSON status. The approval is bound to merchant + amount and expires in 5 minutes.

## Bank challenge

If checkout submit lands on 3DS, ACS, OTP, or another verification step, the filler keeps that browser session for 5 minutes and sets status `needs_customer_action`.

- `actionUrl` is `GET /api/wallet/approvals/{id}/bank-challenge?token=…`. The token is unguessable, single-use, bound to that approval, and expires in about 5 minutes. The customer can open it from chat without a wallet cookie. A GET challenge redirects to the bank. A POST challenge returns an auto-submitting form with the ACS fields. The launcher never includes PAN or CVV.
- While waiting, RePay watches the headless session. If the merchant page moves past the challenge, or a success or failure appears, the payment becomes `filled` or `failed`.
- `fallbackUrl` is `/approval/{id}/verify/`. Use it when the challenge cannot be launched externally, or when the bank page rejects a challenge bound to the headless session.
- `GET /api/wallet/approvals/{id}/challenge` returns `{ type, prompt, fields, screenshotDataUrl? }` with no card data.
- `POST /api/wallet/approvals/{id}/challenge` with `{ code }` or `{ fields }` types the value into the live challenge and continues. Same session, ownership, and CSRF rules as the decision endpoint. The submit is single-use. Success returns payment status only.
- If the session expires, the payment becomes `failed` and the browser is closed.

The verify page is `/approval/{id}/verify/`.

## Checkout fill today

The repo had no payment filler. `Legacy/SafeBrowserAgent` only prepares checkout and stops before payment. This PR adds `ICheckoutFiller`:

1. Headless Chrome fills common card fields and submits.
2. If Chrome is unavailable, an HTML form filler posts the same fields.

Works today for checkout pages with standard card inputs. Per-merchant work is still needed for iframes, 3-D Secure, hosted payment fields, and custom widgets. CVV is not stored, so merchants that require CVV at charge time need a later transient-CVV step.

## RePay-Wallet wiring

The separate frontend is not edited here. Its existing screens need:

1. Add card: when vault status `enabled` is true, collect name, number, expiry on the existing add-card screen and `POST /api/wallet/vault/cards`. Do not send CVV. Show returned `brand`/`last4`.
2. Cards list: `GET /api/wallet/vault/cards`. Delete control: `DELETE /api/wallet/vault/cards/{id}` with the same session, Origin, and CSRF as add-card. Success is `204`. Passkeys: `GET /api/wallet/passkeys` and `DELETE /api/wallet/passkeys/{id}`. To replace a device passkey, call register options with `replaceExisting=true`, then verify.
3. Approval page `/approval/{id}`: `GET /api/wallet/approvals/{id}`, then Approve/Deny `POST /api/wallet/approvals/{id}/decision` with the quote fields above. Show `agentName`, `merchantName`, and `productName`. If `passkeyRegistered` is false, register a passkey first. Before Approve, call assertion-options and send the assertion as `webauthn`. Send optional `cvv` only on approve. If status is `needs_cvv`, ask for CVV and approve again with a fresh assertion. If status is `needs_customer_action`, the agent sends `actionUrl` to the customer in chat. The customer opens that link and finishes on the bank page. Use `fallbackUrl` only if the bank launcher cannot be used.
4. Allow those routes in the frontend API client. Split frontend must send Bearer session, Origin, and CSRF.
5. Agent grant, if the wallet UI starts an agent session: `POST /api/wallet/vault/agent-grant`.
