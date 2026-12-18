using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

// Immutable account identifiers live separately from mutable conversation JSON.
// The phone is an authenticated WhatsApp channel link, not the public account ID.
public sealed partial class ConversationStore
{
    private async Task<string> EnsureUserIdAsync(DbConnection db, DbTransaction? tx, string phone, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_user_identities(user_id,phone,created_at) VALUES (@id,@phone,@created) ON CONFLICT(phone) DO NOTHING";
        Add(cmd, "id", Guid.NewGuid().ToString("D"));
        Add(cmd, "phone", phone);
        Add(cmd, "created", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText = $"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone";
        Add(cmd, "phone", phone);
        return await cmd.ExecuteScalarAsync(ct) as string ?? throw new InvalidOperationException("User identifier unavailable.");
    }

    private async Task BackfillUserIdsAsync(DbConnection db, CancellationToken ct)
    {
        // Never rewrite names, registration dates, waitlist ranks or chat state.
        // Running the migration again, or after an interrupted deploy, is safe.
        var missing = new List<string>();
        await using (var select = db.CreateCommand())
        {
            select.CommandText = $"SELECT c.phone FROM {SchemaPrefix}repay_conversations c LEFT JOIN {SchemaPrefix}repay_user_identities u ON u.phone=c.phone WHERE u.phone IS NULL";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) missing.Add(reader.GetString(0));
        }
        foreach (var phone in missing)
            await EnsureUserIdAsync(db, null, phone, ct);
    }
}
