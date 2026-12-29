using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletDeletionResult(string Status, DateTimeOffset? Deadline=null);
public sealed record WalletErasureClaim(string UserId,string RequestId,string LeaseId);

public sealed partial class ConversationStore
{
    private static readonly TimeSpan DeletionGrace=TimeSpan.FromDays(30);
    private static readonly TimeSpan DeletionAuthFreshness=TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RestoreTokenLifetime=TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ErasureLease=TimeSpan.FromMinutes(15);

    private async Task InitializeWalletDeletionAsync(DbConnection db)
    {
        await using var cmd=db.CreateCommand();
        foreach(var sql in new[]{
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_deletion_requests (user_id TEXT PRIMARY KEY,request_id TEXT NOT NULL UNIQUE,requested_at TEXT NOT NULL,deadline TEXT NOT NULL,lease_id TEXT,lease_until TEXT)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_deletion_due ON {SchemaPrefix}repay_wallet_deletion_requests(deadline,lease_until)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_reauth_proofs (token_hash TEXT PRIMARY KEY,user_id TEXT NOT NULL,expires_at TEXT NOT NULL)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_reauth_owner ON {SchemaPrefix}repay_wallet_reauth_proofs(user_id)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_restore_tokens (token_hash TEXT PRIMARY KEY,user_id TEXT NOT NULL,request_id TEXT NOT NULL,expires_at TEXT NOT NULL)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_restore_owner ON {SchemaPrefix}repay_wallet_restore_tokens(user_id)"
        }){cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync();}
        await AddWalletColumnAsync(db,"repay_wallet_restore_tokens","auth_channel");
    }

    // Every state transition and new approval/OTP session takes the same
    // account-row write lock BEFORE reading deletion state. This is a DB lock
    // across replicas (not a process-local mutex); SQLite serializes writes.
    private async Task<bool> LockWalletAccountAsync(DbConnection db,DbTransaction tx,string userId,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_user_identities SET phone=phone WHERE user_id=@user";
        Add(cmd,"user",userId);return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    private async Task<(string Request,DateTimeOffset Deadline)?> PendingDeletionAsync(DbConnection db,DbTransaction tx,string userId,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"SELECT request_id,deadline FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@user";
        Add(cmd,"user",userId);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?(r.GetString(0),DateTimeOffset.Parse(r.GetString(1))):null;
    }

    private async Task RecordFreshWalletAuthAsync(DbConnection db,DbTransaction tx,string userId,string token,DateTimeOffset now,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_reauth_proofs WHERE expires_at<=@now";
        Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_reauth_proofs(token_hash,user_id,expires_at) VALUES(@token,@user,@expires)";
        Add(cmd,"token",WalletHash(token));Add(cmd,"user",userId);Add(cmd,"expires",WalletTime(now+DeletionAuthFreshness));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Called only AFTER a valid consumed OTP. An unverified pending contact
    // cannot recover an already-deleting identity. A restricted token is
    // stored separately and is never accepted by ReadWalletSessionAsync.
    private async Task<string?> HandleDeletionLoginAsync(DbConnection db,DbTransaction tx,string userId,string token,bool previouslyVerified,string authChannel,DateTimeOffset now,CancellationToken ct)
    {
        if(!await LockWalletAccountAsync(db,tx,userId,ct))return "invalid_challenge";
        var pending=await PendingDeletionAsync(db,tx,userId,ct);
        if(pending is null)return null;
        if(!previouslyVerified)return "invalid_challenge";
        if(pending.Value.Deadline<=now)return "deletion_expired";
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_restore_tokens WHERE expires_at<=@now";
        Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_restore_tokens(token_hash,user_id,request_id,expires_at,auth_channel) VALUES(@token,@user,@request,@expires,@channel)";
        Add(cmd,"token",WalletHash(token));Add(cmd,"user",userId);Add(cmd,"request",pending.Value.Request);Add(cmd,"channel",authChannel);
        Add(cmd,"expires",WalletTime(pending.Value.Deadline<now+RestoreTokenLifetime?pending.Value.Deadline:now+RestoreTokenLifetime));
        await cmd.ExecuteNonQueryAsync(ct);return "deletion_pending";
    }

    public async Task<DateTimeOffset?> ReadWalletRestoreDeadlineAsync(string token,DateTimeOffset now,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT d.deadline FROM {SchemaPrefix}repay_wallet_restore_tokens r
            JOIN {SchemaPrefix}repay_wallet_deletion_requests d ON d.user_id=r.user_id AND d.request_id=r.request_id
            WHERE r.token_hash=@token AND r.expires_at>@now AND d.deadline>@now AND d.lease_id IS NULL
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"now",WalletTime(now));
        return await cmd.ExecuteScalarAsync(ct) is string deadline?DateTimeOffset.Parse(deadline):null;
    }

    public async Task<WalletDeletionResult> RequestWalletDeletionAsync(string token,DateTimeOffset now,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return new("session_expired");
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_sessions WHERE token_hash=@token AND expires_at>@now";
        Add(cmd,"token",WalletHash(token));Add(cmd,"now",WalletTime(now));var user=await cmd.ExecuteScalarAsync(ct) as string;
        if(user is null||!await LockWalletAccountAsync(db,tx,user,ct))return new("session_expired");
        if(await PendingDeletionAsync(db,tx,user,ct) is not null)return new("session_expired");
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            SELECT s.user_id FROM {SchemaPrefix}repay_wallet_sessions s
            JOIN {SchemaPrefix}repay_wallet_session_activity a ON a.token_hash=s.token_hash
            JOIN {SchemaPrefix}repay_wallet_reauth_proofs p ON p.token_hash=s.token_hash AND p.user_id=s.user_id
            WHERE s.token_hash=@token AND s.user_id=@user AND s.expires_at>@now AND a.last_seen>@idle AND p.expires_at>@now AND {WalletSessionProvenancePredicate("s")}
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"user",user);Add(cmd,"now",WalletTime(now));Add(cmd,"idle",WalletTime(now-WalletSecurity.SessionIdleTimeout));
        if(await cmd.ExecuteScalarAsync(ct) is not string)return new("reauthentication_required");
        var deadline=now+DeletionGrace;
        cmd.Parameters.Clear();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_deletion_requests(user_id,request_id,requested_at,deadline) VALUES(@user,@request,@now,@deadline)";
        Add(cmd,"user",user);Add(cmd,"request",Guid.NewGuid().ToString("N"));Add(cmd,"now",WalletTime(now));Add(cmd,"deadline",WalletTime(deadline));
        await cmd.ExecuteNonQueryAsync(ct);
        // Approval status is deliberately not restored by a future login.
        await DeleteOwnerSessionsAsync(db,tx,user,ct);
        cmd.Parameters.Clear();cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_payment_approvals SET status='denied',decided_at=@now WHERE owner_id=@user AND status IN ('pending','approved')";
        Add(cmd,"user",user);Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);return new("deletion_pending",deadline);
    }

    private async Task DeleteOwnerSessionsAsync(DbConnection db,DbTransaction tx,string user,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        foreach(var part in new[]{
            $"repay_wallet_session_activity WHERE token_hash IN (SELECT token_hash FROM {SchemaPrefix}repay_wallet_sessions WHERE user_id=@user)",
            $"repay_wallet_pending_registrations WHERE token_hash IN (SELECT token_hash FROM {SchemaPrefix}repay_wallet_sessions WHERE user_id=@user)",
            "repay_wallet_sessions WHERE user_id=@user",
            "repay_wallet_reauth_proofs WHERE user_id=@user",
            "repay_wallet_restore_tokens WHERE user_id=@user"
        })
        {
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}{part}";Add(cmd,"user",user);await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<WalletDeletionResult> RestoreWalletDeletionAsync(string restrictedToken,string newToken,DateTimeOffset now,bool split,CancellationToken ct)
    {
        if(!ValidWalletToken(restrictedToken)||!ValidWalletToken(newToken)||restrictedToken==newToken)return new("session_expired");
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_restore_tokens WHERE token_hash=@token";
        Add(cmd,"token",WalletHash(restrictedToken));var user=await cmd.ExecuteScalarAsync(ct) as string;
        if(user is null||!await LockWalletAccountAsync(db,tx,user,ct))return new("session_expired");
        var pending=await PendingDeletionAsync(db,tx,user,ct);
        if(pending is null)return new("session_expired");
        if(pending.Value.Deadline<=now)return new("deletion_expired");
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT auth_channel FROM {SchemaPrefix}repay_wallet_restore_tokens WHERE token_hash=@token AND user_id=@user AND expires_at>@now AND request_id=@request";
        Add(cmd,"token",WalletHash(restrictedToken));Add(cmd,"user",user);Add(cmd,"now",WalletTime(now));Add(cmd,"request",pending.Value.Request);
        var authChannel=await cmd.ExecuteScalarAsync(ct) as string;
        if(authChannel!="phone"&&authChannel!="email")return new("session_expired");
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            DELETE FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@user AND deadline>@now AND lease_id IS NULL
            AND request_id IN (SELECT request_id FROM {SchemaPrefix}repay_wallet_restore_tokens WHERE token_hash=@token AND user_id=@user AND expires_at>@now)
            """;
        Add(cmd,"user",user);Add(cmd,"now",WalletTime(now));Add(cmd,"token",WalletHash(restrictedToken));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1)return new("deletion_expired");
        await DeleteOwnerSessionsAsync(db,tx,user,ct);
        cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_sessions(token_hash,user_id,expires_at,auth_channel) VALUES(@token,@user,@expires,@channel)";
        Add(cmd,"token",WalletHash(newToken));Add(cmd,"user",user);Add(cmd,"channel",authChannel);Add(cmd,"expires",WalletTime(now+(split?WalletSecurity.SplitSessionLifetime:WalletSecurity.SessionLifetime)));
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_session_activity(token_hash,last_seen) VALUES(@token,@now)";
        Add(cmd,"token",WalletHash(newToken));Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        await RecordFreshWalletAuthAsync(db,tx,user,newToken,now,ct);
        await tx.CommitAsync(ct);return new("verified");
    }

    // Atomic retryable lease. A late restore cannot race into an erasure:
    // deadline passed and the durable request is still present.
    internal async Task<WalletErasureClaim?> ClaimWalletErasureAsync(DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        var lease=Guid.NewGuid().ToString("N");
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_deletion_requests SET lease_id=@lease,lease_until=@until
            WHERE user_id=(SELECT user_id FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE deadline<=@now
                           AND (lease_until IS NULL OR lease_until<=@now) ORDER BY deadline,user_id LIMIT 1)
              AND deadline<=@now AND (lease_until IS NULL OR lease_until<=@now)
            RETURNING user_id,request_id
            """;
        Add(cmd,"lease",lease);Add(cmd,"until",WalletTime(now+ErasureLease));Add(cmd,"now",WalletTime(now));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?new(r.GetString(0),r.GetString(1),lease):null;
    }

    // This is the final owner-indexed sweep only. The coordinator must have
    // erased cross-user/free-form references, stopped all ingress including
    // WhatsApp and agents, and satisfied vendor/backup/legal requirements
    // before the worker calls this. No general production API calls this.
    internal async Task<bool> CompleteWalletErasureAsync(WalletErasureClaim claim,DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,claim.UserId,ct))return false;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            SELECT request_id FROM {SchemaPrefix}repay_wallet_deletion_requests
            WHERE user_id=@user AND request_id=@request AND lease_id=@lease AND deadline<=@now AND lease_until>@now
            """;
        Add(cmd,"user",claim.UserId);Add(cmd,"request",claim.RequestId);Add(cmd,"lease",claim.LeaseId);Add(cmd,"now",WalletTime(now));
        if(await cmd.ExecuteScalarAsync(ct) is not string)return false;
        await DeleteOwnerSessionsAsync(db,tx,claim.UserId,ct);
        // Canonical and code-verified channel identities only (never a typed
        // pending phone belonging to another person).
        var keys=$"""
            SELECT phone FROM {SchemaPrefix}repay_user_identities WHERE user_id=@user
            UNION SELECT l.phone FROM {SchemaPrefix}repay_wallet_linked_phones l WHERE l.user_id=@user
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_user_identities u WHERE u.phone=l.phone AND u.user_id<>@user)
            UNION SELECT 'email:'||email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL
            """;
        // Subscriptions ship independently; explicit cleanup also covers
        // SQLite deployments where FK enforcement may not be configured.
        foreach(var table in new[]{"repay_wallet_subscriptions","repay_wallet_subscription_search_budget","repay_wallet_test_card_nicknames"})
        {
            cmd.Parameters.Clear();
            cmd.CommandText=db is Npgsql.NpgsqlConnection?"SELECT CASE WHEN to_regclass(@table) IS NULL THEN 0 ELSE 1 END":"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@table";
            Add(cmd,"table",db is Npgsql.NpgsqlConnection?SchemaPrefix+table:table);
            if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))!=1)continue;
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}{table} WHERE user_id=@user";Add(cmd,"user",claim.UserId);await cmd.ExecuteNonQueryAsync(ct);
        }
        var challenges=$"SELECT id FROM {SchemaPrefix}repay_wallet_challenges WHERE phone IN ({keys}) UNION SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges WHERE email IN (SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL)";
        // Materialize IDs before marker deletion; legacy email challenges
        // can have a non-email key.
        var challengeIds=new List<string>();
        cmd.Parameters.Clear();cmd.CommandText=challenges;Add(cmd,"user",claim.UserId);
        await using(var r=await cmd.ExecuteReaderAsync(ct)){while(await r.ReadAsync(ct))challengeIds.Add(r.GetString(0));}
        foreach(var id in challengeIds)
        {
            foreach(var part in new[]{"repay_wallet_sms_acceptances WHERE challenge_id=@id","repay_wallet_email_challenges WHERE challenge_id=@id","repay_wallet_challenges WHERE id=@id"})
            {
                cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}{part}";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        foreach(var part in new[]{
            $"repay_wallet_pending_registrations WHERE email IN (SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL)",
            $"repay_wallet_otp_budget WHERE phone IN ({keys})",
            $"repay_conversations WHERE phone IN ({keys})",
            $"repay_reminders WHERE phone IN ({keys})",
            $"repay_service_reviews WHERE owner IN ({keys})",
            "repay_wallet_test_cards WHERE user_id=@user",
            "repay_wallet_vault_cards WHERE user_id=@user",
            "repay_wallet_vault_payments WHERE owner_id=@user",
            "repay_wallet_agent_grants WHERE user_id=@user",
            "repay_wallet_oauth_tokens WHERE user_id=@user",
            "repay_wallet_agent_connections WHERE user_id=@user",
            "repay_wallet_oauth_auth_requests WHERE user_id=@user",
            "repay_wallet_passkeys WHERE user_id=@user",
            "repay_wallet_webauthn_challenges WHERE user_id=@user",
            "repay_wallet_payment_approvals WHERE owner_id=@user",
            "repay_wallet_audit_events WHERE user_id=@user",
            "repay_wallet_preferences WHERE user_id=@user",
            "repay_wallet_pending_phones WHERE user_id=@user",
            "repay_wallet_linked_phones WHERE user_id=@user",
            "repay_wallet_verified_emails WHERE user_id=@user",
            "repay_wallet_email_recovery WHERE user_id=@user",
            "repay_wallet_contact_emails WHERE user_id=@user",
            "repay_user_public_ids WHERE user_id=@user",
            "repay_user_identities WHERE user_id=@user",
            "repay_wallet_deletion_requests WHERE user_id=@user"
        })
        {
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}{part}";Add(cmd,"user",claim.UserId);await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);return true;
    }
}
