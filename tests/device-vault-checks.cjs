const assert = require("assert");
const { webcrypto } = require("crypto");
if (!globalThis.crypto) globalThis.crypto = webcrypto;
if (!globalThis.btoa) globalThis.btoa = (s) => Buffer.from(s, "binary").toString("base64");
if (!globalThis.atob) globalThis.atob = (s) => Buffer.from(s, "base64").toString("binary");

const vaultApi = require("../Wallet/public/js/device-vault.js");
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

  const listed = await vault.listMasked();
  assert.equal(listed.length, 1);
  assert.ok(!JSON.stringify(listed).includes(REAL_PAN));
  assert.ok(!JSON.stringify(listed).toLowerCase().includes("cvv"));

  const stored = await vault.inspectStored();
  assert.ok(!stored.includes(REAL_PAN), "ciphertext dump must not contain PAN");
  assert.ok(!stored.includes(NAME), "ciphertext dump must not contain cardholder name");
  assert.ok(!/cvv/i.test(stored));

  vault.lock();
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
  console.log("PASS device vault stores real cards encrypted, never stores CVV, fill stays local");
})().catch((error) => { console.error(error); process.exitCode = 1; });
