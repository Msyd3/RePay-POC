"use strict";
const vault = RePayDeviceVault.createVault({
  store: {
    async get(key) { return (await chrome.storage.local.get(key))[key] ?? null; },
    async set(key, value) { await chrome.storage.local.set({ [key]: value }); }
  }
});
let approved = false;

async function refreshCards() {
  const cards = await vault.listMasked();
  const select = document.getElementById("card");
  select.replaceChildren();
  for (const card of cards) {
    const option = document.createElement("option");
    option.value = card.id;
    option.textContent = card.brand + " XXXX " + card.last4;
    select.append(option);
  }
}

document.getElementById("save").addEventListener("click", async () => {
  const status = document.getElementById("status");
  try {
    await vault.saveCard({
      pin: document.getElementById("pin").value,
      cardholderName: document.getElementById("name").value,
      number: document.getElementById("number").value,
      expiryMonth: document.getElementById("month").value,
      expiryYear: document.getElementById("year").value
    });
    document.getElementById("number").value = "";
    status.textContent = "تم حفظ البطاقة على هذا الجهاز.";
    await refreshCards();
  } catch {
    status.textContent = "تعذر حفظ البطاقة.";
  }
});

document.getElementById("approve").addEventListener("click", () => {
  approved = true;
  document.getElementById("fill").disabled = false;
  document.getElementById("status").textContent = "تمت الموافقة. يمكنك التعبئة الآن.";
});

document.getElementById("fill").addEventListener("click", async () => {
  const status = document.getElementById("status");
  if (!approved) { status.textContent = "الموافقة مطلوبة قبل التعبئة."; return; }
  try {
    await vault.unlock(document.getElementById("pin").value);
    const material = await vault.revealForFill(document.getElementById("card").value);
    const cvv = document.getElementById("cvv").value;
    document.getElementById("cvv").value = "";
    const response = await chrome.runtime.sendMessage({ type: "repay-vault-fill-active-tab", material, cvv, approved: true });
    vault.lock();
    approved = false;
    document.getElementById("fill").disabled = true;
    status.textContent = response?.ok ? "تمت تعبئة حقول التاجر." : "تعذر تعبئة صفحة التاجر.";
  } catch {
    status.textContent = "تعذر فتح الخزنة أو تعبئة الدفع.";
  }
});

refreshCards();
