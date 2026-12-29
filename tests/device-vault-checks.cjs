const assert = require("assert");
const fs = require("fs");
const path = require("path");
const vm = require("vm");
const { webcrypto } = require("crypto");
if (!globalThis.crypto) globalThis.crypto = webcrypto;
if (!globalThis.btoa) globalThis.btoa = (s) => Buffer.from(s, "binary").toString("base64");
if (!globalThis.atob) globalThis.atob = (s) => Buffer.from(s, "base64").toString("binary");

const vaultApi = require("../Wallet/public/js/device-vault.js");
const extensionVaultApi = require("../Wallet/Extension/device-vault.js");
const fillApi = require("../Wallet/public/js/vault-fill.js");

const REAL_PAN = "4000000000000002";
const NAME = "Test User";

function memoryNetwork() {
  const calls = [];
  return {
    calls,
    fetch: async (...args) => { calls.push(args); throw new Error("network_forbidden"); }
  };
}

(async () => {
  const store = vaultApi.memoryStore();
  const vault = vaultApi.createVault({ store });
  const network = memoryNetwork();
  globalThis.fetch = network.fetch;

  await assert.rejects(() => vault.saveCard({ number: REAL_PAN, expiryMonth: 12, expiryYear: 2030, cardholderName: NAME, pin: "123456", cvv: "123" }), /cvv_not_stored/);
  const saved = await vault.saveCard({ number: REAL_PAN, expiryMonth: 12, expiryYear: 2030, cardholderName: NAME, pin: "123456" });
  assert.equal(saved.last4, "0002");
  assert.equal(saved.brand, "Visa");
  assert.ok(!JSON.stringify(saved).includes(REAL_PAN));
  await assert.rejects(() => vault.revealForFill(saved.id), /vault_locked/);

  const listed = await vault.listMasked();
  assert.equal(listed.length, 1);
  assert.ok(!JSON.stringify(listed).includes(REAL_PAN));
  assert.ok(!JSON.stringify(listed).toLowerCase().includes("cvv"));

  const stored = await vault.inspectStored();
  assert.ok(!stored.includes(REAL_PAN), "ciphertext dump must not contain PAN");
  assert.ok(!stored.includes(NAME), "ciphertext dump must not contain cardholder name");
  assert.ok(!/cvv/i.test(stored));

  await assert.rejects(() => vault.revealForFill(saved.id), /vault_locked/);

  const doc = {
    fields: {},
    querySelector(selector) {
      const map = {
        "#repay-checkout-number": "number",
        'input[autocomplete="cc-number"]': "number",
        "#repay-checkout-name": "name",
        'input[autocomplete="cc-name"]': "name",
        "#repay-checkout-expiry": "expiry",
        'input[autocomplete="cc-exp"]': "expiry",
        "#repay-checkout-cvv": "cvv",
        'input[autocomplete="cc-csc"]': "cvv"
      };
      const key = map[selector];
      if (!key) return null;
      if (!this.fields[key]) this.fields[key] = { value: "", dispatchEvent() {} };
      return this.fields[key];
    }
  };

  await assert.rejects(() => fillApi.approveAndFill({ vault, pin: "123456", cardId: saved.id, cvv: "321", document: doc, approved: false }), /approval_required/);
  const filled = await fillApi.approveAndFill({ vault, pin: "123456", cardId: saved.id, cvv: "321", document: doc, approved: true });
  assert.equal(doc.fields.number.value, REAL_PAN);
  assert.equal(doc.fields.name.value, NAME);
  assert.equal(doc.fields.cvv.value, "321");
  assert.equal(filled.last4, "0002");
  assert.ok(!JSON.stringify(filled).includes(REAL_PAN));
  const storedAfter = await vault.inspectStored();
  assert.ok(!storedAfter.includes("321"));
  assert.equal(network.calls.length, 0, "vault save/fill must not make network calls");

  await vault.removeCard(saved.id);
  assert.equal((await vault.listMasked()).length, 0);

  for (const api of [vaultApi, extensionVaultApi]) {
    assert.equal(api.brand("4406470000000000"), "mada");
    assert.equal(api.brand("4578650000000000"), "mada");
    assert.equal(api.brand("5297410000000002"), "mada");
    assert.equal(api.brand("5399310000000000"), "mada");
    assert.equal(api.brand("4000000000000002"), "Visa");
    assert.equal(api.brand("5555555555554444"), "Mastercard");
  }

  const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, "../Wallet/Extension/manifest.json"), "utf8"));
  const scripts = manifest.content_scripts[0].js;
  assert.deepEqual(scripts, ["fill.js", "content.js"], "content script must load fill.js before content.js");

  const listeners = [];
  const isolated = {
    console,
    Event,
    document: doc,
    chrome: { runtime: { onMessage: { addListener(fn) { listeners.push(fn); } } } }
  };
  isolated.globalThis = isolated;
  vm.createContext(isolated);
  for (const file of scripts) {
    vm.runInContext(fs.readFileSync(path.join(__dirname, "../Wallet/Extension", file), "utf8"), isolated);
  }
  assert.equal(typeof isolated.RePayVault.fillDocument, "function");
  assert.equal(listeners.length, 1);
  doc.fields = {};
  const response = await new Promise((resolve) => {
    listeners[0]({
      type: "repay-vault-fill",
      approved: true,
      material: { number: REAL_PAN, cardholderName: NAME, expiry: "12/30", expiryMonth: 12, expiryYear: 2030 },
      cvv: "321"
    }, {}, resolve);
  });
  assert.equal(response.ok, true);
  assert.equal(doc.fields.number.value, REAL_PAN);

  const walletUi = fs.readFileSync(path.join(__dirname, "../Wallet/public/js/pages/wallet-v2.js"), "utf8");
  assert.ok(!walletUi.includes("ACCT-000003"));
  assert.ok(walletUi.includes('["visa","mastercard","mada"].includes(key)'));
  assert.ok(walletUi.includes("vaultCheckoutPin=pin.i.value"));
  assert.ok(walletUi.includes("vaultApproved=false"));
  assert.ok(walletUi.includes("if(!vaultEnabled||preview)"));
  assert.ok(walletUi.includes("RePayVault.finishApprovedFill"));
  assert.ok(!walletUi.includes('Card filled on this device."));render()'));

  const checkoutVault = vaultApi.createVault({ store: vaultApi.memoryStore() });
  const checkoutSaved = await checkoutVault.saveCard({ number: REAL_PAN, expiryMonth: 12, expiryYear: 2030, cardholderName: NAME, pin: "123456" });
  await assert.rejects(() => checkoutVault.revealForFill(checkoutSaved.id), /vault_locked/);
  const checkoutFields = {
    number: { value: "", dispatchEvent() {} },
    name: { value: "", dispatchEvent() {} },
    expiry: { value: "", dispatchEvent() {} },
    cvv: { value: "", dispatchEvent() {} }
  };
  const checkoutDoc = {
    querySelector(selector) {
      const map = {
        "#repay-checkout-number": "number",
        'input[autocomplete="cc-number"]': "number",
        "#repay-checkout-name": "name",
        'input[autocomplete="cc-name"]': "name",
        "#repay-checkout-expiry": "expiry",
        'input[autocomplete="cc-exp"]': "expiry",
        "#repay-checkout-cvv": "cvv",
        'input[autocomplete="cc-csc"]': "cvv"
      };
      return checkoutFields[map[selector]] || null;
    },
    createElement() {
      return { type: "", className: "", textContent: "", addEventListener() {} };
    }
  };
  await fillApi.approveAndFill({ vault: checkoutVault, pin: "123456", cardId: checkoutSaved.id, cvv: "321", document: checkoutDoc, approved: true });
  const pinInput = { value: "123456" };
  const cvvInput = { value: "321" };
  let replaced = null;
  const fillButton = { className: "pill primary", ownerDocument: checkoutDoc, replaceWith(node) { replaced = node; } };
  fillApi.finishApprovedFill({ pinInput, cvvInput, fillButton, approveLabel: "موافقة", onApprove() {} });
  assert.equal(checkoutFields.number.value, REAL_PAN, "filled card number must survive approval reset");
  assert.equal(checkoutFields.name.value, NAME);
  assert.equal(pinInput.value, "");
  assert.equal(cvvInput.value, "");
  assert.equal(replaced.textContent, "موافقة");
  await assert.rejects(() => checkoutVault.revealForFill(checkoutSaved.id), /vault_locked/);

  const extensionVault = extensionVaultApi.createVault({ store: extensionVaultApi.memoryStore() });
  const extensionSaved = await extensionVault.saveCard({ number: REAL_PAN, expiryMonth: 12, expiryYear: 2030, cardholderName: NAME, pin: "123456" });
  await assert.rejects(() => extensionVault.revealForFill(extensionSaved.id), /vault_locked/);

  console.log("PASS device vault stores real cards encrypted, never stores CVV, fill stays local");
  console.log("PASS mada BINs are classified before Visa/Mastercard");
  console.log("PASS extension manifest loads fill.js before content.js and merchant fill works");
  console.log("PASS checkout fill keeps field values and locks the vault after save");
})().catch((error) => { console.error(error); process.exitCode = 1; });
