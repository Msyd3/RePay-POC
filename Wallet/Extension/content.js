"use strict";
// Isolated world: merchant page scripts cannot read this scope.
chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (!message || message.type !== "repay-vault-fill" || message.approved !== true) return;
  try {
    const filled = RePayVault.fillDocument(document, message.material, message.cvv || "");
    sendResponse({ ok: true, filled });
  } catch {
    sendResponse({ ok: false });
  }
  return true;
});
