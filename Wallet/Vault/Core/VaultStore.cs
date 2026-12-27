using System.Security.Cryptography;
using Npgsql;

namespace RePay.Vault;

// Only predefined fixtures are accepted. There is no PAN, expiry, CVV, PIN,
// bank OTP, free-form credential, payment or plaintext-returning API.
public enum VaultFixture { Visa = 1, Mastercard = 2, Mada = 3 }

public sealed record VaultCard(Guid Id, string Brand, string Last4, bool IsPrimary, bool AgentEnabled)
{
    public bool IsTest => true;
}

// Intended for a dedicated RePay-owned process and database ONLY. The owner
// argument is a canonical UUID from a trusted authenticated caller; do not
// connect this class directly to a client request or the agent process.
public sealed class VaultStore(NpgsqlDataSource dataSource, VaultKeyRing keys)
{
    // Run with a migration identity, not the eventual runtime role.
    public Task InitializeAsync(CancellationToken ct = default) => InitializeSchemaAsync(dataSource, ct);

    // Migration entry point deliberately requires no encryption key.
    public static async Task InitializeSchemaAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS repay_vault;
            CREATE TABLE IF NOT EXISTS repay_vault.owners (
                id uuid PRIMARY KEY
            );
            CREATE TABLE IF NOT EXISTS repay_vault.cards (
                id uuid PRIMARY KEY,
                owner_id uuid NOT NULL REFERENCES repay_vault.owners(id),
                fixture integer NOT NULL CHECK (fixture IN (1,2,3)),
                key_version integer NOT NULL CHECK (key_version > 0),
                nonce bytea NOT NULL CHECK (octet_length(nonce)=12),
                ciphertext bytea NOT NULL CHECK (octet_length(ciphertext)=32),
                tag bytea NOT NULL CHECK (octet_length(tag)=16),
                is_primary boolean NOT NULL,
                agent_enabled boolean NOT NULL DEFAULT false,
                created_at timestamptz NOT NULL DEFAULT now(),
                UNIQUE(owner_id, fixture)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS one_primary_card
                ON repay_vault.cards(owner_id) WHERE is_primary;
            CREATE TABLE IF NOT EXISTS repay_vault.bridge_nonces (
                nonce uuid PRIMARY KEY,
                expires_at timestamptz NOT NULL
            );
            CREATE INDEX IF NOT EXISTS bridge_nonce_expiry
                ON repay_vault.bridge_nonces(expires_at);
            CREATE TABLE IF NOT EXISTS repay_vault.audit (
                id uuid PRIMARY KEY,
                owner_id uuid NOT NULL,
                card_id uuid NOT NULL,
                action text NOT NULL CHECK(action IN
                    ('created','primary.changed','agent.enabled','agent.disabled','deleted','key.rotated')),
                occurred_at timestamptz NOT NULL DEFAULT now()
            );
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Managed runtime never executes DDL. Reject broad/elevated credentials,
    // ownership (including role memberships), missing operational privileges, and
    // audit modification privileges before accepting traffic.
    public async Task ValidateRuntimePrivilegesAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT
                NOT EXISTS (
                    SELECT 1 FROM pg_roles r
                    WHERE (r.rolsuper OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolbypassrls)
                      AND pg_has_role(current_user, r.oid, 'MEMBER'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_database d WHERE d.datname=current_database()
                      AND pg_has_role(current_user, d.datdba, 'MEMBER'))
                AND NOT has_database_privilege(current_user, current_database(), 'CREATE')
                AND has_schema_privilege(current_user, 'repay_vault', 'USAGE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_namespace n WHERE n.nspname NOT LIKE 'pg_temp_%'
                      AND has_schema_privilege(current_user, n.oid, 'CREATE'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_namespace n WHERE n.nspname='repay_vault'
                      AND pg_has_role(current_user, n.nspowner, 'MEMBER'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='repay_vault' AND pg_has_role(current_user, c.relowner, 'MEMBER'))
                AND has_table_privilege(current_user, 'repay_vault.owners', 'SELECT')
                AND has_table_privilege(current_user, 'repay_vault.owners', 'INSERT')
                AND has_table_privilege(current_user, 'repay_vault.owners', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'repay_vault.owners', 'DELETE,TRUNCATE,TRIGGER,REFERENCES')
                AND has_table_privilege(current_user, 'repay_vault.cards', 'SELECT')
                AND has_table_privilege(current_user, 'repay_vault.cards', 'INSERT')
                AND has_table_privilege(current_user, 'repay_vault.cards', 'UPDATE')
                AND has_table_privilege(current_user, 'repay_vault.cards', 'DELETE')
                AND NOT has_table_privilege(current_user, 'repay_vault.cards', 'TRUNCATE,TRIGGER,REFERENCES')
                AND has_table_privilege(current_user, 'repay_vault.audit', 'INSERT')
                AND NOT has_table_privilege(current_user, 'repay_vault.audit', 'SELECT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES')
                AND NOT has_any_column_privilege(current_user, 'repay_vault.audit', 'SELECT,UPDATE,REFERENCES')
                AND has_table_privilege(current_user, 'repay_vault.bridge_nonces', 'SELECT')
                AND has_table_privilege(current_user, 'repay_vault.bridge_nonces', 'INSERT')
                AND has_table_privilege(current_user, 'repay_vault.bridge_nonces', 'DELETE')
                AND NOT has_table_privilege(current_user, 'repay_vault.bridge_nonces', 'UPDATE,TRUNCATE,TRIGGER,REFERENCES')
                AND NOT has_any_column_privilege(current_user, 'repay_vault.bridge_nonces', 'UPDATE,REFERENCES')
            """);
        if (await cmd.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Vault runtime identity is not least privilege.");
    }

    // Prevent a managed runtime from declaring readiness when an old key
    // version remains referenced by stored records after rotation or rollback.
    public async Task ValidateKeyCoverageAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT DISTINCT key_version FROM repay_vault.cards");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!keys.HasVersion(reader.GetInt32(0)))
                throw new InvalidOperationException("A persisted vault key version is unavailable.");
    }

    // A successful claim is committed BEFORE request dispatch. An identical
    // signed request can never claim the same nonce on another instance or after
    // restart during the acceptance window. DB time independently enforces freshness.
    public async Task<bool> TryClaimBridgeNonceAsync(Guid nonce, long signedSeconds, CancellationToken ct = default)
    {
        if (nonce == Guid.Empty || signedSeconds is < 0 or > 253402300754L) return false;
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // Retain claims five minutes beyond the signature lifetime. One cleanup
        // worker at a time across replicas, without granting UPDATE on nonce rows.
        // The constant is scoped to this dedicated vault database.
        await using (var cleanupLock = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(1380995289, 1)", db, tx))
        {
            if (await cleanupLock.ExecuteScalarAsync(ct) is true)
            {
                await using var clean = new NpgsqlCommand("""
                    DELETE FROM repay_vault.bridge_nonces WHERE nonce IN (
                        SELECT nonce FROM repay_vault.bridge_nonces
                        WHERE expires_at < statement_timestamp() - interval '5 minutes'
                        ORDER BY expires_at LIMIT 256)
                    """, db, tx);
                await clean.ExecuteNonQueryAsync(ct);
            }
        }

        await using var claim = new NpgsqlCommand("""
            INSERT INTO repay_vault.bridge_nonces(nonce,expires_at)
            SELECT @nonce,to_timestamp(@seconds) + interval '45 seconds'
            WHERE @seconds BETWEEN floor(extract(epoch FROM statement_timestamp()))::bigint-45
                               AND floor(extract(epoch FROM statement_timestamp()))::bigint+5
            ON CONFLICT(nonce) DO NOTHING
            """, db, tx);
        claim.Parameters.AddWithValue("nonce", nonce);
        claim.Parameters.AddWithValue("seconds", signedSeconds);
        bool accepted = await claim.ExecuteNonQueryAsync(ct) == 1;
        await tx.CommitAsync(ct);
        return accepted;
    }

    public async Task<IReadOnlyList<VaultCard>> ListAsync(Guid owner, CancellationToken ct = default)
    {
        RequireOwner(owner);
        await using var cmd = dataSource.CreateCommand("""
            SELECT id, fixture, is_primary, agent_enabled FROM repay_vault.cards
            WHERE owner_id=@owner ORDER BY is_primary DESC, created_at, id
            """);
        cmd.Parameters.AddWithValue("owner", owner);
        var cards = new List<VaultCard>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) cards.Add(ReadCard(reader));
        return cards;
    }

    public async Task<VaultCard> AddFixtureAsync(Guid owner, VaultFixture fixture, CancellationToken ct = default)
    {
        RequireOwner(owner);
        _ = Metadata(fixture);  // reject anything except the three fixtures
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await LockOwnerAsync(db, tx, owner, ct);

        // Idempotent when the same fixture is added again, even concurrently.
        await using (var existing = db.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = """
                SELECT id, fixture, is_primary, agent_enabled FROM repay_vault.cards
                WHERE owner_id=@owner AND fixture=@fixture
                """;
            existing.Parameters.AddWithValue("owner", owner);
            existing.Parameters.AddWithValue("fixture", (int)fixture);
            VaultCard? card = null;
            await using (var reader = await existing.ExecuteReaderAsync(ct))
                if (await reader.ReadAsync(ct)) card = ReadCard(reader);
            if (card is not null)
            {
                await tx.CommitAsync(ct);
                return card;
            }
        }

        var id = Guid.NewGuid();
        var syntheticCredential = RandomNumberGenerator.GetBytes(32);
        VaultEnvelope envelope;
        try { envelope = VaultCryptography.Encrypt(keys, owner, id, fixture, syntheticCredential); }
        finally { CryptographicOperations.ZeroMemory(syntheticCredential); }

        await using var cmd = Command(db, tx, """
            INSERT INTO repay_vault.cards
                (id, owner_id, fixture, key_version, nonce, ciphertext, tag, is_primary)
            VALUES (@card, @owner, @fixture, @version, @nonce, @ciphertext, @tag,
                NOT EXISTS (SELECT 1 FROM repay_vault.cards WHERE owner_id=@owner))
            RETURNING id, fixture, is_primary, agent_enabled
            """, owner, id);
        cmd.Parameters.AddWithValue("fixture", (int)fixture);
        AddEnvelope(cmd, envelope);
        VaultCard result;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Vault insert failed.");
            result = ReadCard(reader);
        }
        await AuditAsync(db, tx, owner, id, "created", ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<bool> SetPrimaryAsync(Guid owner, Guid card, CancellationToken ct = default)
    {
        RequireOwner(owner);
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockExistingOwnerAsync(db, tx, owner, ct) ||
            !await ExistsAsync(db, tx, owner, card, ct)) return false;
        await using var clear = Command(db, tx, """
            UPDATE repay_vault.cards SET is_primary=false WHERE owner_id=@owner AND is_primary AND id<>@card
            """, owner, card);
        await clear.ExecuteNonQueryAsync(ct);
        await using var set = Command(db, tx, """
            UPDATE repay_vault.cards SET is_primary=true WHERE owner_id=@owner AND id=@card AND NOT is_primary
            """, owner, card);
        if (await set.ExecuteNonQueryAsync(ct) == 1)
            await AuditAsync(db, tx, owner, card, "primary.changed", ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // Preference only, never authorization to make a payment.
    public async Task<bool> SetAgentEnabledAsync(Guid owner, Guid card, bool enabled, CancellationToken ct = default)
    {
        RequireOwner(owner);
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockExistingOwnerAsync(db, tx, owner, ct) ||
            !await ExistsAsync(db, tx, owner, card, ct)) return false;
        await using var cmd = Command(db, tx, """
            UPDATE repay_vault.cards SET agent_enabled=@enabled
            WHERE owner_id=@owner AND id=@card AND agent_enabled<>@enabled
            """, owner, card);
        cmd.Parameters.AddWithValue("enabled", enabled);
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
            await AuditAsync(db, tx, owner, card, enabled ? "agent.enabled" : "agent.disabled", ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid owner, Guid card, CancellationToken ct = default)
    {
        RequireOwner(owner);
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockExistingOwnerAsync(db, tx, owner, ct)) return false;
        await using var remove = Command(db, tx, """
            DELETE FROM repay_vault.cards WHERE owner_id=@owner AND id=@card RETURNING is_primary
            """, owner, card);
        if (await remove.ExecuteScalarAsync(ct) is not bool wasPrimary) return false;
        await AuditAsync(db, tx, owner, card, "deleted", ct);
        if (wasPrimary)
        {
            await using var promote = db.CreateCommand();
            promote.Transaction = tx;
            promote.CommandText = """
                UPDATE repay_vault.cards SET is_primary=true
                WHERE id=(SELECT id FROM repay_vault.cards WHERE owner_id=@owner ORDER BY created_at,id LIMIT 1)
                RETURNING id
                """;
            promote.Parameters.AddWithValue("owner", owner);
            if (await promote.ExecuteScalarAsync(ct) is Guid promoted)
                await AuditAsync(db, tx, owner, promoted, "primary.changed", ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    // Offline maintenance, using both previous and active keys. Run with
    // writers stopped before retiring old keys. No credential is returned.
    public async Task<int> RotateOwnerKeysAsync(Guid owner, CancellationToken ct = default)
    {
        RequireOwner(owner);
        await using var db = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockExistingOwnerAsync(db, tx, owner, ct)) return 0;
        await using var select = db.CreateCommand();
        select.Transaction = tx;
        select.CommandText = """
            SELECT id,fixture,key_version,nonce,ciphertext,tag FROM repay_vault.cards
            WHERE owner_id=@owner AND key_version<>@version
            """;
        select.Parameters.AddWithValue("owner", owner);
        select.Parameters.AddWithValue("version", keys.ActiveVersion);
        var rows = new List<(Guid Id, VaultFixture Fixture, VaultEnvelope Envelope)>();
        await using (var reader = await select.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetGuid(0), (VaultFixture)reader.GetInt32(1),
                    new VaultEnvelope(reader.GetInt32(2), reader.GetFieldValue<byte[]>(3),
                        reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<byte[]>(5))));
        foreach (var row in rows)
        {
            var value = VaultCryptography.Decrypt(keys, owner, row.Id, row.Fixture, row.Envelope);
            VaultEnvelope replacement;
            try { replacement = VaultCryptography.Encrypt(keys, owner, row.Id, row.Fixture, value); }
            finally { CryptographicOperations.ZeroMemory(value); }
            await using var cmd = Command(db, tx, """
                UPDATE repay_vault.cards SET key_version=@version,nonce=@nonce,ciphertext=@ciphertext,tag=@tag
                WHERE owner_id=@owner AND id=@card
                """, owner, row.Id);
            AddEnvelope(cmd, replacement);
            if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Vault rotation failed.");
            await AuditAsync(db, tx, owner, row.Id, "key.rotated", ct);
        }
        await tx.CommitAsync(ct);
        return rows.Count;
    }

    private static void RequireOwner(Guid owner)
    {
        if (owner == Guid.Empty) throw new ArgumentException("Authenticated owner required.");
    }

    private static (string Brand, string Last4) Metadata(VaultFixture fixture) => fixture switch
    {
        VaultFixture.Visa => ("Visa", "4242"),
        VaultFixture.Mastercard => ("Mastercard", "4444"),
        VaultFixture.Mada => ("mada", "0002"),
        _ => throw new ArgumentOutOfRangeException(nameof(fixture))
    };

    private static VaultCard ReadCard(NpgsqlDataReader reader)
    {
        var metadata = Metadata((VaultFixture)reader.GetInt32(1));
        return new VaultCard(reader.GetGuid(0), metadata.Brand, metadata.Last4, reader.GetBoolean(2), reader.GetBoolean(3));
    }

    private static NpgsqlCommand Command(NpgsqlConnection db, NpgsqlTransaction tx, string sql, Guid owner, Guid card)
    {
        var cmd = new NpgsqlCommand(sql, db, tx);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("card", card);
        return cmd;
    }

    private static void AddEnvelope(NpgsqlCommand cmd, VaultEnvelope envelope)
    {
        cmd.Parameters.AddWithValue("version", envelope.Version);
        cmd.Parameters.AddWithValue("nonce", envelope.Nonce);
        cmd.Parameters.AddWithValue("ciphertext", envelope.Ciphertext);
        cmd.Parameters.AddWithValue("tag", envelope.Tag);
    }

    private static async Task LockOwnerAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid owner, CancellationToken ct)
    {
        await using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO repay_vault.owners(id) VALUES(@owner) ON CONFLICT DO NOTHING";
        insert.Parameters.AddWithValue("owner", owner);
        await insert.ExecuteNonQueryAsync(ct);
        if (!await LockExistingOwnerAsync(db, tx, owner, ct)) throw new InvalidOperationException("Vault owner unavailable.");
    }

    private static async Task<bool> LockExistingOwnerAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid owner, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id FROM repay_vault.owners WHERE id=@owner FOR UPDATE";
        cmd.Parameters.AddWithValue("owner", owner);
        return await cmd.ExecuteScalarAsync(ct) is Guid;
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid owner, Guid card, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, "SELECT EXISTS(SELECT 1 FROM repay_vault.cards WHERE owner_id=@owner AND id=@card)", owner, card);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private static async Task AuditAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid owner, Guid card, string action, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, """
            INSERT INTO repay_vault.audit(id,owner_id,card_id,action) VALUES(@event,@owner,@card,@action)
            """, owner, card);
        cmd.Parameters.AddWithValue("event", Guid.NewGuid());
        cmd.Parameters.AddWithValue("action", action);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
