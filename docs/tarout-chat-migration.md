# WhatsApp chat storage migration

The gateway uses PostgreSQL for conversation state, durable webhook retries and transfer reviews. Keep the current callback and source database active during preparation.

## Prepare

1. Provision a dedicated database and a least-privilege application role. If using a shared database, have a database administrator create the `repay_chat` schema and a dedicated role limited to that schema. A search path alone does not enforce access control. Do not give the gateway wallet owner credentials. Review existing PUBLIC grants and verify the role cannot read wallet tables.
2. Back up the source. Obtain a read-only source connection and a target migration connection authorized to create objects only in the chat schema. Store credentials in the deployment secret manager. Never put them in Git, command arguments or logs.
3. Set `MIGRATION_SOURCE` and `MIGRATION_TARGET` in a trusted process environment. Run `dotnet run --project tools/ConversationMigration` for counts only. The tool uses a read-only source transaction.
4. During a controlled pause in incoming processing, take a final backup and run the same command with `-- --apply`. The copy is transactional on the target and preserves existing target rows on conflict. Reconcile counts and any conflicts before switching. The tool does not delete source data. Pending webhook items require review to prevent duplicate delivery.
5. Configure the gateway's `RePay__DatabaseConnectionString` with its dedicated role, `RePay__DatabaseSchema=repay_chat` and `RePay__RequireDurableDatabase=true`. Keep existing Meta and agent tokens unchanged. Verify startup, database persistence after restart, agent authentication and a signed webhook with a test account.
6. Switch the Meta callback only after verifying a single reply, delivery status, context persistence and review links. Retain the old service and backup for rollback. If rolling back, reconcile messages accepted by the new service before resuming the old one.

## Limitations

The utility copies the four named tables only. It does not provision roles, grant privileges, reconcile conflicting rows or synchronize concurrent writes. Do not run `--apply` against an active target without a reviewed cutover plan. Test the utility on a restored copy first.
