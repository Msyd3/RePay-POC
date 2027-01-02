# Agent checkout context — isolated delivery pilot

Goal: a shopper does not repeat delivery data or open a remote merchant browser. The agent sends the approved shopping context through a private authenticated integration; RePay prepares the order, independently verifies the total and obtains the wallet user's approval before submission.

## Current implementation (test only)

- HTTP `POST /api/agent/payments`, existing direct-resource OAuth access, verified agent.
- `delivery` is strictly parsed; requires the agent to confirm that the user authorized this merchant disclosure. This assertion is a pilot input, not proof of consent for production.
- Allowed fields: fullName, email, phone (international format), street, city, postalCode, country (two uppercase characters), consentToShareWithMerchant.
- Optional productUrl, quantity (1–10) and variant are accepted on the delivery pilot; checkoutUrl also supported. Only known loopback fixture routes and the fixed synthetic identity are accepted. No real contact data or live URL.
- The dedicated fixture adapter selects the product, quantity and variant, posts the synthetic delivery data, discards the input and checks the final checkout total before an approval is created.
- No persisted/reused merchant cookies, customer browser streaming or OTP intake for this path. Payment still requires existing owner-bound approval. A changed amount requires the newly quoted amount, and the amount must still match at submission.
- If a bank challenge unexpectedly appears in this pilot, outcome is unknown and no auto-retry or OTP relay is performed.

## Required before production

1. Add an explicit, reviewed merchant checkout API/adapter and securely bind the order and recipient to authenticated user consent. Support item arrays, full shipping options and merchant-specific address fields with validation. No generic autofill of private or card data into arbitrary websites.
2. Use a user-authorized, short-lived delivery context from secure agent integration (not an MCP conversation/tool argument). Verify actual consent and merchant destination; enforce no logging/recording, minimize and expire data. Merchant retains order information according to its policy.
3. Use payment-provider tokenization and verified EMV 3-D Secure issuer/ACS challenge via official hosted page or certified SDK. Cardholder interacts directly with issuer; RePay receives status, never the OTP, bank password or challenge response input. Do not relay OTP through RePay/MCP. Merchant login or anti-bot challenges also cannot be bypassed.
4. Test exact final quote, changed amount, denial, cancellation, expired session, duplicate requests/idempotency and uncertain outcome. Require successful integration and security checks before enabling on Tarout.
5. Do not change existing production settings or deploy this draft. Existing routes are unchanged when no delivery context is supplied.

Reference: https://www.emvco.com/dynamic/emv-3-d-secure-whitepaper-v2/challenge-flow/technical-features/

## Verified direct checkout candidate (not activated)

- The direct API also accepts a product URL without private delivery data. A transferable checkout that already contains the cart and shipping is preferred. Generic live reconstruction is deliberately limited to an unambiguous single item; a selected variant or multiple units must be carried by a verified prepared checkout. Live pages are never handed to the user as a streamed remote browser.
- No merchant-specific API is required just to prepare a compatible, authorized **merchant-hosted** checkout. This does not authorize all websites, imply network or PCI approval, or permit autofill to unreviewed sites.
- Empty `WalletPaymentCheckoutHosts` disables live checkout. A reviewed, exact HTTPS merchant origin and an actual same-origin POST payment form are required; cookies and checkout tokens are not exported into the merchant-session database. Price must exactly match the approved quote at execution. Private-network egress controls and a security/PCI review are required before production. Cross-origin PSP frames and shops requiring another login or delivery data are not supported by this generic path.
- The browser launcher allows only a reviewed exact `WalletBankChallengeHosts` destination, strict understood 3DS challenge-request fields and owner-authenticated, expiring, single-use browser grants. No verification code is accepted by the production challenge endpoint; isolated loopback regression fixtures retain their fake inputs. The agent gets a wallet verification page, not a bank launch token. The wallet button must call the authenticated POST bank-launch endpoint. Neither this validation nor the isolated test proves real merchant/issuer challenge continuity.
- A generic thank-you page does **not** prove capture. Only a structured paid merchant receipt with a matching amount/currency/order identifier is considered success by this candidate; other outcomes after submit remain unknown and must not be retried. A merchant-specific response may still require an approved receipt parser or payment-provider integration. No live order or payment has been performed.
- Live contact/delivery input remains disabled. Use a prepared checkout with consented delivery data already present until verified user authorization and an approved private delivery transport are integrated. This is separate from whether a merchant API is required.
- Do not deploy on the running Tarout service until opt-in exact verified hosts, egress isolation, issuer/browser continuity and supervised real-world acceptance are verified. Do not silently open the live allowlist.
