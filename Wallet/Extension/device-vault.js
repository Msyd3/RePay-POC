"use strict";
(function (root) {
  const te = new TextEncoder();
  const td = new TextDecoder();

  function bytesToB64(bytes) {
    let s = "";
    bytes.forEach((b) => { s += String.fromCharCode(b); });
    return btoa(s);
  }
  function b64ToBytes(value) {
    const s = atob(value);
    const out = new Uint8Array(s.length);
    for (let i = 0; i < s.length; i++) out[i] = s.charCodeAt(i);
    return out;
  }
  function digits(value) { return String(value || "").replace(/\D/g, ""); }
  function luhn(pan) {
    if (pan.length < 13 || pan.length > 19) return false;
    let sum = 0;
    for (let i = 0; i < pan.length; i++) {
      let d = pan.charCodeAt(pan.length - 1 - i) - 48;
      if (i % 2 === 1) { d *= 2; if (d > 9) d -= 9; }
      sum += d;
    }
    return sum % 10 === 0;
  }
  const MADA_BINS = /^(588845|440647|440795|446404|457865|968208|636120|417633|468540|468541|468542|468543|968201|446393|409201|458456|484783|968205|462220|455708|588846|493428|539931|558848|557606|968210|968203|504300|440533|489317|489318|489319|445564|968211|410621|403024|968207|410685|406996|432328|428671|428672|428673|968206|446672|543357|434107|407197|407395|412565|431361|604906|521076|588850|968202|529415|535825|543085|524130|554180|549760|223379|968209|524514|529741|537767|535989|536023|513213)/;
  function brand(pan) {
    if (MADA_BINS.test(pan) || pan.startsWith("529741") || pan.startsWith("9682")) return "mada";
    if (/^4/.test(pan)) return "Visa";
    if (/^(5[1-5]|2[2-7])/.test(pan)) return "Mastercard";
    return "Card";
  }
  function randomId() {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    return [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");
  }
  function containsSecret(value, pan) {
    const text = typeof value === "string" ? value : JSON.stringify(value);
    return !!(pan && text.includes(pan)) || /\b\d{13,19}\b/.test(text) && luhn((text.match(/\d{13,19}/) || [""])[0]);
  }

  function memoryStore() {
    const data = new Map();
    return {
      async get(key) { return data.has(key) ? data.get(key) : null; },
      async set(key, value) { data.set(key, value); },
      async dump() { return JSON.stringify([...data.entries()]); }
    };
  }

  function indexedDbStore(name) {
    const dbp = new Promise((resolve, reject) => {
      const req = indexedDB.open(name, 1);
      req.onupgradeneeded = () => req.result.createObjectStore("kv");
      req.onsuccess = () => resolve(req.result);
      req.onerror = () => reject(req.error);
    });
    const tx = async (mode, fn) => {
      const db = await dbp;
      return new Promise((resolve, reject) => {
        const t = db.transaction("kv", mode);
        const store = t.objectStore("kv");
        const req = fn(store);
        req.onsuccess = () => resolve(req.result ?? null);
        req.onerror = () => reject(req.error);
      });
    };
    return {
      get: (key) => tx("readonly", (s) => s.get(key)),
      set: (key, value) => tx("readwrite", (s) => s.put(value, key))
    };
  }

  async function deriveKek(pin, salt) {
    const base = await crypto.subtle.importKey("raw", te.encode(pin), "PBKDF2", false, ["deriveKey"]);
    return crypto.subtle.deriveKey(
      { name: "PBKDF2", salt, iterations: 210000, hash: "SHA-256" },
      base, { name: "AES-GCM", length: 256 }, false, ["wrapKey", "unwrapKey"]
    );
  }

  async function wrapDek(dek, kek) {
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const wrapped = await crypto.subtle.wrapKey("raw", dek, kek, { name: "AES-GCM", iv });
    return { iv: bytesToB64(iv), wrapped: bytesToB64(new Uint8Array(wrapped)) };
  }

  async function unwrapDek(record, kek) {
    return crypto.subtle.unwrapKey(
      "raw", b64ToBytes(record.wrapped), kek, { name: "AES-GCM", iv: b64ToBytes(record.iv) },
      { name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]
    );
  }

  async function encryptJson(dek, value) {
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const cipher = await crypto.subtle.encrypt({ name: "AES-GCM", iv }, dek, te.encode(JSON.stringify(value)));
    return { iv: bytesToB64(iv), ciphertext: bytesToB64(new Uint8Array(cipher)) };
  }

  async function decryptJson(dek, record) {
    const plain = await crypto.subtle.decrypt({ name: "AES-GCM", iv: b64ToBytes(record.iv) }, dek, b64ToBytes(record.ciphertext));
    return JSON.parse(td.decode(plain));
  }

  function createVault(options) {
    const store = options?.store || (typeof indexedDB !== "undefined" ? indexedDbStore("repay-card-vault") : memoryStore());
    let dek = null;
    let unlockedUntil = 0;

    async function loadMeta() { return (await store.get("meta")) || null; }

    async function ensureSetup(pin) {
      if (!pin || String(pin).length < 6) throw new Error("pin_required");
      let meta = await loadMeta();
      if (!meta) {
        const salt = crypto.getRandomValues(new Uint8Array(16));
        const rawDek = await crypto.subtle.generateKey({ name: "AES-GCM", length: 256 }, true, ["encrypt", "decrypt"]);
        const kek = await deriveKek(String(pin), salt);
        meta = { salt: bytesToB64(salt), wrap: await wrapDek(rawDek, kek), cards: [] };
        await store.set("meta", meta);
      }
      return meta;
    }

    async function unlock(pin) {
      const meta = await ensureSetup(pin);
      const kek = await deriveKek(String(pin), b64ToBytes(meta.salt));
      dek = await unwrapDek(meta.wrap, kek);
      unlockedUntil = Date.now() + 2 * 60 * 1000;
      return true;
    }

    function requireUnlocked() {
      if (!dek || Date.now() > unlockedUntil) throw new Error("vault_locked");
    }

    async function saveCard({ number, expiryMonth, expiryYear, cardholderName, pin, cvv }) {
      let unlockedHere = false;
      try {
        if (cvv != null && String(cvv).length) throw new Error("cvv_not_stored");
        if (pin) { await unlock(pin); unlockedHere = true; }
        requireUnlocked();
        const pan = digits(number);
        if (!luhn(pan)) throw new Error("invalid_card");
        const month = Number(expiryMonth), year = Number(expiryYear);
        const name = String(cardholderName || "").trim();
        if (month < 1 || month > 12 || year < 2024 || name.length < 2 || name.length > 80) throw new Error("invalid_card");
        const meta = await loadMeta();
        const id = randomId();
        const sealed = await encryptJson(dek, { pan, expiryMonth: month, expiryYear: year, cardholderName: name });
        meta.cards = meta.cards || [];
        meta.cards.push({ id, brand: brand(pan), last4: pan.slice(-4), expiryMonth: month, expiryYear: year, sealed });
        await store.set("meta", meta);
        return { id, brand: brand(pan), last4: pan.slice(-4), expiryMonth: month, expiryYear: year, cardholderName: name };
      } finally {
        if (unlockedHere) lock();
      }
    }

    async function listMasked() {
      const meta = await loadMeta();
      return (meta?.cards || []).map((c) => ({ id: c.id, brand: c.brand, last4: c.last4, expiryMonth: c.expiryMonth, expiryYear: c.expiryYear }));
    }

    async function removeCard(id) {
      const meta = await loadMeta();
      if (!meta) return false;
      const next = (meta.cards || []).filter((c) => c.id !== id);
      const changed = next.length !== (meta.cards || []).length;
      meta.cards = next;
      await store.set("meta", meta);
      return changed;
    }

    async function revealForFill(id) {
      requireUnlocked();
      const meta = await loadMeta();
      const card = (meta?.cards || []).find((c) => c.id === id) || (meta?.cards || [])[0];
      if (!card) throw new Error("card_not_found");
      const secret = await decryptJson(dek, card.sealed);
      return {
        number: secret.pan,
        expiry: String(secret.expiryMonth).padStart(2, "0") + "/" + String(secret.expiryYear).slice(-2),
        expiryMonth: secret.expiryMonth,
        expiryYear: secret.expiryYear,
        cardholderName: secret.cardholderName,
        brand: card.brand,
        last4: card.last4
      };
    }

    async function inspectStored() {
      const meta = await loadMeta();
      return JSON.stringify(meta);
    }

    function lock() { dek = null; unlockedUntil = 0; }

    return { unlock, saveCard, listMasked, removeCard, revealForFill, inspectStored, lock };
  }

  const api = { createVault, memoryStore, luhn, brand, digits, containsSecret };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  root.RePayDeviceVault = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
