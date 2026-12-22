# RePay Wallet release and security checklist

## Boundaries
One canonical user ID in PostgreSQL, no duplicate account directory. Modules: Application/ and Domain/Conversations (agent workflows); Infrastructure/AI and Infrastructure/WhatsApp (providers/channels); Infrastructure/Persistence (identity and sessions); Wallet/public (approved design); Wallet/Security (routing and response policy); Wallet/Approvals (server-side quote/decision/reservation); Wallet/Vault and Wallet/Mcp (disabled boundaries). Keep the existing admin OS separate and never use its shared POC secret for wallet authorization.

Canonical wallet URLs: /, /login, /otp, /cards, /cards/add, /transactions, /approval/{opaqueId}. /transactions/{opaqueId} reserved for authenticated transaction history, not paid receipts until history exists. Legacy /add-card and /summary?id=... redirect; GitHub Pages hosts the front end; the split identity pilot exchanges authenticated API calls with the verified Tarout host. Legacy summary links require owner authentication. No phone, email, amount, card or OTP in URLs.

## Defaults and controls
- Per-connection IP limits and a durable per-phone quota (5 sends/UTC hour, 15/UTC day), 60-second cooldown, challenge 5-minute TTL, 5 attempts. No trusting arbitrary forwarded headers. At Tarout ingress configure verified trusted proxies and abuse controls; if a proxy hides client IP, the process-local bucket is shared.
- Session cookie host-only, Secure, HttpOnly, Strict SameSite, absolute 8h and idle 30m. Previous sessions without activity records will need sign-in again after upgrade. Every owner lookup is from the authenticated session, not from request payload. Mutations require exact Origin and CSRF.
- Wallet CSP/no-store/anti-framing/referrer/permissions headers on Tarout. GitHub Pages has meta CSP only. The restricted identity pilot uses an explicit 15-minute opaque bearer held only in memory, no cross-site cookies or persistent browser credentials; refreshing or closing the tab may require signing in again. Never expose payment or vault functions to this static origin.
- Account-bound approvals are immutable, short-lived and atomically consumed at most once. Actual provider payment, account deletion, verified email update, card collection, financial transaction history and MCP remain unavailable.
- Legacy masked transfer APIs automatically fail once authenticated wallet is enabled. Explicitly set LegacyTransferPreviewEnabled=false at cutover; old domain links redirect to account-bound reviews.
- Auth/profile/approval audit events record account reference, action and time only. No secrets, OTPs, raw cards, messages or financial credentials in audit. Retention/export and monitoring require an approved operational policy. Existing agent logs and OS access must be reviewed separately.
- App configuration checks durable DB and configured verification delivery before allowing auth to turn on. Real card form must remain read-only.

## Before production (external operator actions; not performed by source changes)
1. Separate Development / Staging / Production credentials and PostgreSQL instances/schemas. Use deploy/*.env.example as templates. Staging uses synthetic identities and Meta sandbox. Never point staging to production or replace existing live schema.
2. Create the staging Tarout deployment and run migration/CI on disposable PostgreSQL. Verify existing canonical user IDs and records are preserved; take verified encrypted backup before first real migration.
3. Daily backup: schedule tools/backup/backup-wallet.sh in a private runner with pg_dump, age public recipient, verified PostgreSQL TLS, least-privilege backup user and private offsite destination. Verify checksum and restore into a separate disposable DB regularly. Keep decryption keys separate, configure retention, failure alerts and record RPO/RTO. Script does not schedule or upload remotely by itself.
4. Preserve wallet.repay.sa on GitHub Pages and its existing DNS records. The restricted pilot uses the existing HTTPS Tarout gateway hostname for API only, exact Origin/Host checks and noncredentialed CORS. Do not collect payment data through this origin. A separate same-site API/BFF and hardened first-party wallet remain required for production financial actions.
5. Verify HTTPS certificates, headers, no cache of wallet API, no cross-user reads, OTP delivery, refusal after expiry, logout and authorization, no legacy bypass, no credentials/PII in logs. Test actual account workflows with approved test identities, not real card information.
6. Configure external health/error/backup alerts and private audit access. Test rollback to the previous compatible artifact; database additions are non-destructive. Rate limits are not a replacement for ingress WAF or multi-instance distributed agent locks.
7. Only then enable WalletAuthEnabled. Keep WalletApprovalReadEnabled false until UI and quote adapters are integrated. Keep actual payments/vault/MCP disabled until security review, applicable payment/compliance requirements, end-to-end provider reconciliation and independent penetration testing.

References:
- https://cheatsheetseries.owasp.org/cheatsheets/Transaction_Authorization_Cheat_Sheet.html
- https://cheatsheetseries.owasp.org/cheatsheets/Session_Management_Cheat_Sheet.html
- https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html
- https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit
- https://www.pcisecuritystandards.org/faqs/1280/

## Identity pilot release (GitHub Pages + Tarout)
Production settings enable the account-bound OTP/profile and demo transfer pilot. Environment overrides may disable it. Set both WalletAuthEnabled and WalletSplitFrontendEnabled false to roll back the identity pilot; legacy masked previews are not restored automatically. No real payment or card entry is available. OTP delivery uses WhatsApp text: a registered customer needs an active service conversation; configure and test an approved authentication template before offering OTP outside its delivery window. CORS allows only the existing configured wallet web origin. The server requires the configured API Host and exact Origin for every split call. Bootstrap tokens cannot access profiles, successful verification rotates tokens, verified bearer expiry is 15 minutes, and logout revokes server-side. Use the same-origin cookie mode on a hardened first-party financial deployment instead.


## Bevatel SMS pilot
Set `RePay__WalletBevatelApiKey` and `RePay__WalletBevatelSenderId` only in the verified Tarout gateway environment. Select `RePay__WalletOtpProvider=bevatel` after credential checks; no Meta fallback. RePay generates and verifies the six-digit OTP. The provider receives only the normalized recipient, approved sender and one fixed Arabic SMS (registration or sign-in, selected by the server from the registered account directory). Transactional, secure SMS, validity five minutes and at most one part. The provider's documented HTTP 200 indicates request acceptance, not guaranteed delivery. No automatic retry. Atomic shared paid-message caps: 100/hour, 500/day, in addition to existing per-phone cooldown/quotas and IP limits. No new database tables. Rollback by setting provider to `disabled` and restarting; other WhatsApp traffic is unchanged. Use approved numbers only for live delivery tests, and keep real cards/payments disabled.
