using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

public sealed partial class ConversationStore
{
    private async Task InitializeWalletSubscriptionsAsync(DbConnection db)
    {
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_subscriptions (
                id TEXT PRIMARY KEY,
                user_id TEXT NOT NULL REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE,
                service_id TEXT,
                name TEXT NOT NULL CHECK(length(name) BETWEEN 1 AND 100),
                amount_minor INTEGER NOT NULL CHECK(amount_minor BETWEEN 0 AND 999999999),
                currency TEXT NOT NULL CHECK(currency IN ('SAR','USD','EUR','GBP','AED','KWD','BHD','OMR','QAR','JPY','CAD','AUD','CHF','INR','CNY','EGP','JOD')),
                billing_interval TEXT NOT NULL CHECK(billing_interval IN ('daily','weekly','monthly','yearly')),
                started_date TEXT NOT NULL,
                next_payment_date TEXT NOT NULL CHECK(next_payment_date >= started_date),
                trial_end_date TEXT CHECK(trial_end_date IS NULL OR trial_end_date = next_payment_date)
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText=$"CREATE INDEX IF NOT EXISTS repay_wallet_subscriptions_owner_date ON {SchemaPrefix}repay_wallet_subscriptions(user_id,next_payment_date,id)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText=$"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_subscription_search_budget (
                user_id TEXT PRIMARY KEY REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE,
                budget_date TEXT NOT NULL,
                used INTEGER NOT NULL CHECK(used BETWEEN 1 AND 20)
            )
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<WalletSubscription>> ListWalletSubscriptionsAsync(string userId,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT id,service_id,name,amount_minor,currency,billing_interval,started_date,next_payment_date,trial_end_date
            FROM {SchemaPrefix}repay_wallet_subscriptions WHERE user_id=@user
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@user)
            ORDER BY next_payment_date,id LIMIT {WalletSubscriptionValidator.MaxPerOwner}
            """;
        Add(cmd,"user",userId);
        var items=new List<WalletSubscription>();
        await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))items.Add(new(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.GetString(2),
            r.GetInt32(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.IsDBNull(8)?null:r.GetString(8)));
        return items;
    }

    private static void BindSubscription(DbCommand cmd,string userId,string id,WalletSubscriptionData value)
    {
        Add(cmd,"user",userId);Add(cmd,"id",id);
        // Empty string is not persisted: NULLIF preserves null for optional metadata.
        Add(cmd,"service",value.ServiceId??"");Add(cmd,"name",value.Name);
        Add(cmd,"amount",value.AmountMinor);Add(cmd,"currency",value.Currency);
        Add(cmd,"interval",value.Interval);Add(cmd,"started",value.StartedDate);
        Add(cmd,"next",value.NextPaymentDate);Add(cmd,"trial",value.TrialEndDate??"");
    }

    public async Task<WalletSubscription?> CreateWalletSubscriptionAsync(string userId,WalletSubscriptionData value,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // Serialize both quota and deletion state on the canonical account
        // row across replicas, even if a request passed auth before deletion.
        if(!await LockWalletAccountAsync(db,tx,userId,ct)||await PendingDeletionAsync(db,tx,userId,ct) is not null)return null;
        Add(cmd,"user",userId);
        cmd.CommandText=$"SELECT COUNT(*) FROM {SchemaPrefix}repay_wallet_subscriptions WHERE user_id=@user";
        if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))>=WalletSubscriptionValidator.MaxPerOwner)return null;
        var id=Guid.NewGuid().ToString("N");
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            INSERT INTO {SchemaPrefix}repay_wallet_subscriptions(id,user_id,service_id,name,amount_minor,currency,billing_interval,started_date,next_payment_date,trial_end_date)
            VALUES(@id,@user,NULLIF(@service,''),@name,@amount,@currency,@interval,@started,@next,NULLIF(@trial,''))
            """;
        BindSubscription(cmd,userId,id,value);
        await cmd.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
        return WalletSubscription.From(id,value);
    }
    public async Task<WalletSubscription?> UpdateWalletSubscriptionAsync(string userId,string id,WalletSubscriptionData value,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,userId,ct)||await PendingDeletionAsync(db,tx,userId,ct) is not null)return null;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_subscriptions
            SET service_id=NULLIF(@service,''),name=@name,amount_minor=@amount,currency=@currency,
                billing_interval=@interval,started_date=@started,next_payment_date=@next,trial_end_date=NULLIF(@trial,'')
            WHERE user_id=@user AND id=@id
            """;
        BindSubscription(cmd,userId,id,value);
        var updated=await cmd.ExecuteNonQueryAsync(ct)==1;await tx.CommitAsync(ct);
        return updated?WalletSubscription.From(id,value):null;
    }
    public async Task<bool> DeleteWalletSubscriptionAsync(string userId,string id,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,userId,ct)||await PendingDeletionAsync(db,tx,userId,ct) is not null)return false;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_subscriptions WHERE user_id=@user AND id=@id";
        Add(cmd,"user",userId);Add(cmd,"id",id);
        var changed=await cmd.ExecuteNonQueryAsync(ct)==1;await tx.CommitAsync(ct);return changed;
    }
    // Daily owner budget is bounded and shared across replicas. No query text
    // is persisted; reset atomically on the next Riyadh calendar day.
    public async Task<bool> ConsumeWalletSubscriptionSearchAsync(string userId,string day,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,userId,ct)||await PendingDeletionAsync(db,tx,userId,ct) is not null)return false;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            INSERT INTO {SchemaPrefix}repay_wallet_subscription_search_budget(user_id,budget_date,used)
            VALUES(@user,@day,1)
            ON CONFLICT(user_id) DO UPDATE SET budget_date=excluded.budget_date,
              used=CASE WHEN repay_wallet_subscription_search_budget.budget_date=excluded.budget_date
                        THEN repay_wallet_subscription_search_budget.used+1 ELSE 1 END
            WHERE repay_wallet_subscription_search_budget.budget_date<excluded.budget_date
               OR (repay_wallet_subscription_search_budget.budget_date=excluded.budget_date AND repay_wallet_subscription_search_budget.used<20)
            """;
        Add(cmd,"user",userId);Add(cmd,"day",day);
        var changed=await cmd.ExecuteNonQueryAsync(ct)==1;await tx.CommitAsync(ct);return changed;
    }
}
