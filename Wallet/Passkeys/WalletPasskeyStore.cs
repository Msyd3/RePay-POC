using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletPasskey(string UserId, string CredentialId, byte[] PublicKey, uint SignCount, string? Transports);

public sealed record WalletPasskeyInfo(string Id, string CreatedAt, string? LastUsedAt, string? Aaguid);

public sealed record WalletWebAuthnChallenge(string Id, string UserId, string Kind, string? ApprovalId, string? QuoteVersion, string OptionsJson, DateTimeOffset ExpiresAt, string? CardId = null, bool ReplaceExisting = false);

public sealed partial class ConversationStore
{
    public async Task InitializeWalletPasskeysAsync(DbConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_passkeys (
                user_id TEXT NOT NULL, credential_id TEXT PRIMARY KEY, public_key TEXT NOT NULL,
                sign_count INTEGER NOT NULL, transports TEXT, created_at TEXT NOT NULL, last_used_at TEXT, aaguid TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_wallet_passkeys_user ON {SchemaPrefix}repay_wallet_passkeys(user_id)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_webauthn_challenges (
                id TEXT PRIMARY KEY, user_id TEXT NOT NULL, kind TEXT NOT NULL, approval_id TEXT, quote_version TEXT,
                options_json TEXT NOT NULL, expires_at TEXT NOT NULL, consumed INTEGER NOT NULL, card_id TEXT, replace_existing INTEGER NOT NULL DEFAULT 0
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        foreach (var sql in new[]
        {
            $"ALTER TABLE {SchemaPrefix}repay_wallet_agent_grants ADD COLUMN IF NOT EXISTS label TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_agent_grants ADD COLUMN IF NOT EXISTS client_name TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS agent_name TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS product_name TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_webauthn_challenges ADD COLUMN IF NOT EXISTS card_id TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_webauthn_challenges ADD COLUMN IF NOT EXISTS replace_existing INTEGER NOT NULL DEFAULT 0",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_passkeys ADD COLUMN IF NOT EXISTS aaguid TEXT"
        })
        {
            try
            {
                await using var alter = db.CreateCommand();
                alter.CommandText = sql;
                await alter.ExecuteNonQueryAsync();
            }
            catch (DbException) { }
        }
    }

    public async Task<IReadOnlyList<WalletPasskey>> ListWalletPasskeysAsync(string userId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT user_id,credential_id,public_key,sign_count,transports FROM {SchemaPrefix}repay_wallet_passkeys WHERE user_id=@user";
        Add(cmd, "user", userId);
        var keys = new List<WalletPasskey>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            keys.Add(new WalletPasskey(r.GetString(0), r.GetString(1), Convert.FromBase64String(r.GetString(2)), (uint)Convert.ToInt64(r.GetValue(3)), r.IsDBNull(4) ? null : r.GetString(4)));
        return keys;
    }

    public async Task<IReadOnlyList<WalletPasskeyInfo>> ListWalletPasskeyInfoAsync(string userId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT credential_id,created_at,last_used_at,aaguid FROM {SchemaPrefix}repay_wallet_passkeys WHERE user_id=@user ORDER BY created_at DESC, credential_id DESC";
        Add(cmd, "user", userId);
        var keys = new List<WalletPasskeyInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            keys.Add(new WalletPasskeyInfo(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return keys;
    }

    public async Task<bool> HasWalletPasskeyAsync(string userId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_passkeys WHERE user_id=@user LIMIT 1";
        Add(cmd, "user", userId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<WalletPasskey?> FindWalletPasskeyAsync(string credentialId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT user_id,credential_id,public_key,sign_count,transports FROM {SchemaPrefix}repay_wallet_passkeys WHERE credential_id=@id";
        Add(cmd, "id", credentialId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new WalletPasskey(r.GetString(0), r.GetString(1), Convert.FromBase64String(r.GetString(2)), (uint)Convert.ToInt64(r.GetValue(3)), r.IsDBNull(4) ? null : r.GetString(4));
    }

    public async Task SaveWalletPasskeyAsync(string userId, string credentialId, byte[] publicKey, uint signCount, string? transports, string? aaguid, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_passkeys(user_id,credential_id,public_key,sign_count,transports,created_at,aaguid)
            VALUES (@user,@id,@key,@count,@transports,@now,@aaguid)
            """;
        Add(cmd, "user", userId); Add(cmd, "id", credentialId); Add(cmd, "key", Convert.ToBase64String(publicKey));
        AddCount(cmd, signCount); AddNullable(cmd, "transports", transports); Add(cmd, "now", WalletTime(now));
        AddNullable(cmd, "aaguid", aaguid);
        await cmd.ExecuteNonQueryAsync(ct);
        await AppendWalletAuditAsync(db, tx, userId, "passkey.registered", now, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<string> DeleteWalletPasskeyAsync(string userId, string credentialId, bool protectLast, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_passkeys WHERE credential_id=@id AND user_id=@user";
        Add(cmd, "id", credentialId); Add(cmd, "user", userId);
        if (await cmd.ExecuteScalarAsync(ct) is null) { await tx.RollbackAsync(ct); return "missing"; }
        cmd.Parameters.Clear();
        if (protectLast)
        {
            cmd.CommandText = $"""
                DELETE FROM {SchemaPrefix}repay_wallet_passkeys
                WHERE credential_id=@id AND user_id=@user
                  AND (SELECT COUNT(*) FROM {SchemaPrefix}repay_wallet_passkeys WHERE user_id=@user) > 1
                """;
        }
        else
        {
            cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_wallet_passkeys WHERE credential_id=@id AND user_id=@user";
        }
        Add(cmd, "id", credentialId); Add(cmd, "user", userId);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_passkeys WHERE credential_id=@id AND user_id=@user";
            Add(cmd, "id", credentialId); Add(cmd, "user", userId);
            var stillThere = await cmd.ExecuteScalarAsync(ct) is not null;
            await tx.RollbackAsync(ct);
            return stillThere ? "last" : "missing";
        }
        await AppendWalletAuditAsync(db, tx, userId, "passkey.deleted", now, ct);
        await tx.CommitAsync(ct);
        return "deleted";
    }

    public async Task UpdateWalletPasskeyUseAsync(string credentialId, uint signCount, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_passkeys SET sign_count=@count, last_used_at=@now WHERE credential_id=@id";
        AddCount(cmd, signCount); Add(cmd, "now", WalletTime(now)); Add(cmd, "id", credentialId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveWalletWebAuthnChallengeAsync(WalletWebAuthnChallenge challenge, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_webauthn_challenges(id,user_id,kind,approval_id,quote_version,options_json,expires_at,consumed,card_id,replace_existing)
            VALUES (@id,@user,@kind,@approval,@quote,@options,@expires,0,@card,@replace)
            """;
        Add(cmd, "id", challenge.Id); Add(cmd, "user", challenge.UserId); Add(cmd, "kind", challenge.Kind);
        AddNullable(cmd, "approval", challenge.ApprovalId); AddNullable(cmd, "quote", challenge.QuoteVersion);
        Add(cmd, "options", challenge.OptionsJson); Add(cmd, "expires", WalletTime(challenge.ExpiresAt));
        AddNullable(cmd, "card", challenge.CardId);
        Add(cmd, "replace", challenge.ReplaceExisting ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<WalletWebAuthnChallenge?> ConsumeWalletWebAuthnChallengeAsync(string userId, string kind, string? approvalId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = approvalId is null
            ? $"""
                SELECT id,user_id,kind,approval_id,quote_version,options_json,expires_at,card_id,replace_existing
                FROM {SchemaPrefix}repay_wallet_webauthn_challenges
                WHERE user_id=@user AND kind=@kind AND consumed=0 AND expires_at>@now AND approval_id IS NULL
                ORDER BY expires_at DESC
                """
            : $"""
                SELECT id,user_id,kind,approval_id,quote_version,options_json,expires_at,card_id,replace_existing
                FROM {SchemaPrefix}repay_wallet_webauthn_challenges
                WHERE user_id=@user AND kind=@kind AND consumed=0 AND expires_at>@now AND approval_id=@approval
                ORDER BY expires_at DESC
                """;
        Add(cmd, "user", userId); Add(cmd, "kind", kind); Add(cmd, "now", WalletTime(now));
        if (approvalId is not null) Add(cmd, "approval", approvalId);
        WalletWebAuthnChallenge? challenge = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
                challenge = new WalletWebAuthnChallenge(r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), DateTimeOffset.Parse(r.GetString(6)),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    !r.IsDBNull(8) && Convert.ToInt64(r.GetValue(8)) != 0);
        }
        if (challenge is null) return null;
        cmd.Parameters.Clear();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_webauthn_challenges SET consumed=1 WHERE id=@id AND consumed=0";
        Add(cmd, "id", challenge.Id);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return challenge;
    }

    private static void AddCount(DbCommand cmd, uint signCount)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "count";
        parameter.Value = (long)signCount;
        cmd.Parameters.Add(parameter);
    }

    public async Task SetWalletAgentGrantClientAsync(string grant, string? clientName, CancellationToken ct)
    {
        if (!ValidWalletToken(grant) || string.IsNullOrWhiteSpace(clientName)) return;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_agent_grants SET client_name=@name WHERE token_hash=@hash";
        Add(cmd, "name", clientName); Add(cmd, "hash", WalletHash(grant));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(string UserId, string? Label, string? ClientName)?> ReadWalletAgentGrantInfoAsync(string grant, DateTimeOffset now, CancellationToken ct)
    {
        if (!ValidWalletToken(grant)) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT user_id,label,client_name FROM {SchemaPrefix}repay_wallet_agent_grants
            WHERE token_hash=@hash AND expires_at>@now
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id={SchemaPrefix}repay_wallet_agent_grants.user_id)
            """;
        Add(cmd, "hash", WalletHash(grant)); Add(cmd, "now", WalletTime(now));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
    }
}
