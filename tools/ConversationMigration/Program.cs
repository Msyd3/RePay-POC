using System.Data;
using Npgsql;
using NpgsqlTypes;

var apply = args.Contains("--apply");
var sourceString = Environment.GetEnvironmentVariable("MIGRATION_SOURCE");
var targetString = Environment.GetEnvironmentVariable("MIGRATION_TARGET");
if (string.IsNullOrWhiteSpace(sourceString) || string.IsNullOrWhiteSpace(targetString))
{
    Console.Error.WriteLine("Set MIGRATION_SOURCE and MIGRATION_TARGET in the process environment.");
    return 1;
}

var tables = new (string Name, string Key, (string Name, NpgsqlDbType Type)[] Columns, string Definition)[]
{
    ("repay_user_identities", "phone", [("user_id", NpgsqlDbType.Text), ("phone", NpgsqlDbType.Text), ("created_at", NpgsqlDbType.Text)],
        "user_id TEXT PRIMARY KEY, phone TEXT NOT NULL UNIQUE, created_at TEXT NOT NULL"),
    ("repay_user_public_ids", "user_id", [("user_id", NpgsqlDbType.Text), ("public_id", NpgsqlDbType.Text)],
        "user_id TEXT PRIMARY KEY, public_id TEXT NOT NULL UNIQUE CHECK(length(public_id)=10)"),
    ("repay_conversations", "phone", [("phone", NpgsqlDbType.Text), ("state", NpgsqlDbType.Text)],
        "phone TEXT PRIMARY KEY, state TEXT NOT NULL"),
    ("repay_webhook_inbox", "id", [("id", NpgsqlDbType.Text), ("payload", NpgsqlDbType.Text), ("status", NpgsqlDbType.Text), ("attempts", NpgsqlDbType.Integer), ("available_at", NpgsqlDbType.Text), ("created_at", NpgsqlDbType.Text), ("lease_until", NpgsqlDbType.Text), ("last_error", NpgsqlDbType.Text)],
        "id TEXT PRIMARY KEY, payload TEXT, status TEXT NOT NULL, attempts INTEGER NOT NULL, available_at TEXT NOT NULL, created_at TEXT NOT NULL, lease_until TEXT, last_error TEXT"),
    ("repay_transfer_reviews", "id", [("id", NpgsqlDbType.Text), ("payload", NpgsqlDbType.Text), ("expires_at", NpgsqlDbType.Text)],
        "id TEXT PRIMARY KEY, payload TEXT NOT NULL, expires_at TEXT NOT NULL"),
    ("repay_transfer_demo_notifications", "id", [("id", NpgsqlDbType.Text)], "id TEXT PRIMARY KEY")
};

try
{
    await using var source = new NpgsqlConnection(RePay.WhatsAppPoc.Services.PostgresConnectionStrings.Parse(sourceString).ConnectionString);
    await using var target = new NpgsqlConnection(RePay.WhatsAppPoc.Services.PostgresConnectionStrings.Parse(targetString).ConnectionString);
    await source.OpenAsync();
    await target.OpenAsync();
    await using var sourceTx = await source.BeginTransactionAsync(IsolationLevel.RepeatableRead);
    await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", source, sourceTx))
        await readOnly.ExecuteNonQueryAsync();
    await using var targetTx = await target.BeginTransactionAsync();
    // Always use a dedicated schema. Never write to the target public schema.
    await using (var schemaCheck = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'repay_chat')", target, targetTx))
        Console.WriteLine($"Target chat schema exists: {await schemaCheck.ExecuteScalarAsync()}");
    if (apply)
    {
        await using var create = new NpgsqlCommand("CREATE SCHEMA IF NOT EXISTS repay_chat", target, targetTx);
        await create.ExecuteNonQueryAsync();
    }
    foreach (var table in tables)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", source, sourceTx);
        exists.Parameters.AddWithValue("name", table.Name);
        if (!(bool)(await exists.ExecuteScalarAsync())!) { Console.WriteLine($"{table.Name}: absent in source"); continue; }
        var columns = string.Join(", ", table.Columns.Select(c => c.Name));
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table.Name}", source, sourceTx);
        Console.WriteLine($"{table.Name}: source rows {await count.ExecuteScalarAsync()}");
        if (!apply) continue;
        await using (var create = new NpgsqlCommand($"CREATE TABLE IF NOT EXISTS repay_chat.{table.Name} ({table.Definition})", target, targetTx))
            await create.ExecuteNonQueryAsync();
        await using var select = new NpgsqlCommand($"SELECT {columns} FROM {table.Name}", source, sourceTx);
        await using var reader = await select.ExecuteReaderAsync();
        var parameters = string.Join(", ", table.Columns.Select((_, i) => $"@p{i}"));
        await using var insert = new NpgsqlCommand($"INSERT INTO repay_chat.{table.Name} ({columns}) VALUES ({parameters}) ON CONFLICT ({table.Key}) DO NOTHING", target, targetTx);
        for (var i = 0; i < table.Columns.Length; i++) insert.Parameters.Add($"p{i}", table.Columns[i].Type);
        long inserted = 0;
        while (await reader.ReadAsync())
        {
            for (var i = 0; i < table.Columns.Length; i++) insert.Parameters[i].Value = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
            var affected = await insert.ExecuteNonQueryAsync();
            inserted += affected;
            // Do not silently merge two account IDs during a future move.
            if (table.Name == "repay_user_public_ids" && affected == 0)
            {
                await using var verify = new NpgsqlCommand("SELECT public_id FROM repay_chat.repay_user_public_ids WHERE user_id=@id", target, targetTx);
                verify.Parameters.AddWithValue("id", reader.GetString(0));
                if (!string.Equals(await verify.ExecuteScalarAsync() as string, reader.GetString(1), StringComparison.Ordinal))
                    throw new InvalidOperationException("Conflicting existing public account identifier.");
            }
            if (table.Name == "repay_user_identities" && affected == 0)
            {
                await using var verify = new NpgsqlCommand("SELECT user_id FROM repay_chat.repay_user_identities WHERE phone=@phone", target, targetTx);
                verify.Parameters.AddWithValue("phone", reader.GetString(1));
                if (!string.Equals(await verify.ExecuteScalarAsync() as string, reader.GetString(0), StringComparison.Ordinal))
                    throw new InvalidOperationException("Conflicting existing account identity.");
            }
        }
        Console.WriteLine($"{table.Name}: inserted {inserted}; existing rows preserved");
    }
    if (apply)
    {
        await using var indexes = new NpgsqlCommand("""
            CREATE INDEX IF NOT EXISTS repay_webhook_inbox_due ON repay_chat.repay_webhook_inbox(status,available_at,created_at);
            CREATE INDEX IF NOT EXISTS repay_transfer_reviews_expiry ON repay_chat.repay_transfer_reviews(expires_at);
            """, target, targetTx);
        // An optional source table may be absent. Create the application tables first.
        foreach (var table in tables)
        {
            await using var create = new NpgsqlCommand($"CREATE TABLE IF NOT EXISTS repay_chat.{table.Name} ({table.Definition})", target, targetTx);
            await create.ExecuteNonQueryAsync();
        }
        await indexes.ExecuteNonQueryAsync();
        await targetTx.CommitAsync();
        Console.WriteLine("Copy committed. Source unchanged. Review before switching traffic.");
    }
    else
    {
        await targetTx.RollbackAsync();
        Console.WriteLine("Preview only. No target changes.");
    }
    await sourceTx.RollbackAsync();
    return 0;
}
catch (Exception error)
{
    // Database exceptions can contain connection details or customer data.
    Console.Error.WriteLine($"Migration failed ({error.GetType().Name}). No source changes were made.");
    return 2;
}
