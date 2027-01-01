using System.Data.Common;
using System.Security.Cryptography;

namespace RePay.WhatsAppPoc.Services;

public sealed partial class ConversationStore
{
    public async Task InitializeWalletCardVaultAsync(DbConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_vault_cards (
                id TEXT PRIMARY KEY, user_id TEXT NOT NULL, brand TEXT NOT NULL, last4 TEXT NOT NULL,
                expiry_month INTEGER NOT NULL, expiry_year INTEGER NOT NULL,
                wrapped_dek TEXT NOT NULL, dek_nonce TEXT NOT NULL, dek_tag TEXT NOT NULL,
                nonce TEXT NOT NULL, ciphertext TEXT NOT NULL, tag TEXT NOT NULL, fingerprint TEXT, created_at TEXT NOT NULL,
                agent_enabled BOOLEAN NOT NULL DEFAULT FALSE
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_wallet_vault_cards_owner ON {SchemaPrefix}repay_wallet_vault_cards(user_id)";
        await cmd.ExecuteNonQueryAsync();
        await EnsureCardFingerprintAsync(db);
        await EnsureCardAgentEnabledAsync(db);
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_vault_payments (
                id TEXT PRIMARY KEY, owner_id TEXT NOT NULL, card_id TEXT NOT NULL, merchant_host TEXT NOT NULL,
                checkout_url TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('pending','filled','failed','denied','needs_cvv','needs_customer_action')),
                payment_reference TEXT, created_at TEXT NOT NULL, filled_at TEXT,
                action_url TEXT, requires_cvv INTEGER, challenge_expires_at TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        await EnsureVaultPaymentColumnsAsync(db);
        await InitializeWalletAddressesAsync(db);
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_agent_grants (
                token_hash TEXT PRIMARY KEY, user_id TEXT NOT NULL, expires_at TEXT NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(WalletVaultCard? Card, string Status)> SaveWalletVaultCardAsync(string ownerId, byte[] kek, string pan, int month, int year, string name, DateTimeOffset now, CancellationToken ct)
    {
        pan = VaultCardCrypto.Digits(pan);
        if (!Guid.TryParse(ownerId, out _) || !VaultCardCrypto.Luhn(pan) || month is < 1 or > 12
            || year < now.Year || year > now.Year + 20 || !WalletCardVaultRules.ValidCardholder(name))
            return (null, "invalid_card");
        var id = Guid.NewGuid().ToString("N");
        var brand = VaultCardCrypto.Brand(pan);
        var last4 = pan[^4..];
        var sealedCard = VaultCardCrypto.Seal(kek, ownerId, id, pan, month, year, name);
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockWalletAccountAsync(db, tx, ownerId, ct) || await PendingDeletionAsync(db, tx, ownerId, ct) is not null)
            return (null, "invalid_card");
        var fingerprint = VaultCardCrypto.Fingerprint(kek, pan);
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_vault_cards WHERE fingerprint=@fingerprint";
        Add(cmd, "fingerprint", fingerprint);
        if (await cmd.ExecuteScalarAsync(ct) is not null) return (null, "card_already_registered");
        cmd.Parameters.Clear();
        cmd.CommandText = $"SELECT COUNT(*) FROM {SchemaPrefix}repay_wallet_vault_cards WHERE user_id=@owner";
        Add(cmd, "owner", ownerId);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) >= WalletCardVaultRules.MaxCards) return (null, "invalid_card");
        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_vault_cards
              (id,user_id,brand,last4,expiry_month,expiry_year,wrapped_dek,dek_nonce,dek_tag,nonce,ciphertext,tag,fingerprint,created_at)
            VALUES (@id,@owner,@brand,@last4,@month,@year,@wrapped,@dnonce,@dtag,@nonce,@cipher,@tag,@fingerprint,@now)
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId); Add(cmd, "brand", brand); Add(cmd, "last4", last4);
        Add(cmd, "month", month); Add(cmd, "year", year);
        Add(cmd, "wrapped", Convert.ToBase64String(sealedCard.WrappedDek));
        Add(cmd, "dnonce", Convert.ToBase64String(sealedCard.DekNonce));
        Add(cmd, "dtag", Convert.ToBase64String(sealedCard.DekTag));
        Add(cmd, "nonce", Convert.ToBase64String(sealedCard.Nonce));
        Add(cmd, "cipher", Convert.ToBase64String(sealedCard.Ciphertext));
        Add(cmd, "tag", Convert.ToBase64String(sealedCard.Tag));
        Add(cmd, "fingerprint", fingerprint);
        Add(cmd, "now", WalletTime(now));
        try { await cmd.ExecuteNonQueryAsync(ct); }
        catch (DbException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            return (null, "card_already_registered");
        }
        await AppendWalletAuditAsync(db, tx, ownerId, "vault.card.saved", now, ct);
        await tx.CommitAsync(ct);
        return (new WalletVaultCard(id, brand, last4, month, year, false), "saved");
    }

    private async Task EnsureCardFingerprintAsync(DbConnection db)
    {
        try
        {
            await using var alter = db.CreateCommand();
            alter.CommandText = $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_cards ADD COLUMN IF NOT EXISTS fingerprint TEXT";
            await alter.ExecuteNonQueryAsync();
        }
        catch (DbException) { }
        var kek = VaultCardCrypto.ParseKey(options.Value.WalletCardVaultKey);
        if (kek is not null)
        {
            var pending = new List<(string Id, string Owner, string Wrapped, string DekNonce, string DekTag, string Nonce, string Cipher, string Tag)>();
            await using (var read = db.CreateCommand())
            {
                read.CommandText = $"SELECT id,user_id,wrapped_dek,dek_nonce,dek_tag,nonce,ciphertext,tag FROM {SchemaPrefix}repay_wallet_vault_cards WHERE fingerprint IS NULL OR fingerprint=''";
                await using var r = await read.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    pending.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7)));
            }
            foreach (var row in pending)
            {
                try
                {
                    var opened = VaultCardCrypto.Open(kek, row.Owner, row.Id, Convert.FromBase64String(row.Wrapped), Convert.FromBase64String(row.DekNonce), Convert.FromBase64String(row.DekTag), Convert.FromBase64String(row.Nonce), Convert.FromBase64String(row.Cipher), Convert.FromBase64String(row.Tag));
                    await using var update = db.CreateCommand();
                    update.CommandText = $"UPDATE {SchemaPrefix}repay_wallet_vault_cards SET fingerprint=@fingerprint WHERE id=@id AND (fingerprint IS NULL OR fingerprint='')";
                    Add(update, "fingerprint", VaultCardCrypto.Fingerprint(kek, opened.Pan));
                    Add(update, "id", row.Id);
                    await update.ExecuteNonQueryAsync();
                }
                catch (CryptographicException) { }
            }
        }
        await using var index = db.CreateCommand();
        index.CommandText = $"CREATE UNIQUE INDEX IF NOT EXISTS repay_wallet_vault_cards_fingerprint ON {SchemaPrefix}repay_wallet_vault_cards(fingerprint)";
        await index.ExecuteNonQueryAsync();
    }


    public async Task<IReadOnlyList<WalletVaultCard>> ListWalletVaultCardsAsync(string ownerId, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT id,brand,last4,expiry_month,expiry_year,agent_enabled FROM {SchemaPrefix}repay_wallet_vault_cards
            WHERE user_id=@owner ORDER BY created_at
            """;
        Add(cmd, "owner", ownerId);
        var cards = new List<WalletVaultCard>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            cards.Add(new WalletVaultCard(r.GetString(0), r.GetString(1), r.GetString(2), Convert.ToInt32(r.GetValue(3)), Convert.ToInt32(r.GetValue(4)), AgentEnabled(r.GetValue(5))));
        return cards;
    }

    public async Task<WalletVaultCard?> SetWalletVaultCardAgentEnabledAsync(string ownerId, string cardId, bool enabled, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(cardId)) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_cards
            SET agent_enabled=@enabled
            WHERE id=@id AND user_id=@owner
            """;
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        var flag = cmd.CreateParameter();
        flag.ParameterName = "enabled";
        flag.Value = enabled;
        cmd.Parameters.Add(flag);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return null;
        var cards = await ListWalletVaultCardsAsync(ownerId, ct);
        return cards.FirstOrDefault(card => card.Id == cardId);
    }

    public async Task<bool> WalletVaultCardAgentEnabledAsync(string ownerId, string cardId, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(cardId)) return false;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT agent_enabled FROM {SchemaPrefix}repay_wallet_vault_cards WHERE id=@id AND user_id=@owner";
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is not null and not DBNull && AgentEnabled(value);
    }

    private async Task EnsureCardAgentEnabledAsync(DbConnection db)
    {
        try
        {
            await using var alter = db.CreateCommand();
            alter.CommandText = $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_cards ADD COLUMN IF NOT EXISTS agent_enabled BOOLEAN NOT NULL DEFAULT FALSE";
            await alter.ExecuteNonQueryAsync();
        }
        catch (DbException) { }
    }

    private static bool AgentEnabled(object value) => value switch
    {
        bool flag => flag,
        _ => Convert.ToInt32(value) != 0
    };

    public async Task<bool> DeleteWalletVaultCardAsync(string ownerId, string cardId, DateTimeOffset now, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(cardId)) return false;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var tx = await db.BeginTransactionAsync(ct);
        if (!await LockWalletAccountAsync(db, tx, ownerId, ct) || await PendingDeletionAsync(db, tx, ownerId, ct) is not null)
            return false;
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_vault_cards WHERE id=@id AND user_id=@owner";
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        if (await cmd.ExecuteScalarAsync(ct) is null) return false;

        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_payment_approvals
            SET status='denied', decided_at=@now
            WHERE owner_id=@owner AND status IN ('pending','approved')
              AND id IN (SELECT id FROM {SchemaPrefix}repay_wallet_vault_payments WHERE owner_id=@owner AND card_id=@id AND status='pending')
            """;
        Add(cmd, "now", WalletTime(now)); Add(cmd, "owner", ownerId); Add(cmd, "id", cardId);
        await cmd.ExecuteNonQueryAsync(ct);

        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET status='denied', filled_at=@now, updated_at=@now, failure_reason='card_removed', fill_lock=0
            WHERE owner_id=@owner AND card_id=@id AND status='pending'
            """;
        Add(cmd, "now", WalletTime(now)); Add(cmd, "owner", ownerId); Add(cmd, "id", cardId);
        await cmd.ExecuteNonQueryAsync(ct);

        cmd.Parameters.Clear();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_wallet_vault_cards WHERE id=@id AND user_id=@owner";
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return false; }
        await AppendWalletAuditAsync(db, tx, ownerId, "vault.card.deleted", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<string> CreateWalletAgentGrantAsync(string ownerId, DateTimeOffset now, CancellationToken ct, string? label = null)
    {
        var grant = NewWalletToken();
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_agent_grants(token_hash,user_id,expires_at,label)
            VALUES (@hash,@owner,@expires,@label)
            """;
        Add(cmd, "hash", WalletHash(grant)); Add(cmd, "owner", ownerId);
        Add(cmd, "expires", WalletTime(now + WalletCardVaultRules.AgentGrantLifetime));
        AddNullable(cmd, "label", label);
        await cmd.ExecuteNonQueryAsync(ct);
        return grant;
    }

    public async Task<string?> ReadWalletAgentGrantAsync(string grant, DateTimeOffset now, CancellationToken ct)
    {
        if (!ValidWalletToken(grant)) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT user_id FROM {SchemaPrefix}repay_wallet_agent_grants
            WHERE token_hash=@hash AND expires_at>@now
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id={SchemaPrefix}repay_wallet_agent_grants.user_id)
            """;
        Add(cmd, "hash", WalletHash(grant)); Add(cmd, "now", WalletTime(now));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<WalletVaultPayment?> CreateWalletVaultPaymentAsync(string ownerId, string? cardId, string merchantId,
        string merchantName, string merchantHost, string checkoutUrl, long amountMinor, string currency, DateTimeOffset now, CancellationToken ct,
        string? agentName = null, string? productName = null, bool agentVerified = false, string? agentKey = null, bool requiresPreparedSession = false,
        long? requestedAmountMinor = null)
    {
        if (!WalletCardVaultRules.ValidMerchantId(merchantId) || !WalletCardVaultRules.ValidMerchantName(merchantName)
            || WalletCardVaultRules.NormalizeHost(merchantHost) is not { } host
            || string.IsNullOrWhiteSpace(checkoutUrl)
            || currency != "SAR" || amountMinor is <= 0 or > 9007199254740991L)
            return null;
        var cards = await ListWalletVaultCardsAsync(ownerId, ct);
        var card = WalletCardSelection.Select(cards, cardId);
        if (card is null) return null;
        var quote = await CreateWalletApprovalAsync(ownerId, merchantId, merchantName, amountMinor, currency, now,
            WalletCardVaultRules.ApprovalLifetime, ct);
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_wallet_vault_payments
              (id,owner_id,card_id,merchant_host,checkout_url,status,created_at,updated_at,agent_name,product_name,agent_key,agent_verified,product_url,requested_amount_minor)
            VALUES (@id,@owner,@card,@host,@url,'pending',@now,@now,@agent,@product,@agentKey,@verified,@preparedUrl,@requested)
            """;
        Add(cmd, "id", quote.Id); Add(cmd, "owner", ownerId); Add(cmd, "card", card.Id);
        Add(cmd, "host", host); Add(cmd, "url", checkoutUrl); Add(cmd, "now", WalletTime(now));
        AddNullable(cmd, "agent", agentName); AddNullable(cmd, "product", productName);
        AddNullable(cmd, "agentKey", agentVerified ? agentKey : null);
        AddNullable(cmd, "preparedUrl", requiresPreparedSession ? checkoutUrl : null);
        var requested = cmd.CreateParameter();
        requested.ParameterName = "requested";
        requested.Value = requestedAmountMinor is null ? DBNull.Value : requestedAmountMinor.Value;
        cmd.Parameters.Add(requested);
        var verified = cmd.CreateParameter();
        verified.ParameterName = "verified";
        verified.Value = agentVerified ? 1 : 0;
        cmd.Parameters.Add(verified);
        await cmd.ExecuteNonQueryAsync(ct);
        return new WalletVaultPayment(quote.Id, ownerId, card.Id, merchantId, merchantName, host, checkoutUrl, amountMinor, currency,
            quote.QuoteVersion, "pending", quote.ExpiresAt, card.Brand, card.Last4, null, AgentName: agentName, ProductName: productName,
            AgentVerified: agentVerified, AgentKey: agentVerified ? agentKey : null, CreatedAt: now, UpdatedAt: now, RequiresPreparedSession: requiresPreparedSession,
            RequestedAmountMinor: requestedAmountMinor);
    }

    public async Task<WalletVaultPayment?> ReadWalletVaultPaymentAsync(string ownerId, string id, DateTimeOffset now, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id)) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id,p.owner_id,p.card_id,a.merchant_id,a.merchant_name,p.merchant_host,p.checkout_url,a.amount_minor,a.currency,
                   a.quote_version,p.status,a.expires_at,c.brand,c.last4,p.payment_reference,p.action_url,p.requires_cvv,p.challenge_expires_at,
                   p.agent_name,p.product_name,p.failure_reason,p.product_url,p.requested_amount_minor
            FROM {SchemaPrefix}repay_wallet_vault_payments p
            JOIN {SchemaPrefix}repay_wallet_payment_approvals a ON a.id=p.id AND a.owner_id=p.owner_id
            LEFT JOIN {SchemaPrefix}repay_wallet_vault_cards c ON c.id=p.card_id AND c.user_id=p.owner_id
            WHERE p.id=@id AND p.owner_id=@owner
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@owner)
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        WalletVaultPayment? payment;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            var expires = DateTimeOffset.Parse(r.GetString(11));
            var status = r.GetString(10);
            if (status == "pending" && expires <= now) status = "expired";
            DateTimeOffset? challengeExpires = r.FieldCount > 17 && !r.IsDBNull(17) ? DateTimeOffset.Parse(r.GetString(17)) : null;
            var timedOut = status == "needs_customer_action" && challengeExpires is { } until && until <= now;
            if (timedOut) status = "failed";
            var storedReason = r.FieldCount > 20 && !r.IsDBNull(20) ? r.GetString(20) : null;
            if (status == "expired") storedReason ??= "expired";
            if (timedOut) storedReason = "expired";
            payment = new WalletVaultPayment(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetString(8), r.GetString(9), status, expires,
                r.IsDBNull(12) ? "Card" : r.GetString(12), r.IsDBNull(13) ? "" : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14),
                r.FieldCount > 15 && !r.IsDBNull(15) ? r.GetString(15) : null,
                r.FieldCount > 16 && !r.IsDBNull(16) ? Convert.ToInt32(r.GetValue(16)) != 0 : null,
                challengeExpires,
                status == "needs_customer_action" ? options.Value.WalletBaseUrl.TrimEnd('/') + "/approval/" + id + "/verify/" : null,
                r.FieldCount > 18 && !r.IsDBNull(18) ? r.GetString(18) : null,
                r.FieldCount > 19 && !r.IsDBNull(19) ? r.GetString(19) : null,
                storedReason, RequiresPreparedSession: r.FieldCount > 21 && !r.IsDBNull(21),
                RequestedAmountMinor: r.FieldCount > 22 && !r.IsDBNull(22) ? r.GetInt64(22) : null);
        }
        if (payment.FailureReason == "expired" && payment.Status == "failed" && payment.ChallengeExpiresAt is { } expired && expired <= now)
            await MarkWalletVaultPaymentAsync(ownerId, id, "failed", null, now, ct, reason: "expired");
        return payment;
    }

    public async Task<bool> DenyWalletVaultPaymentAsync(string ownerId, string id, WalletApprovalDecision decision, DateTimeOffset now, CancellationToken ct)
    {
        if (!await DecideWalletApprovalAsync(ownerId, id, decision, now, ct)) return false;
        await SetVaultPaymentStatusAsync(ownerId, id, "denied", null, now, ct, reason: "customer_denied");
        return true;
    }

    public async Task<bool> OwnsWalletVaultCardAsync(string ownerId, string cardId, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(cardId)) return false;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {SchemaPrefix}repay_wallet_vault_cards WHERE id=@id AND user_id=@owner";
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<bool> SetWalletVaultPaymentCardAsync(string ownerId, string paymentId, string cardId, CancellationToken ct)
    {
        if (!await WalletVaultCardAgentEnabledAsync(ownerId, cardId, ct)) return false;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET card_id=@card
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_cvv')
            """;
        Add(cmd, "card", cardId); Add(cmd, "id", paymentId); Add(cmd, "owner", ownerId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> ConsumeWalletVaultPaymentAsync(string ownerId, string id, WalletApprovalDecision decision, DateTimeOffset now, CancellationToken ct)
    {
        if (!await DecideWalletApprovalAsync(ownerId, id, decision, now, ct)) return false;
        return await ConsumeWalletApprovalAsync(ownerId, id, decision, now, ct);
    }

    public async Task<(string Pan, int Month, int Year, string Name)?> OpenWalletVaultCardAsync(string ownerId, string cardId, byte[] kek, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT wrapped_dek,dek_nonce,dek_tag,nonce,ciphertext,tag
            FROM {SchemaPrefix}repay_wallet_vault_cards WHERE id=@id AND user_id=@owner
            """;
        Add(cmd, "id", cardId); Add(cmd, "owner", ownerId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        try
        {
            return VaultCardCrypto.Open(kek, ownerId, cardId,
                Convert.FromBase64String(r.GetString(0)), Convert.FromBase64String(r.GetString(1)), Convert.FromBase64String(r.GetString(2)),
                Convert.FromBase64String(r.GetString(3)), Convert.FromBase64String(r.GetString(4)), Convert.FromBase64String(r.GetString(5)));
        }
        catch (CryptographicException) { return null; }
    }

    public Task MarkWalletVaultPaymentAsync(string ownerId, string id, string status, string? reference, DateTimeOffset now, CancellationToken ct,
        string? actionUrl = null, bool? requiresCvv = null, DateTimeOffset? challengeExpiresAt = null, string? reason = null) =>
        SetVaultPaymentStatusAsync(ownerId, id, status, reference, now, ct, actionUrl, requiresCvv, challengeExpiresAt, reason);

    public async Task<bool> ClaimWalletVaultFillAsync(string ownerId, string id, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET fill_lock=1
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_cvv') AND COALESCE(fill_lock,0)=0
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ReleaseWalletVaultFillAsync(string ownerId, string id, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET fill_lock=0
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_cvv')
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ConsumeChallengeAsync(string ownerId, string id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET challenge_expires_at=@now
            WHERE id=@id AND owner_id=@owner AND status='needs_customer_action'
              AND (challenge_expires_at IS NULL OR challenge_expires_at>@now)
            """;
        Add(cmd, "now", WalletTime(now)); Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private async Task SetVaultPaymentStatusAsync(string ownerId, string id, string status, string? reference, DateTimeOffset now, CancellationToken ct,
        string? actionUrl = null, bool? requiresCvv = null, DateTimeOffset? challengeExpiresAt = null, string? reason = null)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {SchemaPrefix}repay_wallet_vault_payments
            SET status=@status, payment_reference=@ref, filled_at=@now, updated_at=@now, action_url=@action, requires_cvv=@cvv, challenge_expires_at=@challenge, failure_reason=@reason, fill_lock=0
            WHERE id=@id AND owner_id=@owner AND status IN ('pending','needs_cvv','needs_customer_action')
            """;
        Add(cmd, "status", status);
        AddNullable(cmd, "ref", reference);
        Add(cmd, "now", WalletTime(now));
        AddNullable(cmd, "action", actionUrl);
        var cvvParameter = cmd.CreateParameter();
        cvvParameter.ParameterName = "cvv";
        cvvParameter.Value = requiresCvv is null ? DBNull.Value : requiresCvv.Value ? 1 : 0;
        cmd.Parameters.Add(cvvParameter);
        AddNullable(cmd, "challenge", challengeExpiresAt is null ? null : WalletTime(challengeExpiresAt.Value));
        AddNullable(cmd, "reason", reason);
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WalletVaultPayment>> ListWalletVaultPaymentsAsync(string ownerId, int limit, string? cursorCreatedAt, string? cursorId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id,p.owner_id,p.card_id,a.merchant_id,a.merchant_name,p.merchant_host,p.checkout_url,a.amount_minor,a.currency,
                   a.quote_version,p.status,a.expires_at,c.brand,c.last4,p.payment_reference,p.action_url,p.requires_cvv,p.challenge_expires_at,
                   p.agent_name,p.product_name,p.failure_reason,p.agent_key,p.agent_verified,p.created_at,p.updated_at,p.filled_at
            FROM {SchemaPrefix}repay_wallet_vault_payments p
            JOIN {SchemaPrefix}repay_wallet_payment_approvals a ON a.id=p.id AND a.owner_id=p.owner_id
            LEFT JOIN {SchemaPrefix}repay_wallet_vault_cards c ON c.id=p.card_id AND c.user_id=p.owner_id
            WHERE p.owner_id=@owner
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@owner)
              {(cursorCreatedAt is null ? "" : "AND (p.created_at<@cursorAt OR (p.created_at=@cursorAt AND p.id<@cursorId))")}
            ORDER BY p.created_at DESC, p.id DESC
            LIMIT @limit
            """;
        Add(cmd, "owner", ownerId);
        if (cursorCreatedAt is not null)
        {
            Add(cmd, "cursorAt", cursorCreatedAt);
            Add(cmd, "cursorId", cursorId ?? "");
        }
        var limitParameter = cmd.CreateParameter();
        limitParameter.ParameterName = "limit";
        limitParameter.Value = limit;
        cmd.Parameters.Add(limitParameter);
        var rows = new List<WalletVaultPayment>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(ReadHistory(r, now));
        return rows;
    }

    public async Task<WalletVaultPayment?> ReadWalletVaultPaymentHistoryAsync(string ownerId, string id, DateTimeOffset now, CancellationToken ct)
    {
        if (!WalletSecurity.IsOpaqueReviewId(id)) return null;
        var current = await ReadWalletVaultPaymentAsync(ownerId, id, now, ct);
        if (current is null) return null;
        await using var db = CreateConnection(); await db.OpenAsync(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.agent_key,p.agent_verified,p.created_at,p.updated_at,p.filled_at
            FROM {SchemaPrefix}repay_wallet_vault_payments p
            WHERE p.id=@id AND p.owner_id=@owner
            """;
        Add(cmd, "id", id); Add(cmd, "owner", ownerId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var created = DateTimeOffset.Parse(r.GetString(2));
        var updated = !r.IsDBNull(3) ? DateTimeOffset.Parse(r.GetString(3)) : !r.IsDBNull(4) ? DateTimeOffset.Parse(r.GetString(4)) : created;
        var verified = !r.IsDBNull(1) && Convert.ToInt32(r.GetValue(1)) != 0;
        return current with
        {
            AgentKey = verified && !r.IsDBNull(0) ? r.GetString(0) : null,
            AgentVerified = verified,
            CreatedAt = created,
            UpdatedAt = updated
        };
    }

    private WalletVaultPayment ReadHistory(DbDataReader r, DateTimeOffset now)
    {
        var expires = DateTimeOffset.Parse(r.GetString(11));
        var status = r.GetString(10);
        if (status == "pending" && expires <= now) status = "expired";
        DateTimeOffset? challengeExpires = !r.IsDBNull(17) ? DateTimeOffset.Parse(r.GetString(17)) : null;
        var timedOut = status == "needs_customer_action" && challengeExpires is { } until && until <= now;
        if (timedOut) status = "failed";
        var reason = r.IsDBNull(20) ? null : r.GetString(20);
        if (status == "expired") reason ??= "expired";
        if (timedOut) reason = "expired";
        var verified = !r.IsDBNull(22) && Convert.ToInt32(r.GetValue(22)) != 0;
        var created = DateTimeOffset.Parse(r.GetString(23));
        var updated = !r.IsDBNull(24) ? DateTimeOffset.Parse(r.GetString(24)) : !r.IsDBNull(25) ? DateTimeOffset.Parse(r.GetString(25)) : created;
        var id = r.GetString(0);
        return new WalletVaultPayment(id, r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetString(8), r.GetString(9), status, expires,
            r.IsDBNull(12) ? "Card" : r.GetString(12), r.IsDBNull(13) ? "" : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14),
            r.IsDBNull(15) ? null : r.GetString(15),
            r.IsDBNull(16) ? null : Convert.ToInt32(r.GetValue(16)) != 0,
            challengeExpires,
            status == "needs_customer_action" ? options.Value.WalletBaseUrl.TrimEnd('/') + "/approval/" + id + "/verify/" : null,
            r.IsDBNull(18) ? null : r.GetString(18),
            r.IsDBNull(19) ? null : r.GetString(19),
            reason, verified, verified && !r.IsDBNull(21) ? r.GetString(21) : null, created, updated);
    }

    private async Task EnsureVaultPaymentColumnsAsync(DbConnection db)
    {
        foreach (var sql in new[]
        {
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS action_url TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS requires_cvv INTEGER",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS challenge_expires_at TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS failure_reason TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS fill_lock INTEGER",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS agent_key TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS agent_verified INTEGER",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS updated_at TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS product_url TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS quantity INTEGER",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS variant_text TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS order_notes TEXT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS checkout_total_minor BIGINT",
            $"ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD COLUMN IF NOT EXISTS requested_amount_minor BIGINT"
        })
        {
            try
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
            catch (DbException) { }
        }
        if (!string.IsNullOrWhiteSpace(options.Value.DatabaseConnectionString))
        {
            try
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandText = $"""
                    ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments DROP CONSTRAINT IF EXISTS repay_wallet_vault_payments_status_check;
                    ALTER TABLE {SchemaPrefix}repay_wallet_vault_payments ADD CONSTRAINT repay_wallet_vault_payments_status_check
                      CHECK (status IN ('pending','filled','failed','denied','needs_cvv','needs_customer_action'))
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            catch (DbException) { }
        }
    }

    private static void AddNullable(DbCommand cmd, string name, string? value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = (object?)value ?? DBNull.Value;
        cmd.Parameters.Add(parameter);
    }
}
