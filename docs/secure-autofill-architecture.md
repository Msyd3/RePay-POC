# التعبئة الآمنة عبر الوكيل — Secure Agent Autofill Architecture

## ملخص عربي

**القرار المعتمد (محمد، 2026-12-25): طريقة الرابط (VGS) بدون مزود خارجي —
ري باي تبني وتشغّل الخزنة والبروكسي بنفسها.** المستخدم يضيف بطاقته مرة
واحدة عند ري باي داخل بيئة إدخال معزولة، وتنحفظ مشفّرة في خزنة ري باي،
فلا يمر الرقم أو CVV عبر أي وكيل أبدًا.

عند الشراء: الوكيل يطلب موافقة (تاجر + مبلغ + بطاقة مقنّعة)، المستخدم
يوافق داخل المحفظة، فتُصدر ري باي «منحة تعبئة» قصيرة العمر لمرة واحدة
مربوطة بالتاجر والمبلغ والجلسة. مكوّن تعبئة معزول (إضافة متصفح / متصفح
داخل التطبيق / كشف المزود داخل إطار معزول) يستبدل المنحة ويعبّئ حقول
الدفع مباشرة. الوكيل يرى فقط حالة الطلب والإيصال — لا الرقم أبدًا.
الأفضل حيث يدعم المُصدر: رقم افتراضي لمرة واحدة بدل الرقم الحقيقي.

النموذج المعتمد الآن (على طريقة VGS Agent Web Gateway): المستخدم يحفظ
بطاقته عند ري باي، وعند كل عملية شراء بالوكيل يعبّي الوكيل واجهة التاجر
بألياس بديل بنفس صيغة الرقم الحقيقي (Luhn صالح، نفس BIN وآخر ٤)،
والبروكسي الصادر يعترض الإرسال ويبدّل الألياس بالرقم الحقيقي فقط عند
الوجهة المعتمدة. الوكيل ما يطلع على الرقم الحقيقي أبدًا. CVV ما ينحفظ:
يدخله المستخدم وقت الموافقة ويتحول لألياس جلسة مؤقت بنفس الطول.

## Technical design

### PCI boundary
- Card capture: provider hosted fields/iframe (provider origin). PAN/CVV
  go browser → provider only. RePay servers, logs, analytics, and every
  agent context stay out of PCI scope for stored PAN (SAQ-A-style posture,
  to be confirmed with the provider/QSA — not assumed).
- RePay stores: provider token, brand, last4, expiry, agent-enabled flag,
  limits. Never PAN, never CVV (CVV storage post-authorization is
  prohibited under PCI DSS regardless).
- Reveal/fill: provider reveal API or network-token/virtual-card issuance
  consumed by the isolated filler only, over mutually authenticated
  channel, rendered into checkout fields without entering agent context,
  DOM snapshots, screenshots, or tool results. If the agent drives a
  browser, the filler must be a separate trusted component the agent
  cannot read (extension isolated world / in-app browser overlay);
  an agent with raw DOM access to the filled page breaks the guarantee
  and must be excluded or given a redacted view.

### Flow
1. Agent (MCP/API): `create_payment_approval {merchant, amount, currency,
   card_id, session_id}` → `pending`. Agent sees masked card only.
2. User approves in wallet (amount, merchant, card shown; limits checked:
   per-transaction + monthly caps, agent kill-switch).
3. RePay mints autofill grant: random ≥128-bit, stored hashed (SHA-256),
   TTL 2 minutes, single-use, bound to merchant + amount + session.
   Delivered only on the user/filler channel, never to the agent.
4. Filler redeems grant → provider reveal / virtual number → fills
   checkout fields directly. Binding mismatch or expiry burns the grant.
5. Agent polls `get_approval_status` → `filled/declined/expired` receipt.
   Every step audit-logged without PAN.

### VGS Agent Web Gateway model (adopted design)

Reference: VGS, "Agentic Payments with a Merchant User Interface"
(docs.verygoodsecurity.com/agentic-commerce) — agent enters format-
preserving PAN/CVC aliases into the merchant's standard checkout UI,
browser traffic routes through an outbound proxy, and on submission the
proxy intercepts the HTTPS request, reveals the real values, and
forwards to the merchant backend. Mohammed confirmed this is the idea:
card saved with RePay, every agent payment via autofill, agent never
sees the real number.

Adapted to RePay (prototype: `Wallet/Vault/Core/AgentAliasProxy.cs`):
1. Enroll once into the RePay vault (ciphertext only, envelope
   encryption; real-card gate still off until PCI attestation).
2. Agent requests approval (merchant host + amount + masked card).
   User approves in wallet and enters CVC there — CVC is transient:
   encrypted under an ephemeral per-session key in vault memory only,
   zeroed on burn/expiry, never persisted (PCI DSS prohibits stored
   CVV/CVC post-authorization, even encrypted, even with consent).
3. Vault issues session aliases bound to merchant host + amount +
   session, TTL 10 minutes: PAN alias same length, same BIN (first 6)
   + last4, random middle, Luhn-valid; CVC alias same length. Agent
   autofills the merchant UI with aliases only.
4. Outbound proxy intercepts submission: only the Proxy role, only to
   the exact approved host (no wildcards/subdomains), only matching
   amount/session, only once. Any attempt — wrong role/host/amount,
   expired, replay — burns the alias and emits nothing. On success it
   swaps alias → real PAN/CVC over the wire (contiguous and grouped
   forms) and forwards; agent sees only status/receipt.
5. Guardrails RePay must enforce itself (proxy does not): per-tx and
   monthly limits, merchant allowlist policy, kill switch per
   card/agent, audit without PAN/CVC/alias, 3-D Secure challenge
   handed to the user when the issuer demands it.

### Self-hosted proxy vs VGS / Evervault
| | Self-hosted (RePay vault + proxy) | VGS Agent Web Gateway | Evervault Browser Tokens |
|---|---|---|---|
| Card custody | Ciphertext at RePay, keys ours (KMS/HSM) | Aliases at VGS vault | Ciphertext at RePay, keys at Evervault |
| Alias + swap | We build/operate TLS-intercepting proxy + browser config | VGS outbound proxy, format-preserving aliases | Evervault browser proxy, stand-in tokens, hostname allowlist + TTL |
| PCI scope for RePay | **Full**: vault + proxy + key custody in our CDE; QSA attestation (likely L1/L2), segmentation, pen tests, ASV scans | Reduced: VGS is PCI L1; RePay handles aliases only (SAQ scope to confirm) | Reduced: Evervault PCI L1; RePay stores ciphertext only |
| Cost/control | No per-session vendor fee; full control; full liability | Vendor pricing/contract; sandbox tenant + AWG enablement | Platform ~$995/mo + per-session (researched 2026-12-25) |
| Saudi/mada | Ours to prove; data stays in-Kingdom possible | KSA entity + mada BIN support unconfirmed | KSA entity + mada unconfirmed; no Saudi region found |
| Time to real cards | Longest: PCI attestation before first real PAN | Fastest if they onboard us | Fast if Browser Tokens prod access granted |

### PCI implications of operating the proxy ourselves
- The proxy terminates TLS and sees plaintext PAN/CVC in transit:
  it is squarely in the Cardholder Data Environment. So are the vault,
  key management, logging/monitoring of both, and admin access paths.
- Browser side needs a trusted CA/config in the agent browser
  (extension or managed browser profile) — certificate pinning at some
  merchants/PSPs will break interception and must fail closed, never
  fall back to giving the agent the real number.
- Plaintext must never land in proxy logs, traces, error reports, or
  analytics; memory handling, HSM/KMS dual control, network
  segmentation, vulnerability management, and incident response all
  become RePay's attested responsibilities (see card-vault-pci.md).
- SAMA perimeter + PDPL: storing credentials and initiating agent
  payments may be licensed activity; in-Kingdom hosting helps PDPL
  residency but does not remove licensing questions. Counsel + QSA
  before any real card, whichever route is chosen.

## Fallback note — provider options (NOT the chosen path; availability/pricing NOT verified)
Kept only as fallback if self-hosted PCI attestation proves impractical. Primary path is self-hosted, per decision above.
| Route | How it fits | Watch-outs |
|---|---|---|
| Independent vault/tokenization provider (hosted fields + reveal) | Cleanest PCI boundary; provider-agnostic tokens | Reveal-to-checkout support varies; KSA data-residency, mada support unconfirmed |
| PSP tokenization (acquirer/PSP saved-card) | Token usable at that PSP's merchants; 3-D Secure handled | Lock-in; autofill at arbitrary merchants may not be supported |
| Network tokens (Visa/Mastercard token service via provider) | Merchant-bound cryptograms, better approval rates | Needs provider/issuer enablement; mada equivalent unconfirmed |
| Virtual/one-time card issuance (issuer/BaaS) | Strongest: leaked number is worthless after use | Requires issuing partner + SAMA licensing path; mada virtual issuance unconfirmed |

### Open checks before production (do not assume)
- SAMA licensing/partner requirements for storing payment credentials and
  initiating agent payments in KSA; consumer-protection and liability
  allocation for agent-initiated purchases.
- mada: tokenization, hosted-fields, network-token, and virtual-card
  support with any candidate provider; Saudi data-residency (PDPL) and
  NCA controls for the vault/filler.
- 3-D Secure: who presents the challenge when an agent fills checkout,
  and how the user completes it without exposing PAN.
- Merchant terms: autofill must respect merchant/PSP rules; no bypassing
  bot controls. Agent browser isolation proof (redacted DOM/screenshots).
- Provider shortlist with verified KSA/mada capability, pricing, and
  PCI attestation — requires vendor outreach, not web assumptions.

## Prototype in this repo (fixtures only, unpublished, no live route)
- `Wallet/SecureAutofill/SecureAutofillPrototype.cs` — in-memory model:
  fixture-only cards (no API accepts a PAN), masked agent views,
  approval → hashed single-use grant (merchant+amount+session bound,
  2-min TTL, burned on mismatch), filler-role-only redemption, audit log.
- `tests/SecureAutofillChecks.cs` — proves agent views contain no
  PAN/CVV/token/grant, agent cannot redeem, replay/expiry/binding denied.
- `Wallet/Vault/Core/AgentAliasProxy.cs` — VGS-model alias issuance
  (format-preserving, merchant/amount/session/TTL-bound, transient CVC
  alias) + simulated outbound-proxy swap (approved host only, burns on
  any misuse). Checks in `Wallet/Vault/Checks/CardVaultChecks.cs`
  (`--card-vault-only`, 37 checks): alias Luhn/BIN/last4, agent cannot
  swap, wrong host/amount/expiry/replay denied and burned, audit clean.
- Wallet `public/secure-card-entry.html` — isolated entry surface stand-in
  (strict CSP, fixture select, postMessage of masked metadata only),
  to be replaced by provider hosted fields.

## Prototype vs production
Prototype proves the grant/role/binding logic with public test fixtures.
Production (self-hosted, chosen path) additionally requires, all owned
by RePay: PCI DSS attestation via QSA (likely Level 1/2, ROC/AOC)
before first real PAN; HSM/KMS with dual control + key rotation;
CDE network segmentation (vault + TLS-intercepting proxy + admin paths);
TLS interception CA trust installed in the agent browser (managed
profile/extension), failing closed on cert pinning; ASV scans, pen
tests, vuln management, IR plan; 3-D Secure challenge handoff to user;
SAMA licensing perimeter + PDPL confirmation; mada support proof;
persistent encrypted store, rate limits, fraud controls, security
review. No real card may be entered until attestation — real-card
flag stays off.
