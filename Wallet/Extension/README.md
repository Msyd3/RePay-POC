# RePay card vault browser extension (Chromium MV3)

Load this folder unpacked in Chromium. The extension keeps the same device-encrypted vault as the wallet.

1. Save a card in the popup (number, expiry, cardholder name). CVV is not saved.
2. Open a merchant checkout page.
3. Tap **موافقة / Approve**, then fill. The isolated content script writes the fields.
4. Page scripts cannot read the extension scope. After fill, the merchant DOM contains the values because that is how checkout works.

Owner trigger from the wallet page:

```js
await RePayVault.approveAndFill({
  vault,          // RePayDeviceVault.createVault()
  pin,            // unlocks the on-device key
  cardId,         // optional
  cvv,            // typed now, never stored
  document,       // checkout document
  approved: true  // set only after the user taps موافقة / Approve
});
```
