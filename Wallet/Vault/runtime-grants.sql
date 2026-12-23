-- Apply ONLY in the dedicated RePay vault database after migrate-only completes.
-- Run as the schema owner/admin via psql -v vault_runtime_role=ROLE.
-- ROLE must be a new, dedicated LOGIN role; passwords are provisioned separately.
\set ON_ERROR_STOP on
BEGIN;
REVOKE ALL ON SCHEMA repay_vault FROM PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA repay_vault FROM PUBLIC;
REVOKE ALL ON SCHEMA repay_vault FROM :"vault_runtime_role";
REVOKE ALL ON ALL TABLES IN SCHEMA repay_vault FROM :"vault_runtime_role";
GRANT USAGE ON SCHEMA repay_vault TO :"vault_runtime_role";
GRANT SELECT, INSERT, UPDATE ON repay_vault.owners TO :"vault_runtime_role";
GRANT SELECT, INSERT, UPDATE, DELETE ON repay_vault.cards TO :"vault_runtime_role";
GRANT INSERT ON repay_vault.audit TO :"vault_runtime_role";
GRANT SELECT, INSERT, DELETE ON repay_vault.bridge_nonces TO :"vault_runtime_role";
COMMIT;
-- Startup additionally rejects inherited broad privileges or schema ownership.
-- The database admin must grant CONNECT to this role if not already permitted.
