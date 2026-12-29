# RePay Wallet — unified POC module
Arabic-first 14 Figma views (pages and dialogs), responsive English and Arabic. Served by the POC Docker container under /wallet-static and the wallet.repay.sa root; /wallet is a public preview on the gateway host. The gateway's ordinary root stays a health check.
One canonical user ID in the existing Tarout PostgreSQL database. The wallet uses short-lived WhatsApp verification challenges, a host-only HTTP-only cookie, hashed server-side sessions, server-side CSRF checks and account-bound reads. Enable WalletAuthEnabled only after validating the custom domain, PostgreSQL, delivery and the security tests. New signups still start on WhatsApp; email verification and deletion are not implemented.

Legacy /summary links redirect to the new approval screen. Transfer reviews are authorized against the same sender identity; only a simulated acknowledgement is available, never a real transfer. The old interface source is removed from the active module and remains recoverable in Git history.

## Device card vault
The on-device vault is gated by `RePay__WalletCardVaultEnabled` and stays off in production by default. When enabled on the first-party wallet host, the customer can save a real card (number, expiry, cardholder name) encrypted in the browser. The PAN never goes to RePay servers. CVV is never stored; the customer types it at fill time.

Unlock uses a local PIN that wraps a WebCrypto AES-GCM key. That is the simplest on-device secret that does not send a key to the server and does not require passkeys. Approval before fill is a single **موافقة / Approve** button.

Fill happens locally:
- Wallet checkout: `/vault-checkout`
- Merchant sites: Chromium extension in `Wallet/Extension`

Owner trigger:

```js
await RePayVault.approveAndFill({ vault, pin, cardId, cvv, document, approved: true });
```

The GitHub Pages split origin must not collect card data. Isolated synthetic vault fixtures remain in [Vault](Vault/README.md) and are a separate sandbox.

Before real customer cards in production: security review, PCI DSS scope assessment for device-side storage, key-management review, and confirmation that logs/analytics never receive PAN/CVV.
