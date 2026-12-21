using System.Data.Common;
using System.Security.Cryptography;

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

    // Short public alias is never an authentication credential or a primary key.
    // Random candidate + database uniqueness; on collision try again.
    private async Task<string> EnsurePublicIdAsync(DbConnection db, DbTransaction? tx, string userId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        for (int attempt=0; attempt<16; attempt++)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = $"SELECT public_id FROM {SchemaPrefix}repay_user_public_ids WHERE user_id=@id";
            Add(cmd,"id",userId);
            if (await cmd.ExecuteScalarAsync(ct) is string existing) return existing;
            cmd.Parameters.Clear();
            cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_user_public_ids(user_id,public_id) VALUES(@id,@public) ON CONFLICT DO NOTHING";
            Add(cmd,"id",userId);
            Add(cmd,"public",Convert.ToHexString(RandomNumberGenerator.GetBytes(5)));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        throw new InvalidOperationException("Public user identifier unavailable.");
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
        var missingPublic = new List<string>();
        await using (var select = db.CreateCommand())
        {
            select.CommandText = $"SELECT u.user_id FROM {SchemaPrefix}repay_user_identities u LEFT JOIN {SchemaPrefix}repay_user_public_ids p ON p.user_id=u.user_id WHERE p.user_id IS NULL";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) missingPublic.Add(reader.GetString(0));
        }
        foreach (var userId in missingPublic)
            await EnsurePublicIdAsync(db, null, userId, ct);
    }
}
