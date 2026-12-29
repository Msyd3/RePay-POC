"use strict";
// Fill material stays inside the extension. It is sent only to the isolated
// content script of the active tab after the customer taps Approve.
chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (!message || message.type !== "repay-vault-fill-active-tab" || message.approved !== true) return;
  chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
    const tab = tabs[0];
    if (!tab?.id) { sendResponse({ ok: false }); return; }
    chrome.tabs.sendMessage(tab.id, { type: "repay-vault-fill", material: message.material, cvv: message.cvv || "", approved: true }, (response) => {
      if (chrome.runtime.lastError) { sendResponse({ ok: false }); return; }
      sendResponse(response || { ok: false });
    });
  });
  return true;
});
