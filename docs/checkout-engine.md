# Checkout Engine: RePay / Noon pilot

The existing MCP `repay_pay` accepts a product URL. Checkout preparation is a separate step from payment approval and submission. Keep the merchant session, detect the required step, and never return a payment approval unless the verified final total is available. An agent with a transferable prepared checkout can be tested on the isolated sandbox route; there is no claim that external agent sessions are universally transferable.

## Noon Saudi storefront pilot

Observed through an anonymous browser on 2026-12-31: product page `Add To Cart` -> locale cart `/saudi-en/cart/` -> cart showed one item (49.50 SAR) -> `Checkout` opened an email/mobile sign-in dialog without changing the URL. No authentication details entered and no order placed. The cart product link preserves SKU and seller-offer query `o` but changes the slug to `product`.

The adapter prepares a single selected offer, follows the locale cart, verifies quantity and SKU/offer of the cart line, detects a visible first-step login dialog, and rechecks the cart after authentication. It does not invent login, collect credentials, bypass verification, choose a different offer, or place an order before user approval. An accessible final payment form and final total after login are **not yet verified** on Noon. Do not represent Noon real payments as supported until verified in an authorized integration and safe environment. Existing gateway and vault configuration are unchanged.

## Acceptance checks

- Local synthetic cart and delayed modal; no payment submitted.
- Product identity, matching seller offer, exact host and correct locale.
- Empty/ambiguous/mismatched cart, wrong quantity, unavailable price or payment form: stop before approval.
- Synthetic transfer/fallback, exact amount, lost session and uncertain submission checks must remain green.
- Real merchant test, authorized sign-in and checkout quote, then payment integration readiness and approval are separate release gates.
