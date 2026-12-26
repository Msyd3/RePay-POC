# Legacy email credential recovery
This change is a staged security migration, not permission to execute a
production migration or to revoke every account session.

* An old contact row is **not** email credential proof. Old backfilled
  verified rows are also not proof, even when a later email login refreshed
  the timestamp. No identity, contact, or credential row is removed or
  reassigned; duplicates remain reserved and require reviewed resolution.
* The only automatic compatibility proof is an exact match between the
  canonical email sentinel identity and its own verified row. That identity
  was originally created through OTP, not a picked legacy phone. Existing
  phone-backed records, including those possibly genuinely verified under
  prior code, are ambiguous without independently reviewable provenance;
  do not infer it from timestamps or generic audit events.
* Email-only login to a reserved unproven address fails with
  `email_reverification_required`; no user or token is returned. Signup
  cannot silently create a duplicate. A currently supported original
  phone holder signs in via OTP, then requests/verifies email from Profile.
  Duplicates cannot be claimed by the earliest row; use a different free
  email or reviewed support recovery. Unsupported phone/contact access
  needs a manual recovery policy, not relaxed authentication.
* Only affected historical accounts (contact without explicit proof, or
  verified row without provenance) are marked. Previous tokens with no
  recorded trusted auth channel are rejected for these accounts; tokens
  cannot revive after later recovery. Other accounts are not logged out.
  The marker survives until account erasure and contains only user ID.
  Existing stale restore tokens must restart the five-minute restoration.
* New proof is written atomically with new email OTP or independent
  original-phone login followed by email OTP; pending typed phone is not
  independent proof for quarantined identities.

## Rollout gate (not performed)
1. Before a production release, stop old application replicas from writing
   during migration (otherwise their old startup can promote more contacts).
   Use a disposable, synthetic staging restore with the real schema and
   restricted roles. Run SQLite and PostgreSQL checks and a wallet client
   flow that displays the recovery reason in both languages.
2. Have the authorized operator review aggregate counts only: old phone
   identities with verified records, old email-sentinel matching records,
   duplicate contact groups, and active sessions of affected identities.
   Review validity/availability of original phone OTP and support recovery;
   never export actual customer contact details or credentials here.
3. Approve targeted effect on affected existing sessions explicitly. Keep
   an encrypted recoverable backup and tested restore plan; observe only
   aggregate recovery/error metrics, and preserve all account identities.
   Roll back only with an equally safe login gate; redeploying the old
   insecure email-login source is not a safe rollback by itself.
4. Ensure updated wallet UI maps recovery status to "Sign in with your
   original mobile number, then verify your email in Profile; contact
   support if you no longer have access." Never imply all historical
   records were compromised or that a code is sufficient proof alone.

## Pending phone distinction
The previous signup UX intentionally allowed a pending typed phone to sign in
and permanently link itself. This is unsafe without account authorization: a
wrong or recycled typed number could enter the independently verified email
holder's account. Pending Saudi mobile login/resend now returns
`phone_verification_required`, and verification of a previously issued
pending-only OTP consumes the challenge but never creates an authenticated
session or credential. A verified email holder can still use the existing
Profile → Activate phone → SMS OTP route. After activation, phone login works.
The original legacy Saudi phone OTP flow stays unchanged. Existing non-Saudi
legacy identities cannot use the Saudi-only phone login normalizer; if any
are affected, establish an independently verified support recovery process
or trustworthy provider capability before deploying the migration. Do not
re-enable unverified email login to avoid lockouts.

This pending guard prevents new privilege assignment from pending-only OTPs.
Previously established linked-phone rows are preserved, not silently revoked:
historical proof of whether a particular phone was linked by an independently
authenticated profile versus the previous pending-login flow is not encoded in
those rows. Review any suspected historical mislink through an independent
support process; do not infer abuse or trust from a timestamp.
