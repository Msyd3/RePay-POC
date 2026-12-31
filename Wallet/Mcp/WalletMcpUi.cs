namespace RePay.WhatsAppPoc.Services;

public static class WalletMcpUi
{
    public const string MimeType = "text/html;profile=mcp-app";
    public const string AddCardUri = "ui://repay/add-card";
    public const string ConfirmUri = "ui://repay/confirm-payment";
    public const string StatusUri = "ui://repay/payment-status";

    private const string AddCardHtml = """
<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>RePay</title>
<style>
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Medium.otf") format("opentype");font-weight:500;font-display:swap}
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Bold.otf") format("opentype");font-weight:700;font-display:swap}
*{box-sizing:border-box}
html,body{margin:0;padding:0;background:transparent;font-family:Tajarib,-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;color:#1d1d1f}
.wrap{width:320px;max-width:100%}
.bubble{background:#f5f5f7;border-radius:22px;padding:22px 14px;margin:0 0 12px;font-size:15px;font-weight:500;line-height:20px}
.card{width:320px;max-width:100%;border:0;padding:0;border-radius:22px;overflow:hidden;text-align:start;font:inherit;color:inherit;display:block;background:#e6f2ff}
button.card{cursor:pointer}
.preview-top{background:#e6f2ff;height:132px;padding:15px 14px 0;position:relative}
.preview-icons{display:flex;justify-content:space-between;align-items:flex-start}
.preview-icons svg{display:block}
.preview h1{margin:12px 0 0;font-size:21px;font-weight:700;line-height:normal}
.preview p{margin:8px 0 0;font-size:14px;font-weight:500;line-height:normal}
.preview-foot{background:#f5f5f7;height:66px;padding:13px 14px 0}
.preview-foot strong{display:block;font-size:16px;font-weight:700}
.preview-foot span{display:block;margin-top:6px;color:#7a7a7a;font-size:13px;font-weight:500}
.row{height:76px;padding:13px 14px;display:flex;align-items:center;justify-content:space-between;gap:8px}
.row .copy strong{display:block;font-size:17px;font-weight:700;line-height:normal}
.row .copy span{display:block;margin-top:5px;color:#596b7c;font-size:13px;font-weight:500}
.amount{display:flex;align-items:center;gap:4px;direction:ltr;font-size:17px;font-weight:700;white-space:nowrap}
.amount svg{display:block;width:13.018px;height:14.465px}
.success{background:#b9f2c4;color:#16452a}
.reject{background:#ffa7bc;color:#641c32;height:102px;padding:11px 14px 12px}
.reject .row{height:auto;padding:0}
.success .lead,.reject .lead{display:flex;align-items:center;gap:8px;min-width:0}
.success .lead svg,.reject .lead svg{width:32px;height:32px;flex:none}
.success strong,.reject strong{font-size:17px;font-weight:700}
.reason{margin:16px 0 0;font-size:13px;font-weight:500;line-height:normal}
.cards{background:#f5f5f7;border-radius:22px;padding:14px}
.cards div{font-size:15px;font-weight:500;padding:6px 0}
</style>
</head>
<body>
<div class="wrap" id="root"></div>
<script>
const KIND = "add-card";
const MARK = `<svg width="29" height="27.8927" viewBox="0 0 29 27.8927" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="RePay mark" clip-path="url(#clip0_0_9)">
<path id="Vector" d="M17.3898 0H2.20763C0.988906 0 0.000931589 0.987975 0.000931589 2.2067V25.686C0.000931589 26.9048 0.988906 27.8927 2.20763 27.8927H17.3898C18.6085 27.8927 19.5965 26.9048 19.5965 25.686V2.2067C19.5965 0.987975 18.6085 0 17.3898 0Z" fill="#2D323A"/>
<path id="Vector_2" d="M17.2131 20.3017C22.673 20.3017 27.0991 15.757 27.0991 10.1508C27.0991 4.54468 22.673 0 17.2131 0C11.7532 0 7.32707 4.54468 7.32707 10.1508C7.32707 15.757 11.7532 20.3017 17.2131 20.3017Z" fill="#2D323A"/>
<path id="Vector_3" d="M20.1701 18.6258L28.9992 27.8278H11.341L20.1701 18.6258Z" fill="#2D323A"/>
<path id="Vector_4" d="M14.8386 13.0112L20.3425 18.5146C20.885 19.0575 20.885 19.9375 20.3425 20.4804L14.8657 25.9571C13.9909 26.8316 12.4958 26.2146 12.4926 24.978L12.4659 13.9973C12.4632 12.7574 13.9619 12.134 14.8386 13.0112Z" fill="#E6F2FF"/>
</g>
<defs>
<clipPath id="clip0_0_9">
<rect width="29" height="27.8927" fill="white"/>
</clipPath>
</defs>
</svg>`;
const LOCK = `<svg width="30" height="30" viewBox="0 0 30 30" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Secure vault / Lock icon">
<path id="Vector" d="M9.75 13.75H20.25C22.183 13.75 23.75 15.317 23.75 17.25V22.125C23.75 24.058 22.183 25.625 20.25 25.625H9.75C7.817 25.625 6.25 24.058 6.25 22.125V17.25C6.25 15.317 7.817 13.75 9.75 13.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_2" d="M10 13.75V10C10 8.67392 10.5268 7.40215 11.4645 6.46447C12.4021 5.52678 13.6739 5 15 5C16.3261 5 17.5979 5.52678 18.5355 6.46447C19.4732 7.40215 20 8.67392 20 10V13.75" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_3" d="M16.625 18.75C16.625 19.6475 15.8975 20.375 15 20.375C14.1025 20.375 13.375 19.6475 13.375 18.75C13.375 17.8525 14.1025 17.125 15 17.125C15.8975 17.125 16.625 17.8525 16.625 18.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_4" d="M15 20.375V22.875" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
</g>
</svg>`;
const SAR = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="black"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="black"/>
</g>
</svg>`;
const SAR_OK = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="#16452A"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#16452A"/>
</g>
</svg>`;
const SAR_NO = `<svg width="13.018" height="14.4647" viewBox="0 0 13.018 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10202 12.8141C7.86972 13.3262 7.71617 13.8819 7.65734 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.018 11.7753L8.10202 12.8141Z" fill="#641C32"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#641C32"/>
</g>
</svg>`;
const CHECK = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Green check">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66667 23.3639 2.66667 16.0001C2.66667 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
<path id="Vector_2" d="M12 15.9999L14.6667 18.6665L20 13.3332" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
</g>
</svg>`;
const CROSS = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Red cross">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66666 23.3639 2.66666 16.0001C2.66666 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_2" d="M20 12L12 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_3" d="M12 12L20 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
</g>
</svg>`;
const copy = {
  ar: {
    addBubble: "أضف بطاقتك من الرابط الآمن لإكمال الطلب",
    vault: "خزنة ري باي الآمنة",
    vaultNote: "لا تظهر بيانات بطاقتك لوكيل الذكاء الاصطناعي",
    addCard: "إضافة بطاقة بنكية",
    confirm: "تأكيد عملية الدفع",
    success: "تم الدفع بنجاح",
    rejected: "تم رفض الدفع",
    failed: "تعذر إكمال الدفع",
    bank: "أكمل تحقق البنك",
    cvv: "أدخل رمز البطاقة",
    saved: "البطاقات المحفوظة",
    reasons: {
      customer_denied: "السبب: رفض المستخدم الموافقة",
      customer_rejected: "السبب: رفض المستخدم الموافقة",
      expired: "السبب: انتهت صلاحية الطلب",
      checkout_form_not_found: "السبب: صفحة الدفع لا تحتوي على نموذج بطاقة",
      bank_declined: "السبب: رفض البنك العملية",
      fill_error: "السبب: تعذر تعبئة بيانات الدفع",
      merchant_error: "السبب: تعذر إكمال الدفع لدى التاجر",
      fill_failed: "السبب: تعذر تعبئة بيانات الدفع",
      card_removed: "السبب: حُذفت البطاقة",
      merchant_unsupported: "السبب: تعذر الوصول إلى صفحة المتجر",
      checkout_required: "السبب: لم يجهّز الوكيل صفحة الدفع بعد",
      agent_checkout_unavailable: "السبب: جلسة الدفع غير قابلة للنقل",
      merchant_integration_required: "السبب: تكامل الدفع لدى المتجر غير مفعّل",
      invalid_merchant: "السبب: تعذر التحقق من نطاق المتجر",
      cart_failed: "السبب: تعذر تجهيز السلة",
      amount_mismatch: "السبب: تغيّر المبلغ النهائي",
      amount_unavailable: "السبب: تعذر التحقق من الإجمالي",
      out_of_stock: "السبب: المنتج غير متوفر",
      variant_not_found: "السبب: خيار المنتج غير متوفر"
    }
  },
  en: {
    addBubble: "Add your card securely to complete the payment",
    vault: "RePay Secure Vault",
    vaultNote: "Your card details are never shown to the AI agent",
    addCard: "Add a payment card",
    confirm: "Confirm payment",
    success: "Payment successful",
    rejected: "Payment declined",
    failed: "Payment could not be completed",
    bank: "Complete bank verification",
    cvv: "Enter the card security code",
    saved: "Saved cards",
    reasons: {
      customer_denied: "Reason: User declined the request",
      customer_rejected: "Reason: User declined the request",
      expired: "Reason: The request expired",
      checkout_form_not_found: "Reason: The checkout page has no card form",
      bank_declined: "Reason: The bank declined the payment",
      fill_error: "Reason: Card details could not be filled",
      merchant_error: "Reason: The merchant checkout could not be completed",
      fill_failed: "Reason: Card details could not be filled",
      card_removed: "Reason: The card was removed",
      merchant_unsupported: "Reason: The merchant page could not be reached",
      checkout_required: "Reason: The agent has not prepared checkout",
      agent_checkout_unavailable: "Reason: The checkout session cannot be transferred",
      merchant_integration_required: "Reason: Merchant payment integration is not enabled",
      invalid_merchant: "Reason: The merchant domain could not be verified",
      cart_failed: "Reason: The cart could not be prepared",
      amount_mismatch: "Reason: The final amount changed",
      amount_unavailable: "Reason: The checkout total could not be verified",
      out_of_stock: "Reason: The product is out of stock",
      variant_not_found: "Reason: The product option is unavailable"
    }
  }
};
let locale = (navigator.language || "ar").toLowerCase().startsWith("en") ? "en" : "ar";
let output = window.__REPAY_TOOL_OUTPUT__ || null;
function lang(){ return copy[locale] || copy.ar; }
function applyDir(){
  const rtl = locale !== "en";
  document.documentElement.lang = rtl ? "ar" : "en";
  document.documentElement.dir = rtl ? "rtl" : "ltr";
}
function money(minor){
  const n = Number(minor);
  if (!Number.isFinite(n)) return "";
  return (n / 100).toFixed(2);
}
function amount(minor, svg){
  return `<div class="amount">${svg}<b>${money(minor)}</b></div>`;
}
function hostOf(url){
  try { return new URL(url).host; } catch { return "wallet.repay.sa"; }
}
function openLink(url){
  if (!url) return;
  if (window.openai && typeof window.openai.openExternal === "function") {
    window.openai.openExternal({ href: url, redirectUrl: false });
    return;
  }
  parent.postMessage({ jsonrpc: "2.0", id: Date.now(), method: "ui/open-link", params: { url } }, "*");
}
function reasonText(reason){
  const table = lang().reasons;
  return table[reason] || table.fill_error;
}
function safeWalletUrl(raw, path) {
  if (typeof raw !== "string") return null;
  try {
    const url = new URL(raw);
    return url.origin === "https://wallet.repay.sa" && !url.username && !url.password && url.pathname.startsWith(path) ? url.href : null;
  } catch { return null; }
}
function validAmount(value) { return Number.isSafeInteger(value) && value > 0; }
function render(){
  applyDir();
  const root = document.getElementById("root");
  const t = lang();
  const data = output && typeof output === "object" ? output : null;
  root.innerHTML = "";
  const card = (title, url, showAmount) => {
    if (!url) return;
    root.innerHTML = `<button class="card row" type="button"><div class="copy"><strong>${title}</strong><span>${hostOf(url)}</span></div>${showAmount ? amount(data.amountMinor, SAR) : ""}</button>`;
    root.querySelector("button").onclick = () => openLink(url);
  };
  if (data) {
    const status = data.status || data.error;
    const addUrl = safeWalletUrl(data.addCardUrl, "/cards/add/");
    const needsCard = status === "no_saved_card" || (KIND === "add-card" && Array.isArray(data.cards) && data.cards.length === 0);
    const enableUrl = safeWalletUrl(data.cardsUrl, "/cards/");
    const approvalUrl = safeWalletUrl(data.approvalUrl, "/approval/");
    const actionUrl = safeWalletUrl(data.actionUrl, "/handoff/") || safeWalletUrl(data.fallbackUrl, "/approval/") || safeWalletUrl(data.actionUrl, "/approval/");
    const hasAmount = validAmount(data.amountMinor) && data.currency === "SAR";
    if (needsCard && addUrl) {
      root.innerHTML = `<div class="bubble">${t.addBubble}</div><button class="card preview" type="button"><div class="preview-top"><div class="preview-icons">${MARK}${LOCK}</div><h1>${t.vault}</h1><p>${t.vaultNote}</p></div><div class="preview-foot"><strong>${t.addCard}</strong><span>${hostOf(addUrl)}</span></div></button>`;
      root.querySelector("button").onclick = () => openLink(addUrl);
    } else if (data.error === "agent_purchase_disabled" && enableUrl) {
      card(locale === "ar" ? "فعّل الشراء عبر الوكيل" : "Enable agent purchases", enableUrl, false);
    } else if (KIND !== "add-card") {
      if (status === "pending" && approvalUrl && hasAmount) {
        card(t.confirm, approvalUrl, true);
      } else if (status === "needs_cvv" && approvalUrl && hasAmount) {
        card(t.cvv, approvalUrl, true);
      } else if (status === "needs_customer_action" && actionUrl) {
        const merchantAction = /^merchant_/.test(data.reason || "");
        if (merchantAction) root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${t.failed}</strong></div></div><p class="reason">${reasonText("checkout_required")}</p></div>`;
        else card(t.bank, actionUrl, hasAmount);
      } else if (status === "filled" && hasAmount) {
        root.innerHTML = `<div class="card success row"><div class="lead">${CHECK}<strong>${t.success}</strong></div>${amount(data.amountMinor, SAR_OK)}</div>`;
      } else if (["denied","rejected","declined","failed","expired","merchant_unsupported","checkout_required","agent_checkout_unavailable","merchant_integration_required","invalid_merchant","cart_failed","checkout_form_not_found","amount_mismatch","amount_unavailable","out_of_stock","variant_not_found"].includes(status)) {
        const rejected = ["denied","rejected","declined"].includes(status);
        const title = rejected ? t.rejected : t.failed;
        const reason = data.reason || (rejected ? "customer_denied" : status);
        root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${title}</strong></div>${hasAmount ? amount(data.amountMinor, SAR_NO) : ""}</div><p class="reason">${reasonText(reason)}</p></div>`;
      }
    }
  }
  const height = Math.ceil(document.body.getBoundingClientRect().height);
  parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/size-changed", params: { width: 320, height } }, "*");
}
function takeOutput(result){
  // MCP hosts can deliver structuredContent directly or wrap a JSON text result.
  let value = result;
  for (let i = 0; i < 4 && value; i++) {
    if (typeof value === "string") {
      try { value = JSON.parse(value); } catch { value = null; }
    } else if (value.structuredContent) value = value.structuredContent;
    else if (value.toolOutput) value = value.toolOutput;
    else if (value.result) value = value.result;
    else if (Array.isArray(value.content)) {
      value = value.content.find(c => c.type === "text")?.text || null;
    } else break;
  }
  output = value && typeof value === "object" ? value : null;
  render();
}
window.addEventListener("message", (event) => {
  const msg = event.data;
  if (!msg || msg.jsonrpc !== "2.0") return;
  if (msg.id === 1 && msg.result) {
    const next = msg.result.hostContext && msg.result.hostContext.locale;
    if (next) locale = String(next).toLowerCase().startsWith("en") ? "en" : "ar";
    parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/initialized", params: {} }, "*");
    render();
  }
  if (msg.method === "ui/notifications/tool-result") takeOutput(msg.params);
  if (msg.method === "ui/notifications/host-context-changed" && msg.params && msg.params.locale) {
    locale = String(msg.params.locale).toLowerCase().startsWith("en") ? "en" : "ar";
    render();
  }
});
window.addEventListener("openai:set_globals", () => {
  if (window.openai && window.openai.locale) locale = String(window.openai.locale).toLowerCase().startsWith("en") ? "en" : "ar";
  if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
  else render();
});
if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
else render();
parent.postMessage({ jsonrpc: "2.0", id: 1, method: "ui/initialize", params: { appCapabilities: { availableDisplayModes: ["inline"] } } }, "*");
</script>
</body>
</html>

""";

    private const string ConfirmHtml = """
<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>RePay</title>
<style>
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Medium.otf") format("opentype");font-weight:500;font-display:swap}
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Bold.otf") format("opentype");font-weight:700;font-display:swap}
*{box-sizing:border-box}
html,body{margin:0;padding:0;background:transparent;font-family:Tajarib,-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;color:#1d1d1f}
.wrap{width:320px;max-width:100%}
.bubble{background:#f5f5f7;border-radius:22px;padding:22px 14px;margin:0 0 12px;font-size:15px;font-weight:500;line-height:20px}
.card{width:320px;max-width:100%;border:0;padding:0;border-radius:22px;overflow:hidden;text-align:start;font:inherit;color:inherit;display:block;background:#e6f2ff}
button.card{cursor:pointer}
.preview-top{background:#e6f2ff;height:132px;padding:15px 14px 0;position:relative}
.preview-icons{display:flex;justify-content:space-between;align-items:flex-start}
.preview-icons svg{display:block}
.preview h1{margin:12px 0 0;font-size:21px;font-weight:700;line-height:normal}
.preview p{margin:8px 0 0;font-size:14px;font-weight:500;line-height:normal}
.preview-foot{background:#f5f5f7;height:66px;padding:13px 14px 0}
.preview-foot strong{display:block;font-size:16px;font-weight:700}
.preview-foot span{display:block;margin-top:6px;color:#7a7a7a;font-size:13px;font-weight:500}
.row{height:76px;padding:13px 14px;display:flex;align-items:center;justify-content:space-between;gap:8px}
.row .copy strong{display:block;font-size:17px;font-weight:700;line-height:normal}
.row .copy span{display:block;margin-top:5px;color:#596b7c;font-size:13px;font-weight:500}
.amount{display:flex;align-items:center;gap:4px;direction:ltr;font-size:17px;font-weight:700;white-space:nowrap}
.amount svg{display:block;width:13.018px;height:14.465px}
.success{background:#b9f2c4;color:#16452a}
.reject{background:#ffa7bc;color:#641c32;height:102px;padding:11px 14px 12px}
.reject .row{height:auto;padding:0}
.success .lead,.reject .lead{display:flex;align-items:center;gap:8px;min-width:0}
.success .lead svg,.reject .lead svg{width:32px;height:32px;flex:none}
.success strong,.reject strong{font-size:17px;font-weight:700}
.reason{margin:16px 0 0;font-size:13px;font-weight:500;line-height:normal}
.cards{background:#f5f5f7;border-radius:22px;padding:14px}
.cards div{font-size:15px;font-weight:500;padding:6px 0}
</style>
</head>
<body>
<div class="wrap" id="root"></div>
<script>
const KIND = "confirm";
const MARK = `<svg width="29" height="27.8927" viewBox="0 0 29 27.8927" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="RePay mark" clip-path="url(#clip0_0_9)">
<path id="Vector" d="M17.3898 0H2.20763C0.988906 0 0.000931589 0.987975 0.000931589 2.2067V25.686C0.000931589 26.9048 0.988906 27.8927 2.20763 27.8927H17.3898C18.6085 27.8927 19.5965 26.9048 19.5965 25.686V2.2067C19.5965 0.987975 18.6085 0 17.3898 0Z" fill="#2D323A"/>
<path id="Vector_2" d="M17.2131 20.3017C22.673 20.3017 27.0991 15.757 27.0991 10.1508C27.0991 4.54468 22.673 0 17.2131 0C11.7532 0 7.32707 4.54468 7.32707 10.1508C7.32707 15.757 11.7532 20.3017 17.2131 20.3017Z" fill="#2D323A"/>
<path id="Vector_3" d="M20.1701 18.6258L28.9992 27.8278H11.341L20.1701 18.6258Z" fill="#2D323A"/>
<path id="Vector_4" d="M14.8386 13.0112L20.3425 18.5146C20.885 19.0575 20.885 19.9375 20.3425 20.4804L14.8657 25.9571C13.9909 26.8316 12.4958 26.2146 12.4926 24.978L12.4659 13.9973C12.4632 12.7574 13.9619 12.134 14.8386 13.0112Z" fill="#E6F2FF"/>
</g>
<defs>
<clipPath id="clip0_0_9">
<rect width="29" height="27.8927" fill="white"/>
</clipPath>
</defs>
</svg>`;
const LOCK = `<svg width="30" height="30" viewBox="0 0 30 30" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Secure vault / Lock icon">
<path id="Vector" d="M9.75 13.75H20.25C22.183 13.75 23.75 15.317 23.75 17.25V22.125C23.75 24.058 22.183 25.625 20.25 25.625H9.75C7.817 25.625 6.25 24.058 6.25 22.125V17.25C6.25 15.317 7.817 13.75 9.75 13.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_2" d="M10 13.75V10C10 8.67392 10.5268 7.40215 11.4645 6.46447C12.4021 5.52678 13.6739 5 15 5C16.3261 5 17.5979 5.52678 18.5355 6.46447C19.4732 7.40215 20 8.67392 20 10V13.75" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_3" d="M16.625 18.75C16.625 19.6475 15.8975 20.375 15 20.375C14.1025 20.375 13.375 19.6475 13.375 18.75C13.375 17.8525 14.1025 17.125 15 17.125C15.8975 17.125 16.625 17.8525 16.625 18.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_4" d="M15 20.375V22.875" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
</g>
</svg>`;
const SAR = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="black"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="black"/>
</g>
</svg>`;
const SAR_OK = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="#16452A"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#16452A"/>
</g>
</svg>`;
const SAR_NO = `<svg width="13.018" height="14.4647" viewBox="0 0 13.018 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10202 12.8141C7.86972 13.3262 7.71617 13.8819 7.65734 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.018 11.7753L8.10202 12.8141Z" fill="#641C32"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#641C32"/>
</g>
</svg>`;
const CHECK = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Green check">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66667 23.3639 2.66667 16.0001C2.66667 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
<path id="Vector_2" d="M12 15.9999L14.6667 18.6665L20 13.3332" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
</g>
</svg>`;
const CROSS = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Red cross">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66666 23.3639 2.66666 16.0001C2.66666 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_2" d="M20 12L12 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_3" d="M12 12L20 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
</g>
</svg>`;
const copy = {
  ar: {
    addBubble: "أضف بطاقتك من الرابط الآمن لإكمال الطلب",
    vault: "خزنة ري باي الآمنة",
    vaultNote: "لا تظهر بيانات بطاقتك لوكيل الذكاء الاصطناعي",
    addCard: "إضافة بطاقة بنكية",
    confirm: "تأكيد عملية الدفع",
    success: "تم الدفع بنجاح",
    rejected: "تم رفض الدفع",
    failed: "تعذر إكمال الدفع",
    bank: "أكمل تحقق البنك",
    cvv: "أدخل رمز البطاقة",
    saved: "البطاقات المحفوظة",
    reasons: {
      customer_denied: "السبب: رفض المستخدم الموافقة",
      customer_rejected: "السبب: رفض المستخدم الموافقة",
      expired: "السبب: انتهت صلاحية الطلب",
      checkout_form_not_found: "السبب: صفحة الدفع لا تحتوي على نموذج بطاقة",
      bank_declined: "السبب: رفض البنك العملية",
      fill_error: "السبب: تعذر تعبئة بيانات الدفع",
      merchant_error: "السبب: تعذر إكمال الدفع لدى التاجر",
      fill_failed: "السبب: تعذر تعبئة بيانات الدفع",
      card_removed: "السبب: حُذفت البطاقة",
      merchant_unsupported: "السبب: تعذر الوصول إلى صفحة المتجر",
      checkout_required: "السبب: لم يجهّز الوكيل صفحة الدفع بعد",
      agent_checkout_unavailable: "السبب: جلسة الدفع غير قابلة للنقل",
      merchant_integration_required: "السبب: تكامل الدفع لدى المتجر غير مفعّل",
      invalid_merchant: "السبب: تعذر التحقق من نطاق المتجر",
      cart_failed: "السبب: تعذر تجهيز السلة",
      amount_mismatch: "السبب: تغيّر المبلغ النهائي",
      amount_unavailable: "السبب: تعذر التحقق من الإجمالي",
      out_of_stock: "السبب: المنتج غير متوفر",
      variant_not_found: "السبب: خيار المنتج غير متوفر"
    }
  },
  en: {
    addBubble: "Add your card securely to complete the payment",
    vault: "RePay Secure Vault",
    vaultNote: "Your card details are never shown to the AI agent",
    addCard: "Add a payment card",
    confirm: "Confirm payment",
    success: "Payment successful",
    rejected: "Payment declined",
    failed: "Payment could not be completed",
    bank: "Complete bank verification",
    cvv: "Enter the card security code",
    saved: "Saved cards",
    reasons: {
      customer_denied: "Reason: User declined the request",
      customer_rejected: "Reason: User declined the request",
      expired: "Reason: The request expired",
      checkout_form_not_found: "Reason: The checkout page has no card form",
      bank_declined: "Reason: The bank declined the payment",
      fill_error: "Reason: Card details could not be filled",
      merchant_error: "Reason: The merchant checkout could not be completed",
      fill_failed: "Reason: Card details could not be filled",
      card_removed: "Reason: The card was removed",
      merchant_unsupported: "Reason: The merchant page could not be reached",
      checkout_required: "Reason: The agent has not prepared checkout",
      agent_checkout_unavailable: "Reason: The checkout session cannot be transferred",
      merchant_integration_required: "Reason: Merchant payment integration is not enabled",
      invalid_merchant: "Reason: The merchant domain could not be verified",
      cart_failed: "Reason: The cart could not be prepared",
      amount_mismatch: "Reason: The final amount changed",
      amount_unavailable: "Reason: The checkout total could not be verified",
      out_of_stock: "Reason: The product is out of stock",
      variant_not_found: "Reason: The product option is unavailable"
    }
  }
};
let locale = (navigator.language || "ar").toLowerCase().startsWith("en") ? "en" : "ar";
let output = window.__REPAY_TOOL_OUTPUT__ || null;
function lang(){ return copy[locale] || copy.ar; }
function applyDir(){
  const rtl = locale !== "en";
  document.documentElement.lang = rtl ? "ar" : "en";
  document.documentElement.dir = rtl ? "rtl" : "ltr";
}
function money(minor){
  const n = Number(minor);
  if (!Number.isFinite(n)) return "";
  return (n / 100).toFixed(2);
}
function amount(minor, svg){
  return `<div class="amount">${svg}<b>${money(minor)}</b></div>`;
}
function hostOf(url){
  try { return new URL(url).host; } catch { return "wallet.repay.sa"; }
}
function openLink(url){
  if (!url) return;
  if (window.openai && typeof window.openai.openExternal === "function") {
    window.openai.openExternal({ href: url, redirectUrl: false });
    return;
  }
  parent.postMessage({ jsonrpc: "2.0", id: Date.now(), method: "ui/open-link", params: { url } }, "*");
}
function reasonText(reason){
  const table = lang().reasons;
  return table[reason] || table.fill_error;
}
function safeWalletUrl(raw, path) {
  if (typeof raw !== "string") return null;
  try {
    const url = new URL(raw);
    return url.origin === "https://wallet.repay.sa" && !url.username && !url.password && url.pathname.startsWith(path) ? url.href : null;
  } catch { return null; }
}
function validAmount(value) { return Number.isSafeInteger(value) && value > 0; }
function render(){
  applyDir();
  const root = document.getElementById("root");
  const t = lang();
  const data = output && typeof output === "object" ? output : null;
  root.innerHTML = "";
  const card = (title, url, showAmount) => {
    if (!url) return;
    root.innerHTML = `<button class="card row" type="button"><div class="copy"><strong>${title}</strong><span>${hostOf(url)}</span></div>${showAmount ? amount(data.amountMinor, SAR) : ""}</button>`;
    root.querySelector("button").onclick = () => openLink(url);
  };
  if (data) {
    const status = data.status || data.error;
    const addUrl = safeWalletUrl(data.addCardUrl, "/cards/add/");
    const needsCard = status === "no_saved_card" || (KIND === "add-card" && Array.isArray(data.cards) && data.cards.length === 0);
    const enableUrl = safeWalletUrl(data.cardsUrl, "/cards/");
    const approvalUrl = safeWalletUrl(data.approvalUrl, "/approval/");
    const actionUrl = safeWalletUrl(data.actionUrl, "/handoff/") || safeWalletUrl(data.fallbackUrl, "/approval/") || safeWalletUrl(data.actionUrl, "/approval/");
    const hasAmount = validAmount(data.amountMinor) && data.currency === "SAR";
    if (needsCard && addUrl) {
      root.innerHTML = `<div class="bubble">${t.addBubble}</div><button class="card preview" type="button"><div class="preview-top"><div class="preview-icons">${MARK}${LOCK}</div><h1>${t.vault}</h1><p>${t.vaultNote}</p></div><div class="preview-foot"><strong>${t.addCard}</strong><span>${hostOf(addUrl)}</span></div></button>`;
      root.querySelector("button").onclick = () => openLink(addUrl);
    } else if (data.error === "agent_purchase_disabled" && enableUrl) {
      card(locale === "ar" ? "فعّل الشراء عبر الوكيل" : "Enable agent purchases", enableUrl, false);
    } else if (KIND !== "add-card") {
      if (status === "pending" && approvalUrl && hasAmount) {
        card(t.confirm, approvalUrl, true);
      } else if (status === "needs_cvv" && approvalUrl && hasAmount) {
        card(t.cvv, approvalUrl, true);
      } else if (status === "needs_customer_action" && actionUrl) {
        const merchantAction = /^merchant_/.test(data.reason || "");
        if (merchantAction) root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${t.failed}</strong></div></div><p class="reason">${reasonText("checkout_required")}</p></div>`;
        else card(t.bank, actionUrl, hasAmount);
      } else if (status === "filled" && hasAmount) {
        root.innerHTML = `<div class="card success row"><div class="lead">${CHECK}<strong>${t.success}</strong></div>${amount(data.amountMinor, SAR_OK)}</div>`;
      } else if (["denied","rejected","declined","failed","expired","merchant_unsupported","checkout_required","agent_checkout_unavailable","merchant_integration_required","invalid_merchant","cart_failed","checkout_form_not_found","amount_mismatch","amount_unavailable","out_of_stock","variant_not_found"].includes(status)) {
        const rejected = ["denied","rejected","declined"].includes(status);
        const title = rejected ? t.rejected : t.failed;
        const reason = data.reason || (rejected ? "customer_denied" : status);
        root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${title}</strong></div>${hasAmount ? amount(data.amountMinor, SAR_NO) : ""}</div><p class="reason">${reasonText(reason)}</p></div>`;
      }
    }
  }
  const height = Math.ceil(document.body.getBoundingClientRect().height);
  parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/size-changed", params: { width: 320, height } }, "*");
}
function takeOutput(result){
  // MCP hosts can deliver structuredContent directly or wrap a JSON text result.
  let value = result;
  for (let i = 0; i < 4 && value; i++) {
    if (typeof value === "string") {
      try { value = JSON.parse(value); } catch { value = null; }
    } else if (value.structuredContent) value = value.structuredContent;
    else if (value.toolOutput) value = value.toolOutput;
    else if (value.result) value = value.result;
    else if (Array.isArray(value.content)) {
      value = value.content.find(c => c.type === "text")?.text || null;
    } else break;
  }
  output = value && typeof value === "object" ? value : null;
  render();
}
window.addEventListener("message", (event) => {
  const msg = event.data;
  if (!msg || msg.jsonrpc !== "2.0") return;
  if (msg.id === 1 && msg.result) {
    const next = msg.result.hostContext && msg.result.hostContext.locale;
    if (next) locale = String(next).toLowerCase().startsWith("en") ? "en" : "ar";
    parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/initialized", params: {} }, "*");
    render();
  }
  if (msg.method === "ui/notifications/tool-result") takeOutput(msg.params);
  if (msg.method === "ui/notifications/host-context-changed" && msg.params && msg.params.locale) {
    locale = String(msg.params.locale).toLowerCase().startsWith("en") ? "en" : "ar";
    render();
  }
});
window.addEventListener("openai:set_globals", () => {
  if (window.openai && window.openai.locale) locale = String(window.openai.locale).toLowerCase().startsWith("en") ? "en" : "ar";
  if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
  else render();
});
if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
else render();
parent.postMessage({ jsonrpc: "2.0", id: 1, method: "ui/initialize", params: { appCapabilities: { availableDisplayModes: ["inline"] } } }, "*");
</script>
</body>
</html>

""";

    private const string StatusHtml = """
<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>RePay</title>
<style>
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Medium.otf") format("opentype");font-weight:500;font-display:swap}
@font-face{font-family:Tajarib;src:url("https://wallet.repay.sa/assets/fonts/Tajarib_Typeface_Bold.otf") format("opentype");font-weight:700;font-display:swap}
*{box-sizing:border-box}
html,body{margin:0;padding:0;background:transparent;font-family:Tajarib,-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;color:#1d1d1f}
.wrap{width:320px;max-width:100%}
.bubble{background:#f5f5f7;border-radius:22px;padding:22px 14px;margin:0 0 12px;font-size:15px;font-weight:500;line-height:20px}
.card{width:320px;max-width:100%;border:0;padding:0;border-radius:22px;overflow:hidden;text-align:start;font:inherit;color:inherit;display:block;background:#e6f2ff}
button.card{cursor:pointer}
.preview-top{background:#e6f2ff;height:132px;padding:15px 14px 0;position:relative}
.preview-icons{display:flex;justify-content:space-between;align-items:flex-start}
.preview-icons svg{display:block}
.preview h1{margin:12px 0 0;font-size:21px;font-weight:700;line-height:normal}
.preview p{margin:8px 0 0;font-size:14px;font-weight:500;line-height:normal}
.preview-foot{background:#f5f5f7;height:66px;padding:13px 14px 0}
.preview-foot strong{display:block;font-size:16px;font-weight:700}
.preview-foot span{display:block;margin-top:6px;color:#7a7a7a;font-size:13px;font-weight:500}
.row{height:76px;padding:13px 14px;display:flex;align-items:center;justify-content:space-between;gap:8px}
.row .copy strong{display:block;font-size:17px;font-weight:700;line-height:normal}
.row .copy span{display:block;margin-top:5px;color:#596b7c;font-size:13px;font-weight:500}
.amount{display:flex;align-items:center;gap:4px;direction:ltr;font-size:17px;font-weight:700;white-space:nowrap}
.amount svg{display:block;width:13.018px;height:14.465px}
.success{background:#b9f2c4;color:#16452a}
.reject{background:#ffa7bc;color:#641c32;height:102px;padding:11px 14px 12px}
.reject .row{height:auto;padding:0}
.success .lead,.reject .lead{display:flex;align-items:center;gap:8px;min-width:0}
.success .lead svg,.reject .lead svg{width:32px;height:32px;flex:none}
.success strong,.reject strong{font-size:17px;font-weight:700}
.reason{margin:16px 0 0;font-size:13px;font-weight:500;line-height:normal}
.cards{background:#f5f5f7;border-radius:22px;padding:14px}
.cards div{font-size:15px;font-weight:500;padding:6px 0}
</style>
</head>
<body>
<div class="wrap" id="root"></div>
<script>
const KIND = "status";
const MARK = `<svg width="29" height="27.8927" viewBox="0 0 29 27.8927" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="RePay mark" clip-path="url(#clip0_0_9)">
<path id="Vector" d="M17.3898 0H2.20763C0.988906 0 0.000931589 0.987975 0.000931589 2.2067V25.686C0.000931589 26.9048 0.988906 27.8927 2.20763 27.8927H17.3898C18.6085 27.8927 19.5965 26.9048 19.5965 25.686V2.2067C19.5965 0.987975 18.6085 0 17.3898 0Z" fill="#2D323A"/>
<path id="Vector_2" d="M17.2131 20.3017C22.673 20.3017 27.0991 15.757 27.0991 10.1508C27.0991 4.54468 22.673 0 17.2131 0C11.7532 0 7.32707 4.54468 7.32707 10.1508C7.32707 15.757 11.7532 20.3017 17.2131 20.3017Z" fill="#2D323A"/>
<path id="Vector_3" d="M20.1701 18.6258L28.9992 27.8278H11.341L20.1701 18.6258Z" fill="#2D323A"/>
<path id="Vector_4" d="M14.8386 13.0112L20.3425 18.5146C20.885 19.0575 20.885 19.9375 20.3425 20.4804L14.8657 25.9571C13.9909 26.8316 12.4958 26.2146 12.4926 24.978L12.4659 13.9973C12.4632 12.7574 13.9619 12.134 14.8386 13.0112Z" fill="#E6F2FF"/>
</g>
<defs>
<clipPath id="clip0_0_9">
<rect width="29" height="27.8927" fill="white"/>
</clipPath>
</defs>
</svg>`;
const LOCK = `<svg width="30" height="30" viewBox="0 0 30 30" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Secure vault / Lock icon">
<path id="Vector" d="M9.75 13.75H20.25C22.183 13.75 23.75 15.317 23.75 17.25V22.125C23.75 24.058 22.183 25.625 20.25 25.625H9.75C7.817 25.625 6.25 24.058 6.25 22.125V17.25C6.25 15.317 7.817 13.75 9.75 13.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_2" d="M10 13.75V10C10 8.67392 10.5268 7.40215 11.4645 6.46447C12.4021 5.52678 13.6739 5 15 5C16.3261 5 17.5979 5.52678 18.5355 6.46447C19.4732 7.40215 20 8.67392 20 10V13.75" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_3" d="M16.625 18.75C16.625 19.6475 15.8975 20.375 15 20.375C14.1025 20.375 13.375 19.6475 13.375 18.75C13.375 17.8525 14.1025 17.125 15 17.125C15.8975 17.125 16.625 17.8525 16.625 18.75Z" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
<path id="Vector_4" d="M15 20.375V22.875" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" stroke="#1D1D1F"/>
</g>
</svg>`;
const SAR = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="black"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="black"/>
</g>
</svg>`;
const SAR_OK = `<svg width="13.0179" height="14.4647" viewBox="0 0 13.0179 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10199 12.8141C7.86969 13.3262 7.71613 13.8819 7.65731 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.0179 11.7753L8.10199 12.8141Z" fill="#16452A"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#16452A"/>
</g>
</svg>`;
const SAR_NO = `<svg width="13.018" height="14.4647" viewBox="0 0 13.018 14.4647" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Group 293">
<path id="Vector" d="M8.10202 12.8141C7.86972 13.3262 7.71617 13.8819 7.65734 14.4647L12.5733 13.4258C12.8056 12.9138 12.959 12.358 13.018 11.7753L8.10202 12.8141Z" fill="#641C32"/>
<path id="Vector_2" d="M12.5732 10.313C12.8055 9.801 12.959 9.24517 13.0179 8.66241L9.18849 9.47209V7.91559L12.5731 7.20054C12.8054 6.68858 12.9589 6.13275 13.0177 5.54998L9.18837 6.35897V0.761327C8.6016 1.08886 8.08049 1.52484 7.65688 2.03911V6.6827L6.12539 7.00632V0C5.53862 0.327418 5.0175 0.763514 4.5939 1.27778V7.32983L1.16718 8.05374C0.934876 8.5657 0.781206 9.12153 0.722262 9.7043L4.5939 8.88633V10.8465L0.444683 11.723C0.212382 12.235 0.0588278 12.7908 0 13.3736L4.34307 12.456C4.69661 12.3829 5.00048 12.1751 5.19804 11.8892L5.99453 10.7152V10.715C6.07722 10.5935 6.12539 10.4471 6.12539 10.2894V8.56271L7.65688 8.23909V11.3521L12.5731 10.3127L12.5732 10.313Z" fill="#641C32"/>
</g>
</svg>`;
const CHECK = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Green check">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66667 23.3639 2.66667 16.0001C2.66667 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
<path id="Vector_2" d="M12 15.9999L14.6667 18.6665L20 13.3332" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#177342"/>
</g>
</svg>`;
const CROSS = `<svg width="32" height="32" viewBox="0 0 32 32" fill="none" xmlns="http://www.w3.org/2000/svg">
<g id="Red cross">
<path id="Vector" d="M29.3333 16.0001C29.3333 23.3639 23.3638 29.3335 16 29.3335C8.6362 29.3335 2.66666 23.3639 2.66666 16.0001C2.66666 8.63633 8.6362 2.6668 16 2.6668C23.3638 2.6668 29.3333 8.63633 29.3333 16.0001Z" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_2" d="M20 12L12 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
<path id="Vector_3" d="M12 12L20 20" stroke-width="1.33333" stroke-linecap="round" stroke-linejoin="round" stroke="#A52649"/>
</g>
</svg>`;
const copy = {
  ar: {
    addBubble: "أضف بطاقتك من الرابط الآمن لإكمال الطلب",
    vault: "خزنة ري باي الآمنة",
    vaultNote: "لا تظهر بيانات بطاقتك لوكيل الذكاء الاصطناعي",
    addCard: "إضافة بطاقة بنكية",
    confirm: "تأكيد عملية الدفع",
    success: "تم الدفع بنجاح",
    rejected: "تم رفض الدفع",
    failed: "تعذر إكمال الدفع",
    bank: "أكمل تحقق البنك",
    cvv: "أدخل رمز البطاقة",
    saved: "البطاقات المحفوظة",
    reasons: {
      customer_denied: "السبب: رفض المستخدم الموافقة",
      customer_rejected: "السبب: رفض المستخدم الموافقة",
      expired: "السبب: انتهت صلاحية الطلب",
      checkout_form_not_found: "السبب: صفحة الدفع لا تحتوي على نموذج بطاقة",
      bank_declined: "السبب: رفض البنك العملية",
      fill_error: "السبب: تعذر تعبئة بيانات الدفع",
      merchant_error: "السبب: تعذر إكمال الدفع لدى التاجر",
      fill_failed: "السبب: تعذر تعبئة بيانات الدفع",
      card_removed: "السبب: حُذفت البطاقة",
      merchant_unsupported: "السبب: تعذر الوصول إلى صفحة المتجر",
      checkout_required: "السبب: لم يجهّز الوكيل صفحة الدفع بعد",
      agent_checkout_unavailable: "السبب: جلسة الدفع غير قابلة للنقل",
      merchant_integration_required: "السبب: تكامل الدفع لدى المتجر غير مفعّل",
      invalid_merchant: "السبب: تعذر التحقق من نطاق المتجر",
      cart_failed: "السبب: تعذر تجهيز السلة",
      amount_mismatch: "السبب: تغيّر المبلغ النهائي",
      amount_unavailable: "السبب: تعذر التحقق من الإجمالي",
      out_of_stock: "السبب: المنتج غير متوفر",
      variant_not_found: "السبب: خيار المنتج غير متوفر"
    }
  },
  en: {
    addBubble: "Add your card securely to complete the payment",
    vault: "RePay Secure Vault",
    vaultNote: "Your card details are never shown to the AI agent",
    addCard: "Add a payment card",
    confirm: "Confirm payment",
    success: "Payment successful",
    rejected: "Payment declined",
    failed: "Payment could not be completed",
    bank: "Complete bank verification",
    cvv: "Enter the card security code",
    saved: "Saved cards",
    reasons: {
      customer_denied: "Reason: User declined the request",
      customer_rejected: "Reason: User declined the request",
      expired: "Reason: The request expired",
      checkout_form_not_found: "Reason: The checkout page has no card form",
      bank_declined: "Reason: The bank declined the payment",
      fill_error: "Reason: Card details could not be filled",
      merchant_error: "Reason: The merchant checkout could not be completed",
      fill_failed: "Reason: Card details could not be filled",
      card_removed: "Reason: The card was removed",
      merchant_unsupported: "Reason: The merchant page could not be reached",
      checkout_required: "Reason: The agent has not prepared checkout",
      agent_checkout_unavailable: "Reason: The checkout session cannot be transferred",
      merchant_integration_required: "Reason: Merchant payment integration is not enabled",
      invalid_merchant: "Reason: The merchant domain could not be verified",
      cart_failed: "Reason: The cart could not be prepared",
      amount_mismatch: "Reason: The final amount changed",
      amount_unavailable: "Reason: The checkout total could not be verified",
      out_of_stock: "Reason: The product is out of stock",
      variant_not_found: "Reason: The product option is unavailable"
    }
  }
};
let locale = (navigator.language || "ar").toLowerCase().startsWith("en") ? "en" : "ar";
let output = window.__REPAY_TOOL_OUTPUT__ || null;
function lang(){ return copy[locale] || copy.ar; }
function applyDir(){
  const rtl = locale !== "en";
  document.documentElement.lang = rtl ? "ar" : "en";
  document.documentElement.dir = rtl ? "rtl" : "ltr";
}
function money(minor){
  const n = Number(minor);
  if (!Number.isFinite(n)) return "";
  return (n / 100).toFixed(2);
}
function amount(minor, svg){
  return `<div class="amount">${svg}<b>${money(minor)}</b></div>`;
}
function hostOf(url){
  try { return new URL(url).host; } catch { return "wallet.repay.sa"; }
}
function openLink(url){
  if (!url) return;
  if (window.openai && typeof window.openai.openExternal === "function") {
    window.openai.openExternal({ href: url, redirectUrl: false });
    return;
  }
  parent.postMessage({ jsonrpc: "2.0", id: Date.now(), method: "ui/open-link", params: { url } }, "*");
}
function reasonText(reason){
  const table = lang().reasons;
  return table[reason] || table.fill_error;
}
function safeWalletUrl(raw, path) {
  if (typeof raw !== "string") return null;
  try {
    const url = new URL(raw);
    return url.origin === "https://wallet.repay.sa" && !url.username && !url.password && url.pathname.startsWith(path) ? url.href : null;
  } catch { return null; }
}
function validAmount(value) { return Number.isSafeInteger(value) && value > 0; }
function render(){
  applyDir();
  const root = document.getElementById("root");
  const t = lang();
  const data = output && typeof output === "object" ? output : null;
  root.innerHTML = "";
  const card = (title, url, showAmount) => {
    if (!url) return;
    root.innerHTML = `<button class="card row" type="button"><div class="copy"><strong>${title}</strong><span>${hostOf(url)}</span></div>${showAmount ? amount(data.amountMinor, SAR) : ""}</button>`;
    root.querySelector("button").onclick = () => openLink(url);
  };
  if (data) {
    const status = data.status || data.error;
    const addUrl = safeWalletUrl(data.addCardUrl, "/cards/add/");
    const needsCard = status === "no_saved_card" || (KIND === "add-card" && Array.isArray(data.cards) && data.cards.length === 0);
    const enableUrl = safeWalletUrl(data.cardsUrl, "/cards/");
    const approvalUrl = safeWalletUrl(data.approvalUrl, "/approval/");
    const actionUrl = safeWalletUrl(data.actionUrl, "/handoff/") || safeWalletUrl(data.fallbackUrl, "/approval/") || safeWalletUrl(data.actionUrl, "/approval/");
    const hasAmount = validAmount(data.amountMinor) && data.currency === "SAR";
    if (needsCard && addUrl) {
      root.innerHTML = `<div class="bubble">${t.addBubble}</div><button class="card preview" type="button"><div class="preview-top"><div class="preview-icons">${MARK}${LOCK}</div><h1>${t.vault}</h1><p>${t.vaultNote}</p></div><div class="preview-foot"><strong>${t.addCard}</strong><span>${hostOf(addUrl)}</span></div></button>`;
      root.querySelector("button").onclick = () => openLink(addUrl);
    } else if (data.error === "agent_purchase_disabled" && enableUrl) {
      card(locale === "ar" ? "فعّل الشراء عبر الوكيل" : "Enable agent purchases", enableUrl, false);
    } else if (KIND !== "add-card") {
      if (status === "pending" && approvalUrl && hasAmount) {
        card(t.confirm, approvalUrl, true);
      } else if (status === "needs_cvv" && approvalUrl && hasAmount) {
        card(t.cvv, approvalUrl, true);
      } else if (status === "needs_customer_action" && actionUrl) {
        const merchantAction = /^merchant_/.test(data.reason || "");
        if (merchantAction) root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${t.failed}</strong></div></div><p class="reason">${reasonText("checkout_required")}</p></div>`;
        else card(t.bank, actionUrl, hasAmount);
      } else if (status === "filled" && hasAmount) {
        root.innerHTML = `<div class="card success row"><div class="lead">${CHECK}<strong>${t.success}</strong></div>${amount(data.amountMinor, SAR_OK)}</div>`;
      } else if (["denied","rejected","declined","failed","expired","merchant_unsupported","checkout_required","agent_checkout_unavailable","merchant_integration_required","invalid_merchant","cart_failed","checkout_form_not_found","amount_mismatch","amount_unavailable","out_of_stock","variant_not_found"].includes(status)) {
        const rejected = ["denied","rejected","declined"].includes(status);
        const title = rejected ? t.rejected : t.failed;
        const reason = data.reason || (rejected ? "customer_denied" : status);
        root.innerHTML = `<div class="card reject"><div class="row"><div class="lead">${CROSS}<strong>${title}</strong></div>${hasAmount ? amount(data.amountMinor, SAR_NO) : ""}</div><p class="reason">${reasonText(reason)}</p></div>`;
      }
    }
  }
  const height = Math.ceil(document.body.getBoundingClientRect().height);
  parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/size-changed", params: { width: 320, height } }, "*");
}
function takeOutput(result){
  // MCP hosts can deliver structuredContent directly or wrap a JSON text result.
  let value = result;
  for (let i = 0; i < 4 && value; i++) {
    if (typeof value === "string") {
      try { value = JSON.parse(value); } catch { value = null; }
    } else if (value.structuredContent) value = value.structuredContent;
    else if (value.toolOutput) value = value.toolOutput;
    else if (value.result) value = value.result;
    else if (Array.isArray(value.content)) {
      value = value.content.find(c => c.type === "text")?.text || null;
    } else break;
  }
  output = value && typeof value === "object" ? value : null;
  render();
}
window.addEventListener("message", (event) => {
  const msg = event.data;
  if (!msg || msg.jsonrpc !== "2.0") return;
  if (msg.id === 1 && msg.result) {
    const next = msg.result.hostContext && msg.result.hostContext.locale;
    if (next) locale = String(next).toLowerCase().startsWith("en") ? "en" : "ar";
    parent.postMessage({ jsonrpc: "2.0", method: "ui/notifications/initialized", params: {} }, "*");
    render();
  }
  if (msg.method === "ui/notifications/tool-result") takeOutput(msg.params);
  if (msg.method === "ui/notifications/host-context-changed" && msg.params && msg.params.locale) {
    locale = String(msg.params.locale).toLowerCase().startsWith("en") ? "en" : "ar";
    render();
  }
});
window.addEventListener("openai:set_globals", () => {
  if (window.openai && window.openai.locale) locale = String(window.openai.locale).toLowerCase().startsWith("en") ? "en" : "ar";
  if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
  else render();
});
if (window.openai && window.openai.toolOutput) takeOutput(window.openai.toolOutput);
else render();
parent.postMessage({ jsonrpc: "2.0", id: 1, method: "ui/initialize", params: { appCapabilities: { availableDisplayModes: ["inline"] } } }, "*");
</script>
</body>
</html>

""";

    public static object[] Resources() =>
    [
        Listing(AddCardUri, "add_card", "Secure RePay link for adding a payment card."),
        Listing(ConfirmUri, "confirm_payment", "Confirm a wallet payment on wallet.repay.sa."),
        Listing(StatusUri, "payment_status", "Payment success, rejection, or bank verification.")
    ];

    public static object? Read(string? uri) => uri switch
    {
        AddCardUri => Content(AddCardUri, AddCardHtml),
        ConfirmUri => Content(ConfirmUri, ConfirmHtml),
        StatusUri => Content(StatusUri, StatusHtml),
        _ => null
    };

    public static Dictionary<string, object?> ToolMeta(string uri) => new()
    {
        ["ui"] = new Dictionary<string, object?> { ["resourceUri"] = uri, ["visibility"] = new[] { "model", "app" } },
        ["openai/outputTemplate"] = uri,
        ["openai/widgetAccessible"] = true,
        ["openai/visibility"] = "public"
    };

    private static object Listing(string uri, string name, string description) => new Dictionary<string, object?>
    {
        ["uri"] = uri,
        ["name"] = name,
        ["description"] = description,
        ["mimeType"] = MimeType,
        ["_meta"] = ResourceMeta()
    };

    private static object Content(string uri, string html) => new Dictionary<string, object?>
    {
        ["contents"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["uri"] = uri,
                ["mimeType"] = MimeType,
                ["text"] = html,
                ["_meta"] = ResourceMeta()
            }
        }
    };

    private static Dictionary<string, object?> ResourceMeta() => new()
    {
        ["ui"] = new Dictionary<string, object?>
        {
            ["csp"] = new Dictionary<string, object?>
            {
                ["connectDomains"] = Array.Empty<string>(),
                ["resourceDomains"] = new[] { "https://wallet.repay.sa" },
                ["frameDomains"] = Array.Empty<string>()
            },
            ["prefersBorder"] = false
        },
        ["openai/widgetPrefersBorder"] = false,
        ["openai/widgetCSP"] = new Dictionary<string, object?>
        {
            ["connect_domains"] = Array.Empty<string>(),
            ["resource_domains"] = new[] { "https://wallet.repay.sa" },
            ["redirect_domains"] = new[] { "https://wallet.repay.sa" }
        },
        ["openai/widgetDomain"] = "https://wallet.repay.sa"
    };
}
