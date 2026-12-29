"use strict";
(function (root) {
  const SELECTORS = {
    number: ['input[autocomplete="cc-number"]', 'input[name="cc-number"]', 'input[name*="cardnumber" i]', 'input[id*="card-number" i]', '#repay-checkout-number'],
    name: ['input[autocomplete="cc-name"]', 'input[name*="cardholder" i]', '#repay-checkout-name'],
    expiry: ['input[autocomplete="cc-exp"]', '#repay-checkout-expiry'],
    month: ['input[autocomplete="cc-exp-month"]', 'select[autocomplete="cc-exp-month"]'],
    year: ['input[autocomplete="cc-exp-year"]', 'select[autocomplete="cc-exp-year"]'],
    cvv: ['input[autocomplete="cc-csc"]', 'input[name*="cvv" i]', 'input[name*="cvc" i]', '#repay-checkout-cvv']
  };

  function find(doc, selectors) {
    for (const selector of selectors) {
      const el = doc.querySelector(selector);
      if (el) return el;
    }
    return null;
  }

  function setValue(el, value) {
    if (!el || value == null) return false;
    el.value = value;
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
    return true;
  }

  function fillDocument(doc, material, cvv) {
    const filled = {
      number: setValue(find(doc, SELECTORS.number), material.number),
      name: setValue(find(doc, SELECTORS.name), material.cardholderName),
      expiry: false,
      cvv: false
    };
    const expiry = find(doc, SELECTORS.expiry);
    if (expiry) filled.expiry = setValue(expiry, material.expiry);
    else {
      filled.expiry = setValue(find(doc, SELECTORS.month), String(material.expiryMonth).padStart(2, "0"))
        && setValue(find(doc, SELECTORS.year), String(material.expiryYear));
    }
    if (cvv) filled.cvv = setValue(find(doc, SELECTORS.cvv), cvv);
    return filled;
  }

  async function approveAndFill({ vault, pin, cardId, cvv, document: doc, approved }) {
    if (approved !== true) throw new Error("approval_required");
    if (!vault) throw new Error("vault_required");
    await vault.unlock(pin);
    try {
      const material = await vault.revealForFill(cardId);
      const filled = fillDocument(doc || document, material, cvv);
      return { ok: true, filled: { number: filled.number, name: filled.name, expiry: filled.expiry, cvv: filled.cvv }, last4: material.last4, brand: material.brand };
    } finally {
      vault.lock();
    }
  }

  function finishApprovedFill({ pinInput, cvvInput, fillButton, approveLabel, onApprove }) {
    if (pinInput) pinInput.value = "";
    if (cvvInput) cvvInput.value = "";
    if (!fillButton) return;
    const approve = fillButton.ownerDocument.createElement("button");
    approve.type = "button";
    approve.className = fillButton.className;
    approve.textContent = approveLabel || "Approve";
    approve.addEventListener("click", onApprove);
    fillButton.replaceWith(approve);
  }

  const api = { approveAndFill, fillDocument, finishApprovedFill, SELECTORS };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  root.RePayVault = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
