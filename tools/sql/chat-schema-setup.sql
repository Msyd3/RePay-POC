-- Owner-run. Supply psql -v chat_role=actual_login.
-- Review the privilege audit first. Does not change wallet table grants.
-- A shared database requires a separate review of PUBLIC and inherited grants.
BEGIN;
CREATE SCHEMA IF NOT EXISTS repay_chat;
REVOKE ALL ON SCHEMA repay_chat FROM PUBLIC;
CREATE TABLE IF NOT EXISTS repay_chat.repay_conversations (phone TEXT PRIMARY KEY, state TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS repay_chat.repay_user_identities (user_id TEXT PRIMARY KEY, phone TEXT NOT NULL UNIQUE, created_at TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS repay_chat.repay_webhook_inbox (
 id TEXT PRIMARY KEY, payload TEXT, status TEXT NOT NULL, attempts INTEGER NOT NULL,
 available_at TEXT NOT NULL, created_at TEXT NOT NULL, lease_until TEXT, last_error TEXT);
CREATE INDEX IF NOT EXISTS repay_webhook_inbox_due ON repay_chat.repay_webhook_inbox(status,available_at,created_at);
CREATE TABLE IF NOT EXISTS repay_chat.repay_transfer_reviews (id TEXT PRIMARY KEY, payload TEXT NOT NULL, expires_at TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS repay_transfer_reviews_expiry ON repay_chat.repay_transfer_reviews(expires_at);
CREATE TABLE IF NOT EXISTS repay_chat.repay_transfer_demo_notifications (id TEXT PRIMARY KEY);
GRANT USAGE ON SCHEMA repay_chat TO :"chat_role";
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA repay_chat TO :"chat_role";
COMMIT;
-- Audit effective privileges after setup. Do not assume schema isolation
-- prevents access to public tables granted through PUBLIC or inherited roles.
