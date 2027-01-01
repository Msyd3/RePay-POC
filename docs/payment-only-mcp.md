# RePay payment MCP

RePay pays from the customer's vault. The host agent searches and selects the product. The MCP exposes `repay_pay`, `get_payment_status`, and optional `list_saved_cards`. Product search is not exposed.

## Payment request

`repay_pay` requires `amountMinor` (the agent's SAR estimate in halalas) and `currency` (`SAR`). Pass `checkoutUrl` when that URL already carries the cart, for example a Shopify checkout. If the store keeps the cart in the browser session, as many Salla and Zid stores do, pass `productUrl` with optional `quantity`, `variant`, and `notes`. RePay then builds the cart with the Salla, Zid, Shopify, WooCommerce, or generic adapter. When both URLs are given, `checkoutUrl` is used only if it loads a non-empty checkout with payment fields; otherwise RePay falls back to `productUrl`.

`productName` provides optional context. The verified host is the merchant identity shown for live approvals. No passwords, OTP, personal delivery data, or card data enter MCP. RePay does not store delivery addresses. When the store needs login, sign-up, verification, or checkout details, status is `needs_customer_action` and `actionUrl` is `https://wallet.repay.sa/handoff/{id}/`.

The customer approves the final checkout total, including shipping. Approval shows that amount. If it differs from the agent's `amountMinor`, status includes `newAmountMinor`. After handoff completes, RePay issues a fresh 5-minute approval quote for that final total. Card fill refuses a page total above the approved amount. There is no overage above the approved total.

## Activation boundaries

- Any public merchant checkout can be paid. The checkout or product URL must be HTTPS, except loopback HTTP in tests. The filled page host must match the merchant host. `RePay__WalletPaymentCheckoutHosts` is optional: empty or unset allows every public HTTPS merchant. A non-empty list still restricts payment to those exact hosts. No new environment variable is required.
- Face ID/passkey approval and CVV at approval stay mandatory. The agent never receives card data.
- Cross-origin payment iframes need a transferable checkout or the product-URL cart flow. RePay must not receive login or checkout session cookies from the agent.
- `sandbox_auto` remains a legacy test selector for only the isolated loopback fixture. A separate direct loopback fixture exists solely for CVV/bank/approval regressions. Neither can activate with a durable production configuration.
