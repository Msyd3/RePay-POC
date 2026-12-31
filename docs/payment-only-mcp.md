# RePay payment-only MCP

RePay is the payment layer, not a shopping agent or a cart builder. The host agent is responsible for product discovery, merchant login, basket, shipping/delivery, and obtaining a transferable **merchant-authorized checkout**. The MCP exposes `repay_pay`, `get_payment_status`, and optional `list_saved_cards`; search and automatic cart creation are not exposed.

## Payment request

`repay_pay` requires `checkoutUrl`, `amountMinor` (exact final SAR amount including tax/delivery) and `currency` (`SAR`). `productName` provides optional context; the verified host is the merchant identity shown for live approvals. No passwords, OTP, personal delivery data or card data enter MCP. The merchant or the host agent must handle all account details at the merchant origin.

The engine opens the prepared checkout without modifying the cart or filling forms. It verifies the exact checkout total and an accessible payment form before creating approval; a missing transfer, login wall, changed amount, or missing form fails without approval. The existing wallet approval and status flow remain unchanged. A lost checkout fails closed rather than replaying the payment.

## Activation boundaries

- Live destinations require an explicitly vetted exact HTTPS host in `RePay__WalletPaymentCheckoutHosts__0` (additional indexed values as needed). It defaults to empty and is **not enabled by this change**. An allowlist entry is not evidence of PCI compliance or regulatory/merchant approval. Before activation, verify authorized checkout/session contract, managed keys, network egress/private address isolation, actual merchant payment tests, and payment processor agreement. Real transactions are not proven by loopback tests.
- Cross-origin payment iframes or an authenticated cart not transferable to RePay need a dedicated authorized merchant/processor integration. RePay must not receive login or checkout session cookies from the agent. The browser does not import/export cookies across prepared checkouts; direct merchant credentials are not collected.
- `sandbox_auto` remains a legacy test selector for only the isolated loopback fixture. There is no fallback to product-page browsing. A separate direct loopback fixture exists solely for CVV/bank/approval regressions. Neither can activate with a durable production configuration.

The earlier draft Checkout Engine / Noon-specific adapter is not part of this release. Keep it available for future reference rather than merging it into payment-only scope.
