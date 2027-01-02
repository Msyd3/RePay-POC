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
