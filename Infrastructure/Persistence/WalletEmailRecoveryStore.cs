using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

public sealed partial class ConversationStore
{
    // A historical phone-backed account's old "verified" flag has ambiguous
    // provenance: the old backfill could insert it or a later email-only
    // login could refresh its timestamp. Never infer proof from those dates.
    // The email sentinel, however, was only created by the email OTP path;
    // matching its original canonical credential does not select a different
    // phone identity. All other historical rows require phone + email OTP.
    private async Task InitializeWalletEmailRecoveryAsync(DbConnection db)
    {
        await AddWalletColumnAsync(db,"repay_wallet_verified_emails","proof_kind");
        await AddWalletColumnAsync(db,"repay_wallet_sessions","auth_channel");
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_email_recovery (user_id TEXT PRIMARY KEY,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_verified_emails AS v SET proof_kind='email_identity'
            WHERE proof_kind IS NULL AND EXISTS (
                SELECT 1 FROM {SchemaPrefix}repay_user_identities u
                WHERE u.user_id=v.user_id
                  AND u.phone='email:'||v.email)
            """;
        await cmd.ExecuteNonQueryAsync();
        // The marker is intentionally permanent while the account exists.
        // Pre-migration sessions of these accounts stay blocked even AFTER
        // recovery, so a possibly compromised token cannot become valid again.
        // Leave all identities, credentials, contacts and sessions intact.
        cmd.CommandText=$"""
            INSERT INTO {SchemaPrefix}repay_wallet_email_recovery(user_id)
            SELECT user_id FROM {SchemaPrefix}repay_wallet_verified_emails WHERE proof_kind IS NULL
            UNION
            SELECT e.user_id FROM {SchemaPrefix}repay_wallet_contact_emails e
            WHERE NOT EXISTS (
                SELECT 1 FROM {SchemaPrefix}repay_wallet_verified_emails v
                WHERE v.user_id=e.user_id AND v.proof_kind IS NOT NULL)
            ON CONFLICT DO NOTHING
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText=$"SELECT COUNT(*) FROM {SchemaPrefix}repay_wallet_email_recovery";
        var count=Convert.ToInt64(await cmd.ExecuteScalarAsync()??0);
        if(count>0)Console.WriteLine($"WARNING wallet email migration: {count} historical account(s) require provenance-aware sessions; no account merged or deleted.");
    }

    private async Task AddWalletColumnAsync(DbConnection db,string table,string column)
    {
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"ALTER TABLE {SchemaPrefix}{table} ADD COLUMN {column} TEXT";
        try{await cmd.ExecuteNonQueryAsync();}
        catch(Npgsql.PostgresException ex) when(ex.SqlState=="42701"){}
        catch(Microsoft.Data.Sqlite.SqliteException ex) when(ex.SqliteErrorCode==1&&ex.Message.Contains("duplicate column name",StringComparison.OrdinalIgnoreCase)){}
    }

    private string WalletSessionProvenancePredicate(string alias)=>
        $"({alias}.auth_channel IN ('phone','email') OR NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_email_recovery r WHERE r.user_id={alias}.user_id))";

    // Separate reservations (duplicate / recovery UX) from account
    // identification. No arbitrary oldest contact is ever returned.
    public async Task<bool> WalletEmailReservedAsync(string email,string? excludeUserId,CancellationToken ct)
    {
        var canonical=CanonicalEmail(email);if(canonical is null)return false;
        await using var db=CreateConnection();await db.OpenAsync(ct);
        return await WalletEmailReservedAsync(db,null,canonical,excludeUserId,ct);
    }

    private async Task<bool> WalletEmailReservedAsync(DbConnection db,DbTransaction? tx,string canonical,string? excludeUserId,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        var exclude=excludeUserId is null?"":" AND user_id<>@user";
        cmd.CommandText=$"""
            SELECT user_id FROM {SchemaPrefix}repay_wallet_verified_emails WHERE email=@email{exclude}
            UNION SELECT user_id FROM {SchemaPrefix}repay_wallet_contact_emails
            WHERE (email_normalized=@email OR lower(trim(email))=@email){exclude}
            UNION SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone='email:'||@email{exclude}
            LIMIT 1
            """;
        Add(cmd,"email",canonical);if(excludeUserId is not null)Add(cmd,"user",excludeUserId);
        return await cmd.ExecuteScalarAsync(ct) is string;
    }

    public async Task<bool> WalletEmailRecoverySessionAsync(string userId,string token,DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        return await WalletEmailRecoverySessionAsync(db,null,userId,token,now,ct);
    }

    // Recovery always requires an independent successful OTP for an existing
    // phone identity; do not accept an old email session, pending phone, or
    // a browser/session token belonging to a different account.
    private async Task<bool> WalletEmailRecoverySessionAsync(DbConnection db,DbTransaction? tx,string userId,string token,DateTimeOffset now,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return false;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            SELECT s.user_id FROM {SchemaPrefix}repay_wallet_sessions s
            JOIN {SchemaPrefix}repay_wallet_session_activity a ON a.token_hash=s.token_hash
            WHERE s.token_hash=@token AND s.user_id=@user AND s.auth_channel='phone'
              AND s.expires_at>@now AND a.last_seen>@idle
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests d WHERE d.user_id=s.user_id)
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"user",userId);Add(cmd,"now",WalletTime(now));Add(cmd,"idle",WalletTime(now-WalletSecurity.SessionIdleTimeout));
        return await cmd.ExecuteScalarAsync(ct) is string;
    }
}
