#!/usr/bin/env bash
# Invoke in a private scheduled runner, never in a public GitHub Actions job.
# PGHOST, PGDATABASE, PGUSER, PGPASSWORD (or PGPASSFILE), PGSSLROOTCERT are injected.
set -euo pipefail
umask 077
: "${REPAY_BACKUP_SCHEMA:?Set the verified dedicated RePay PostgreSQL schema}"
: "${REPAY_BACKUP_DIR:?Set a private encrypted backup destination}"
: "${REPAY_BACKUP_AGE_RECIPIENT:?Set the public age encryption recipient}"
: "${PGHOST:?Required}"; : "${PGDATABASE:?Required}"; : "${PGUSER:?Required}"
[[ "$REPAY_BACKUP_SCHEMA" =~ ^[a-z][a-z0-9_]{0,62}$ ]] || { echo 'Invalid backup schema' >&2; exit 2; }
[[ "${PGSSLMODE:-}" == verify-full ]] || { echo 'Require verified PostgreSQL TLS' >&2; exit 2; }
command -v pg_dump >/dev/null; command -v age >/dev/null
mkdir -p -- "$REPAY_BACKUP_DIR"
stamp=$(date -u +%Y%m%dT%H%M%SZ)
tmp=$(mktemp "$REPAY_BACKUP_DIR/.repay-$stamp-XXXXXX")
trap 'rm -f -- "$tmp"' EXIT
# Stream directly into encryption: no plaintext database dump on disk.
pg_dump --format=custom --no-owner --no-privileges --schema="$REPAY_BACKUP_SCHEMA" |
  age --recipient "$REPAY_BACKUP_AGE_RECIPIENT" > "$tmp"
[[ -s "$tmp" ]] || { echo 'Backup failed' >&2; exit 1; }
final="$REPAY_BACKUP_DIR/repay-$stamp-$(basename "$tmp" | sed 's/.*-//').pgdump.age"
mv -- "$tmp" "$final"
sha256sum "$final" > "$final.sha256"
echo 'Encrypted backup produced successfully.'
