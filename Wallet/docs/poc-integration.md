# Wallet integration with RePay-POC

Arabic-first wallet with responsive English/Arabic views. The wallet should live as its own module in RePay-POC, served on wallet.repay.sa with same-origin authentication and one authoritative customer ID shared by the conversation application and the OS. The existing GitHub Pages deployment remains transitional until a verified backend and custom domain cutover are ready. Preserve /summary/?id=... and the root legacy id redirect.

## Trust boundaries
- Profile is resolved exclusively from an authenticated session on the backend; never accept user IDs directly from the client for authorization. Resolve verified phone to existing RePay customer ID instead of creating another account.
- Wallet and Agent/MCP share opaque IDs and minimal operation metadata, not card data. MCP may initiate an intent, read its status, and request a user approval URL. No PAN, CVV, OTP or vault decrypt operation is exposed as a tool.
- RePay-operated vault is a separate security boundary, with encrypted PAN, expiry/name where necessary, envelope keys in separately controlled KMS/HSM, user-bound operations, retention/deletion, redacted logs, and independent audit before any production card collection. Never store CVV for future use. Bank verification happens on the bank/merchant's secure page.
- An isolated checkout worker may autofill only a verified merchant checkout, after a server-bound approval for the merchant, exact total, currency and a one-time transaction. No credential returned to the model or browser agent; do not expose arbitrary origin autofill. Refuse when the checkout changes or approval expires. Keep real payment disabled until verified and tested.
- Build and profile screens are preview-only wherever the authentication and vault endpoints are not connected. Do not infer payment success from a query parameter. Legacy transfer pilot behavior is separate.

## Migration gate
1. Implement a real authenticated wallet session and profile API in POC on a shared user ID.
2. Add isolated vault and checkout services with test cards only and enforce single-use approval/idempotency.
3. Validate access control, expiry, amount/merchant binding and no payment-data leakage; obtain the relevant security/compliance review.
4. Host the wallet frontend at wallet.repay.sa on the backend and switch DNS only after verifying the old summary links and new routes; retire the old static repository after verifying production.
