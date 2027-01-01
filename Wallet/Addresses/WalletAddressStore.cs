using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace RePay.WhatsAppPoc.Services;

public sealed partial class ConversationStore
{
    private async Task InitializeWalletAddressesAsync(DbConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_merchant_sessions (
                owner_id TEXT NOT NULL, merchant_host TEXT NOT NULL, nonce TEXT NOT NULL, ciphertext TEXT NOT NULL, tag TEXT NOT NULL, updated_at TEXT NOT NULL,
                PRIMARY KEY (owner_id, merchant_host)
            )
            """;
        await cmd.ExecuteNonQueryAsync();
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
        var cipher = Convert.FromBase64String(r.GetString(1));
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(kek, 16);
            aes.Decrypt(Convert.FromBase64String(r.GetString(0)), cipher, Convert.FromBase64String(r.GetString(2)), plain, Encoding.UTF8.GetBytes(ownerId + "|" + merchantHost));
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

    public async Task SaveWalletPaymentProductAsync(string ownerId, string id, string productUrl, int quantity, string? variant, long? totalMinor, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET product_url=@url, quantity=@qty, variant_text=@variant, checkout_total_minor=@total, updated_at=@now
            WHERE id=@id AND owner_id=@owner
            """;
        Add(cmd, "url", productUrl); Add(cmd, "owner", ownerId); Add(cmd, "id", id);
        AddNullable(cmd, "variant", variant);
        Add(cmd, "now", WalletTime(DateTimeOffset.UtcNow));
        var qty = cmd.CreateParameter(); qty.ParameterName = "qty"; qty.Value = quantity; cmd.Parameters.Add(qty);
        var total = cmd.CreateParameter(); total.ParameterName = "total"; total.Value = totalMinor is null ? DBNull.Value : totalMinor.Value; cmd.Parameters.Add(total);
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

    public async Task<bool> RequoteWalletVaultPaymentAsync(string ownerId, string id, long amountMinor, DateTimeOffset now, CancellationToken ct)
    {
        if (amountMinor is <= 0 or > 9007199254740991L) return false;
        var version = Guid.NewGuid().ToString("N");
        var expires = now + WalletCardVaultRules.ApprovalLifetime;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_payment_approvals
            SET amount_minor=@amount, quote_version=@version, expires_at=@expires, status='pending'
            WHERE id=@id AND owner_id=@owner AND status='pending'
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId); Add(cmd, "version", version);
        Add(cmd, "expires", WalletTime(expires));
        var amount = cmd.CreateParameter(); amount.ParameterName = "amount"; amount.Value = amountMinor; cmd.Parameters.Add(amount);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return false; }
        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET status='pending', failure_reason=NULL, action_url=NULL, challenge_expires_at=NULL, checkout_total_minor=@amount, updated_at=@now
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_customer_action')
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId); Add(cmd, "now", WalletTime(now));
        var total = cmd.CreateParameter(); total.ParameterName = "amount"; total.Value = amountMinor; cmd.Parameters.Add(total);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return false; }
        await tx.CommitAsync(ct);
        return true;
    }
}
