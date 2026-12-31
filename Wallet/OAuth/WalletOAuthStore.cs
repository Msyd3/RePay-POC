using System.Data.Common;
using System.Text.Json;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletOAuthClient(string ClientId, string? SecretHash, string ClientName, string? ClientUri, string? LogoUri, string[] RedirectUris, string AuthMethod, string? AgentKey = null);
public sealed record WalletOAuthAuthRequest(string Id, string ClientId, string RedirectUri, string? State, string CodeChallenge, string Scope, string? Resource, DateTimeOffset ExpiresAt, string? UserId, string? Decision);
public sealed record WalletAgentConnection(string Id, string UserId, string ClientId, string ClientName, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);
public sealed record WalletOAuthAccess(string UserId, string ConnectionId, string ClientName, bool Verified = false, string? AgentKey = null);

public sealed partial class ConversationStore
{
    public async Task InitializeWalletOAuthAsync(DbConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_oauth_clients (
                client_id TEXT PRIMARY KEY, client_secret_hash TEXT, client_name TEXT NOT NULL,
                client_uri TEXT, logo_uri TEXT, redirect_uris TEXT NOT NULL, auth_method TEXT NOT NULL, created_at TEXT NOT NULL, agent_key TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        try
        {
            cmd.CommandText = $"ALTER TABLE {SchemaPrefix}repay_wallet_oauth_clients ADD COLUMN IF NOT EXISTS agent_key TEXT";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (DbException) { }
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_oauth_auth_requests (
                id TEXT PRIMARY KEY, client_id TEXT NOT NULL, redirect_uri TEXT NOT NULL, state TEXT,
                code_challenge TEXT NOT NULL, scope TEXT NOT NULL, resource TEXT, expires_at TEXT NOT NULL,
                user_id TEXT, decision TEXT, code_hash TEXT, code_expires_at TEXT, consumed INTEGER NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_agent_connections (
                id TEXT PRIMARY KEY, user_id TEXT NOT NULL, client_id TEXT NOT NULL, client_name TEXT NOT NULL,
                created_at TEXT NOT NULL, last_used_at TEXT, revoked_at TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_oauth_tokens (
                token_hash TEXT PRIMARY KEY, kind TEXT NOT NULL, connection_id TEXT NOT NULL, user_id TEXT NOT NULL,
                client_id TEXT NOT NULL, scope TEXT NOT NULL, resource TEXT, expires_at TEXT NOT NULL, revoked INTEGER NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SaveWalletOAuthClientAsync(WalletOAuthClient client, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_oauth_clients(client_id,client_secret_hash,client_name,client_uri,logo_uri,redirect_uris,auth_method,created_at,agent_key)
            VALUES (@id,@secret,@name,@uri,@logo,@redirects,@method,@now,@agent)
            """;
        Add(cmd, "id", client.ClientId); AddNullable(cmd, "secret", client.SecretHash); Add(cmd, "name", client.ClientName);
        AddNullable(cmd, "uri", client.ClientUri); AddNullable(cmd, "logo", client.LogoUri);
        Add(cmd, "redirects", JsonSerializer.Serialize(client.RedirectUris)); Add(cmd, "method", client.AuthMethod); Add(cmd, "now", WalletTime(now));
        AddNullable(cmd, "agent", client.AgentKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<WalletOAuthClient?> ReadWalletOAuthClientAsync(string clientId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT client_id,client_secret_hash,client_name,client_uri,logo_uri,redirect_uris,auth_method,agent_key FROM {SchemaPrefix}repay_wallet_oauth_clients WHERE client_id=@id";
        Add(cmd, "id", clientId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var redirects = JsonSerializer.Deserialize<string[]>(r.GetString(5)) ?? [];
        var identity = WalletKnownAgents.Identify(r.GetString(2), redirects);
        return new WalletOAuthClient(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
            redirects, r.GetString(6), identity.AgentKey);
    }

    public async Task SaveWalletOAuthAuthRequestAsync(WalletOAuthAuthRequest request, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_oauth_auth_requests
              (id,client_id,redirect_uri,state,code_challenge,scope,resource,expires_at,consumed)
            VALUES (@id,@client,@redirect,@state,@challenge,@scope,@resource,@expires,0)
            """;
        Add(cmd, "id", request.Id); Add(cmd, "client", request.ClientId); Add(cmd, "redirect", request.RedirectUri);
        AddNullable(cmd, "state", request.State); Add(cmd, "challenge", request.CodeChallenge); Add(cmd, "scope", request.Scope);
        AddNullable(cmd, "resource", request.Resource); Add(cmd, "expires", WalletTime(request.ExpiresAt));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<WalletOAuthAuthRequest?> ReadWalletOAuthAuthRequestAsync(string id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id,client_id,redirect_uri,state,code_challenge,scope,resource,expires_at,user_id,decision
            FROM {SchemaPrefix}repay_wallet_oauth_auth_requests
            WHERE id=@id AND expires_at>@now AND consumed=0
            """;
        Add(cmd, "id", id); Add(cmd, "now", WalletTime(now));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new WalletOAuthAuthRequest(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
            r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), DateTimeOffset.Parse(r.GetString(7)),
            r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9));
    }

    public async Task<bool> DecideWalletOAuthAuthRequestAsync(string id, string userId, string decision, string? codeHash, DateTimeOffset codeExpires, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_oauth_auth_requests
            SET user_id=@user, decision=@decision, code_hash=@code, code_expires_at=@codeexp
            WHERE id=@id AND expires_at>@now AND consumed=0 AND decision IS NULL
            """;
        Add(cmd, "user", userId); Add(cmd, "decision", decision); AddNullable(cmd, "code", codeHash);
        Add(cmd, "codeexp", WalletTime(codeExpires)); Add(cmd, "id", id); Add(cmd, "now", WalletTime(now));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<WalletOAuthAuthRequest?> ConsumeWalletOAuthCodeAsync(string codeHash, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT id,client_id,redirect_uri,state,code_challenge,scope,resource,expires_at,user_id,decision
            FROM {SchemaPrefix}repay_wallet_oauth_auth_requests
            WHERE code_hash=@code AND decision='allow' AND consumed=0 AND code_expires_at>@now
            """;
        Add(cmd, "code", codeHash); Add(cmd, "now", WalletTime(now));
        WalletOAuthAuthRequest? request = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
                request = new WalletOAuthAuthRequest(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), DateTimeOffset.Parse(r.GetString(7)),
                    r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9));
        }
        if (request is null) return null;
        cmd.Parameters.Clear();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_oauth_auth_requests SET consumed=1 WHERE id=@id AND consumed=0";
        Add(cmd, "id", request.Id);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return request;
    }

    public async Task<WalletAgentConnection> EnsureWalletAgentConnectionAsync(string userId, string clientId, string clientName, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id,user_id,client_id,client_name,created_at,last_used_at FROM {SchemaPrefix}repay_wallet_agent_connections
            WHERE user_id=@user AND client_id=@client AND revoked_at IS NULL
            """;
        Add(cmd, "user", userId); Add(cmd, "client", clientId);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
                return new WalletAgentConnection(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), DateTimeOffset.Parse(r.GetString(4)),
                    r.IsDBNull(5) ? null : DateTimeOffset.Parse(r.GetString(5)));
        }
        var id = Guid.NewGuid().ToString("N");
        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_agent_connections(id,user_id,client_id,client_name,created_at)
            VALUES (@id,@user,@client,@name,@now)
            """;
        Add(cmd, "id", id); Add(cmd, "user", userId); Add(cmd, "client", clientId); Add(cmd, "name", clientName); Add(cmd, "now", WalletTime(now));
        await cmd.ExecuteNonQueryAsync(ct);
        return new WalletAgentConnection(id, userId, clientId, clientName, now, null);
    }

    public async Task SaveWalletOAuthTokenAsync(string token, string kind, WalletAgentConnection connection, string scope, string? resource, DateTimeOffset expires, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_oauth_tokens(token_hash,kind,connection_id,user_id,client_id,scope,resource,expires_at,revoked)
            VALUES (@hash,@kind,@connection,@user,@client,@scope,@resource,@expires,0)
            """;
        Add(cmd, "hash", WalletHash(token)); Add(cmd, "kind", kind); Add(cmd, "connection", connection.Id);
        Add(cmd, "user", connection.UserId); Add(cmd, "client", connection.ClientId); Add(cmd, "scope", scope);
        AddNullable(cmd, "resource", resource); Add(cmd, "expires", WalletTime(expires));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<WalletOAuthAccess?> ReadWalletOAuthAccessAsync(string token, DateTimeOffset now, CancellationToken ct, string? requiredResource = null)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT t.user_id,t.connection_id,c.client_name,t.scope,t.resource
            FROM {SchemaPrefix}repay_wallet_oauth_tokens t
            JOIN {SchemaPrefix}repay_wallet_agent_connections c ON c.id=t.connection_id
            WHERE t.token_hash=@hash AND t.kind='access' AND t.revoked=0 AND t.expires_at>@now AND c.revoked_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=t.user_id)
            """;
        Add(cmd, "hash", WalletHash(token)); Add(cmd, "now", WalletTime(now));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        if (requiredResource is not null && (r.IsDBNull(3) || r.GetString(3) != "wallet.pay"
            || r.IsDBNull(4) || !string.Equals(r.GetString(4).TrimEnd('/'), requiredResource, StringComparison.Ordinal))) return null;
        var access = new WalletOAuthAccess(r.GetString(0), r.GetString(1), r.GetString(2));
        await r.DisposeAsync();
        var clientId = await ReadConnectionClientIdAsync(access.ConnectionId, ct);
        var client = clientId is null ? null : await ReadWalletOAuthClientAsync(clientId, ct);
        if (client is not null)
        {
            var identity = WalletKnownAgents.Identify(client.ClientName, client.RedirectUris);
            access = access with { ClientName = identity.DisplayName, Verified = identity.Verified, AgentKey = identity.AgentKey };
        }
        cmd.Parameters.Clear();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_agent_connections SET last_used_at=@now WHERE id=@id";
        Add(cmd, "now", WalletTime(now)); Add(cmd, "id", access.ConnectionId);
        await cmd.ExecuteNonQueryAsync(ct);
        return access;
    }

    public async Task<(WalletAgentConnection Connection, string Scope, string? Resource)?> ConsumeWalletRefreshTokenAsync(string token, string clientId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT t.connection_id,t.user_id,t.client_id,t.scope,t.resource,c.client_name,c.created_at,c.last_used_at
            FROM {SchemaPrefix}repay_wallet_oauth_tokens t
            JOIN {SchemaPrefix}repay_wallet_agent_connections c ON c.id=t.connection_id
            WHERE t.token_hash=@hash AND t.kind='refresh' AND t.revoked=0 AND t.expires_at>@now AND t.client_id=@client AND c.revoked_at IS NULL
            """;
        Add(cmd, "hash", WalletHash(token)); Add(cmd, "now", WalletTime(now)); Add(cmd, "client", clientId);
        WalletAgentConnection? connection = null; string? scope = null; string? resource = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                connection = new WalletAgentConnection(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(5), DateTimeOffset.Parse(r.GetString(6)),
                    r.IsDBNull(7) ? null : DateTimeOffset.Parse(r.GetString(7)));
                scope = r.GetString(3); resource = r.IsDBNull(4) ? null : r.GetString(4);
            }
        }
        if (connection is null || scope is null) return null;
        cmd.Parameters.Clear();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_oauth_tokens SET revoked=1 WHERE token_hash=@hash AND revoked=0";
        Add(cmd, "hash", WalletHash(token));
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return (connection, scope, resource);
    }

    public async Task RevokeWalletOAuthTokenAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_oauth_tokens SET revoked=1 WHERE token_hash=@hash";
        Add(cmd, "hash", WalletHash(token));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WalletAgentConnection>> ListWalletAgentConnectionsAsync(string userId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id,user_id,client_id,client_name,created_at,last_used_at FROM {SchemaPrefix}repay_wallet_agent_connections
            WHERE user_id=@user AND revoked_at IS NULL ORDER BY created_at
            """;
        Add(cmd, "user", userId);
        var rows = new List<WalletAgentConnection>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new WalletAgentConnection(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), DateTimeOffset.Parse(r.GetString(4)),
                r.IsDBNull(5) ? null : DateTimeOffset.Parse(r.GetString(5))));
        return rows;
    }

    private async Task<string?> ReadConnectionClientIdAsync(string connectionId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT client_id FROM {SchemaPrefix}repay_wallet_agent_connections WHERE id=@id";
        Add(cmd, "id", connectionId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<bool> RevokeWalletAgentConnectionAsync(string userId, string connectionId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_agent_connections SET revoked_at=@now WHERE id=@id AND user_id=@user AND revoked_at IS NULL";
        Add(cmd, "now", WalletTime(now)); Add(cmd, "id", connectionId); Add(cmd, "user", userId);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return false; }
        cmd.Parameters.Clear();
        cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_oauth_tokens SET revoked=1 WHERE connection_id=@id";
        Add(cmd, "id", connectionId);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
