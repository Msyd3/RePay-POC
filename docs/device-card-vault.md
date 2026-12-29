# On-device card vault

## Design
- Cards are saved in the browser (IndexedDB) or the Chromium extension (`chrome.storage.local`).
- A random AES-GCM data key encrypts `{pan, expiry, cardholderName}`.
- The data key is wrapped with a PIN-derived key (PBKDF2, 210k iterations). The PIN never leaves the device.
- List/remove show brand + last4 only.
- CVV is typed at fill time and is rejected if passed to `saveCard`.
- Fill writes checkout fields locally. `approveAndFill` requires `approved: true` after the user taps **موافقة / Approve**.

## Data flow
1. Customer opens first-party wallet with `WalletCardVaultEnabled=true`.
2. Add card stays in the page; `saveCard` encrypts locally.
3. Before fill, customer taps Approve, enters PIN, optionally types CVV.
4. `RePayVault.approveAndFill` decrypts in memory, fills the document, then locks the vault.
5. Merchant-site fill uses the extension content script in an isolated world.

No vault API accepts a card number. `/api/wallet/vault/status` only reports whether the UI should show vault screens.

## Try it
1. Set `RePay__WalletAuthEnabled=true` and `RePay__WalletCardVaultEnabled=true` on a first-party wallet host (not GitHub Pages).
2. Sign in, open Cards, add a card, then open `/vault-checkout`.
3. Tap موافقة, enter the PIN and CVV, tap تعبئة البطاقة.
4. For a merchant page, load `Wallet/Extension` unpacked in Chromium.

## Still required before production real cards
- Independent security review
- PCI DSS scope assessment even for device-side storage
- Key-management and recovery policy
- Confirmation that analytics, crash reports and support tools never collect PAN/CVV
- Extension store review and least-privilege host permissions
