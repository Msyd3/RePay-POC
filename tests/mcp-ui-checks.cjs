"use strict";
const fs = require("node:fs");
const vm = require("node:vm");
const assert = require("node:assert/strict");
const path = require("node:path");
const source = fs.readFileSync(path.join(__dirname, "../Wallet/Mcp/WalletMcpUi.cs"), "utf8");
const scripts = [...source.matchAll(/<script>([\s\S]*?)<\/script>/g)].map(m => m[1]);
assert.equal(scripts.length, 3);
let checks = 0;
function run(script, payload, lang="en-US", initial=false) {
  const root = { innerHTML: "", button: {}, querySelector() { return this.button; } };
  const listeners = {};
  const window = {
    addEventListener(type, cb) { listeners[type] = cb; }
  };
  if (initial) window.openai = { toolOutput: payload };
  const context = {
    URL, console, navigator:{ language:lang }, window,
    document: { documentElement: {}, getElementById: () => root,
      body: { getBoundingClientRect: () => ({height: root.innerHTML ? 76 : 0}) } },
    parent: { postMessage() {} }
  };
  vm.runInNewContext(script, context);
  if (!initial && payload !== undefined)
    listeners.message({ data:{jsonrpc:"2.0",method:"ui/notifications/tool-result",params:payload} });
  return root.innerHTML;
}
const check=(condition,label)=>{assert.ok(condition,label);checks++};
const [add,confirm,status]=scripts;
const wrap = structuredContent => ({ structuredContent });
const approvalUrl="https://wallet.repay.sa/approval/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/";
const addCardUrl="https://wallet.repay.sa/cards/add/";
for(const script of scripts){
  check(run(script,undefined)==="","No widget before tool response arrives");
  check(!run(script,wrap({cards:[{brand:"Visa",last4:"4242",id:"x"}],status:"cards_available"})),"Saved card list does not create an unnecessary widget");
  check(!run(script,wrap({status:"pending",approvalUrl})), "Missing amount cannot show approval");
  check(!run(script,wrap({status:"pending",amountMinor:1250,currency:"SAR",approvalUrl:"https://untrusted.example/approval/"})), "Unknown origin cannot show approval");
}
check(run(add,wrap({status:"no_saved_card",cards:[],addCardUrl})).includes("Add a payment card"),"Explicit no-card state opens add card UI");
check(!run(add,wrap({cards:[]})),"Empty result without a trusted add URL is not an invitation to add a card");
check(run(confirm,wrap({status:"no_saved_card",cards:[],addCardUrl})).includes("Add a payment card"),"Pay can direct a customer with no card to the vault");
check(run(add,wrap({error:"agent_purchase_disabled",cardsUrl:"https://wallet.repay.sa/cards/"})).includes("Enable agent purchases"),"A disabled card prompts enablement, not add card");
check(!run(confirm,wrap({status:"cart_failed",reason:"cart_failed"})).includes("Confirm payment"),"Cart failure cannot display confirmation");
check(!run(confirm,wrap({status:"merchant_unsupported",reason:"merchant_unsupported"})).includes("Confirm payment"),"Merchant failure cannot display confirmation");
check(run(confirm,wrap({error:"checkout_required"})).includes("agent has not prepared checkout")&&!run(confirm,wrap({error:"checkout_required",approvalUrl,amountMinor:1299,currency:"SAR"})).includes("Confirm payment"),"Missing checkout shows a payment-only error rather than an approval");
check(run(confirm,wrap({error:"merchant_integration_required"})).includes("integration is not enabled"),"Unintegrated merchant is shown as such");
const ready={status:"pending",currency:"SAR",amountMinor:1299,approvalUrl};
check(run(confirm,wrap(ready)).includes("12.99")&&run(confirm,wrap(ready)).includes("Confirm payment"),"Valid pending approval displays amount");
check(run(confirm,wrap(ready),"ar-SA",true).includes("تأكيد عملية الدفع"),"OpenAI structured result renders Arabic confirmation");
check(run(confirm,{content:[{type:"text",text:JSON.stringify(ready)}]}).includes("12.99"),"Claude text result fallback uses tool data");
check(!run(confirm,wrap({status:"needs_customer_action",reason:"merchant_login_required",actionUrl:"https://wallet.repay.sa/handoff/aaa/",currency:"SAR",amountMinor:1299})).includes("Confirm payment"),"Store sign-in is a handoff, not approval");
check(run(status,wrap({status:"filled",currency:"SAR",amountMinor:1299})).includes("Payment successful"),"Completed payment displays success");
console.log(`PASS ${checks} MCP widget regression checks`);
