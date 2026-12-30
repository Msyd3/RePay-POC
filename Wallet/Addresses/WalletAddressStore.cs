using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletAddress(string Id, string FullName, string Phone, string City, string? District, string Street, string? Details, string? PostalCode, bool IsDefault);

public sealed partial class ConversationStore
{
    private async Task InitializeWalletAddressesAsync(DbConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_addresses (
                id TEXT PRIMARY KEY, owner_id TEXT NOT NULL, full_name TEXT NOT NULL, phone TEXT NOT NULL,
                city TEXT NOT NULL, district TEXT, street TEXT NOT NULL, details TEXT, postal_code TEXT,
                is_default BOOLEAN NOT NULL DEFAULT FALSE, created_at TEXT NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_merchant_sessions (
                owner_id TEXT NOT NULL, merchant_host TEXT NOT NULL, nonce TEXT NOT NULL, ciphertext TEXT NOT NULL, tag TEXT NOT NULL, updated_at TEXT NOT NULL,
                PRIMARY KEY (owner_id, merchant_host)
            )
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<WalletAddress>> ListWalletAddressesAsync(string ownerId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id,full_name,phone,city,district,street,details,postal_code,is_default
            FROM {SchemaPrefix}repay_wallet_addresses WHERE owner_id=@owner ORDER BY is_default DESC, created_at
            """;
        Add(cmd, "owner", ownerId);
        var rows = new List<WalletAddress>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(ReadAddress(r));
        return rows;
    }

    public async Task<WalletAddress?> ReadDefaultWalletAddressAsync(string ownerId, CancellationToken ct)
    {
        var rows = await ListWalletAddressesAsync(ownerId, ct);
        return rows.FirstOrDefault(a => a.IsDefault) ?? rows.FirstOrDefault();
    }

    public async Task<WalletAddress?> SaveWalletAddressAsync(string ownerId, WalletAddress input, DateTimeOffset now, CancellationToken ct)
    {
        if (!ValidAddress(input)) return null;
        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString("N") : input.Id;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        if (input.IsDefault)
        {
            cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_addresses SET is_default=FALSE WHERE owner_id=@owner";
            Add(cmd, "owner", ownerId);
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();
        }
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_addresses
              (id,owner_id,full_name,phone,city,district,street,details,postal_code,is_default,created_at)
            VALUES (@id,@owner,@name,@phone,@city,@district,@street,@details,@postal,@def,@now)
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId); Add(cmd, "name", input.FullName.Trim()); Add(cmd, "phone", input.Phone.Trim());
        Add(cmd, "city", input.City.Trim()); AddNullable(cmd, "district", Clean(input.District)); Add(cmd, "street", input.Street.Trim());
        AddNullable(cmd, "details", Clean(input.Details)); AddNullable(cmd, "postal", Clean(input.PostalCode));
        Add(cmd, "now", WalletTime(now));
        var flag = cmd.CreateParameter(); flag.ParameterName = "def"; flag.Value = input.IsDefault; cmd.Parameters.Add(flag);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return input with { Id = id };
    }

    public async Task<WalletAddress?> UpdateWalletAddressAsync(string ownerId, string id, WalletAddress input, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id) || !ValidAddress(input)) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        if (input.IsDefault)
        {
            cmd.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_addresses SET is_default=FALSE WHERE owner_id=@owner";
            Add(cmd, "owner", ownerId);
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();
        }
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_addresses
            SET full_name=@name, phone=@phone, city=@city, district=@district, street=@street, details=@details, postal_code=@postal, is_default=@def
            WHERE id=@id AND owner_id=@owner
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId); Add(cmd, "name", input.FullName.Trim()); Add(cmd, "phone", input.Phone.Trim());
        Add(cmd, "city", input.City.Trim()); AddNullable(cmd, "district", Clean(input.District)); Add(cmd, "street", input.Street.Trim());
        AddNullable(cmd, "details", Clean(input.Details)); AddNullable(cmd, "postal", Clean(input.PostalCode));
        var flag = cmd.CreateParameter(); flag.ParameterName = "def"; flag.Value = input.IsDefault; cmd.Parameters.Add(flag);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return input with { Id = id };
    }

    public async Task<bool> DeleteWalletAddressAsync(string ownerId, string id, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id)) return false;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_wallet_addresses WHERE id=@id AND owner_id=@owner";
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task SaveWalletMerchantSessionAsync(string ownerId, string merchantHost, byte[] kek, string cookiesJson, DateTimeOffset now, CancellationToken ct)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(cookiesJson);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(kek, 16))
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(ownerId + "|" + merchantHost));
        CryptographicOperations.ZeroMemory(plain);
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_merchant_sessions (owner_id,merchant_host,nonce,ciphertext,tag,updated_at)
            VALUES (@owner,@host,@nonce,@cipher,@tag,@now)
            ON CONFLICT (owner_id, merchant_host) DO UPDATE SET nonce=@nonce, ciphertext=@cipher, tag=@tag, updated_at=@now
            """;
        Add(cmd, "owner", ownerId); Add(cmd, "host", merchantHost);
        Add(cmd, "nonce", Convert.ToBase64String(nonce)); Add(cmd, "cipher", Convert.ToBase64String(cipher)); Add(cmd, "tag", Convert.ToBase64String(tag));
        Add(cmd, "now", WalletTime(now));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> ReadWalletMerchantSessionAsync(string ownerId, string merchantHost, byte[] kek, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT nonce,ciphertext,tag FROM {SchemaPrefix}repay_wallet_merchant_sessions WHERE owner_id=@owner AND merchant_host=@host";
        Add(cmd, "owner", ownerId); Add(cmd, "host", merchantHost);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var plain = new byte[Convert.FromBase64String(r.GetString(1)).Length];
        try
        {
            using var aes = new AesGcm(kek, 16);
            aes.Decrypt(Convert.FromBase64String(r.GetString(0)), Convert.FromBase64String(r.GetString(1)), Convert.FromBase64String(r.GetString(2)), plain, Encoding.UTF8.GetBytes(ownerId + "|" + merchantHost));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task<bool> DeleteWalletMerchantSessionAsync(string ownerId, string merchantHost, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_wallet_merchant_sessions WHERE owner_id=@owner AND merchant_host=@host";
        Add(cmd, "owner", ownerId); Add(cmd, "host", merchantHost);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task SetWalletPaymentHandoffAsync(string ownerId, string id, string reason, string actionUrl, DateTimeOffset expires, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET status='needs_customer_action', failure_reason=@reason, action_url=@action, challenge_expires_at=@expires, updated_at=@now
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_customer_action')
            """;
        Add(cmd, "reason", reason); Add(cmd, "action", actionUrl); Add(cmd, "expires", WalletTime(expires));
        Add(cmd, "now", WalletTime(DateTimeOffset.UtcNow)); Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetWalletPaymentPendingAsync(string ownerId, string id, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET status='pending', failure_reason=NULL, action_url=NULL, challenge_expires_at=NULL, updated_at=@now
            WHERE id=@id AND owner_id=@owner AND status='needs_customer_action'
            """;
        Add(cmd, "now", WalletTime(DateTimeOffset.UtcNow)); Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static WalletAddress ReadAddress(DbDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5),
        r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
        r.GetValue(8) is bool flag ? flag : Convert.ToInt32(r.GetValue(8)) != 0);

    private static bool ValidAddress(WalletAddress input) =>
        input.FullName.Trim().Length is >= 2 and <= 80
        && input.Phone.Trim().Length is >= 9 and <= 16
        && input.City.Trim().Length is >= 2 and <= 80
        && input.Street.Trim().Length is >= 2 and <= 160;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
