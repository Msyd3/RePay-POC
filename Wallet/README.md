# RePay Wallet — unified POC module
Arabic-first 14 Figma views (pages and dialogs), responsive English and Arabic. Served by the POC Docker container under /wallet-static and the wallet.repay.sa root; /wallet is a public preview on the gateway host. The gateway's ordinary root stays a health check.
One canonical user ID in the existing Tarout PostgreSQL database. The wallet uses short-lived WhatsApp verification challenges, a host-only HTTP-only cookie, hashed server-side sessions, server-side CSRF checks and account-bound reads. Enable WalletAuthEnabled only after validating the custom domain, PostgreSQL, delivery and the security tests. New signups still start on WhatsApp; email verification and deletion are not implemented.

Legacy /summary links redirect to the new approval screen. Transfer reviews are authorized against the same sender identity; only a simulated acknowledgement is available, never a real transfer. The old interface source is removed from the active module and remains recoverable in Git history.

## Card vault and MCP pay
The vault is gated by `RePay__WalletCardVaultEnabled` and `RePay__WalletMcpEnabled`, both off in production by default. Cards are envelope-encrypted in the existing Tarout database. CVV is never stored. After the customer accepts on `/approval/{id}`, the server fills the merchant checkout. See [docs/wallet-card-vault.md](../docs/wallet-card-vault.md).

Isolated synthetic vault fixtures remain in [Vault](Vault/README.md) and are a separate sandbox.
