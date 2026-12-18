# Service review and merchant execution boundary

This release is **read-only review + merchant handoff**, not delegated booking, checkout or payment.

Flow:
1. The authenticated channel produces grounded service options; the user explicitly chooses one.
2. The gateway verifies the choice belongs to the currently active options and that its offer has not expired.
3. An immutable read-only snapshot (title, provider domain, public provider link, verified display-only flight details where available) is published with a five-minute maximum TTL, bounded by the original result lifetime.
4. WhatsApp sends a RePay review button. A random 256-bit capability is placed in the URL fragment; the database stores its hash and a purpose-limited owner association. The first navigation loads only the empty review shell. The page looks up a snapshot using a same-origin POST body. It does not expose the identity, history, cards, credentials or capability in the API response. Selecting a new option invalidates the previous link. Forgetting memory or explicitly cancelling a service invalidates the account's outstanding review.
5. The user can continue to the actual provider site. The displayed fare is informational, not a final payable quote. The review link grants no authority to execute anything.

Configure RePay__ServiceReviewBaseUrl to the verified public HTTPS gateway origin; the current deployment defaults to its working Tarout hostname until the custom domain is verified. It is independent of existing wallet and webhook URLs.

No price is invented for results that do not have a validated display price. Do not interpret a search snippet, Google Flights link, displayed estimate, card caption, or model output as a merchant-verified payable quote.
The database change is additive; expired snapshots are rejected on lookup and garbage-collected on subsequent publication. The capability is held in pending outbound state only while the reply is being delivered; it is not copied into semantic chat memory.

## Future live provider contract (not enabled)

A provider adapter must offer a verified merchant/offer ID, final amount in integer minor units, currency, availability, terms, and expiration. A separately authenticated RePay user reviews those exact details and explicitly approves or rejects. The caller must not be the model or a public bearer review link. The execution worker must revalidate merchant, quote version, terms, price, currency, owner, approval, expiry and payment method with the provider, then consume a durable idempotency key and reconcile ambiguous responses before retrying. If anything material changes, invalidate approval and obtain a new one. No bookings or charges should be considered successful until provider confirmation is received.

For real payment, use a supported delegated payment or merchant-hosted checkout provider. Card entry, verification and authentication belong in the provider's secure environment; never in the general chat or the model prompt.
