using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

// Internal immutable quote. Only a trusted server-side merchant adapter may
// create one; no public create/execute payment endpoint is mapped.
public sealed record WalletApproval(string Id, string OwnerId, string MerchantId, string MerchantName,
    long AmountMinor, string Currency, string QuoteVersion, string Status, DateTimeOffset ExpiresAt);
public sealed record WalletApprovalDecision(string? MerchantId, long AmountMinor, string? Currency, string? QuoteVersion, string? Decision, string? Cvv = null, System.Text.Json.JsonElement? Webauthn = null, string? CardId = null);

public sealed partial class ConversationStore
{
    private static void AddApprovalAmount(DbCommand cmd,long amountMinor)
    {
        var parameter=cmd.CreateParameter();parameter.ParameterName="@amount";parameter.DbType=System.Data.DbType.Int64;parameter.Value=amountMinor;cmd.Parameters.Add(parameter);
    }

    private async Task InitializeWalletApprovalsAsync(DbConnection db)
    {
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_payment_approvals (
                id TEXT PRIMARY KEY, owner_id TEXT NOT NULL, merchant_id TEXT NOT NULL, merchant_name TEXT NOT NULL,
                amount_minor BIGINT NOT NULL CHECK(amount_minor>0), currency TEXT NOT NULL CHECK(currency='SAR'),
                quote_version TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('pending','approved','denied','consumed')),
                created_at TEXT NOT NULL, expires_at TEXT NOT NULL, decided_at TEXT, consumed_at TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText=$"CREATE INDEX IF NOT EXISTS repay_wallet_approval_owner ON {SchemaPrefix}repay_wallet_payment_approvals(owner_id,expires_at)";
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<WalletApproval> CreateWalletApprovalAsync(string ownerId,string merchantId,string merchantName,long amountMinor,
        string currency,DateTimeOffset now,TimeSpan lifetime,CancellationToken ct)
    {
        if(!Guid.TryParse(ownerId,out _) || string.IsNullOrWhiteSpace(merchantId) || merchantId.Length>100
            || merchantId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-'&&c!='_')
            || string.IsNullOrWhiteSpace(merchantName)||merchantName.Length>120||merchantName.Any(char.IsControl)
            || currency!="SAR" || amountMinor is <=0 or >9007199254740991L
            || lifetime<=TimeSpan.Zero || lifetime>TimeSpan.FromMinutes(5))
            throw new ArgumentException("Invalid approval quote.");
        var quote=new WalletApproval(Guid.NewGuid().ToString("N"),ownerId,merchantId,merchantName,amountMinor,currency,
            Guid.NewGuid().ToString("N"),"pending",now+lifetime);
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,ownerId,ct)||await PendingDeletionAsync(db,tx,ownerId,ct) is not null)throw new InvalidOperationException("Approval owner unavailable.");
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            INSERT INTO {SchemaPrefix}repay_wallet_payment_approvals
              (id,owner_id,merchant_id,merchant_name,amount_minor,currency,quote_version,status,created_at,expires_at)
            SELECT @id,@owner,@merchant,@name,@amount,@currency,@version,'pending',@now,@expires
            WHERE EXISTS(SELECT 1 FROM {SchemaPrefix}repay_user_identities WHERE user_id=@owner)
            """;
        Add(cmd,"id",quote.Id);Add(cmd,"owner",ownerId);Add(cmd,"merchant",merchantId);Add(cmd,"name",merchantName);
        AddApprovalAmount(cmd,amountMinor);Add(cmd,"currency",currency);Add(cmd,"version",quote.QuoteVersion);
        Add(cmd,"now",WalletTime(now));Add(cmd,"expires",WalletTime(quote.ExpiresAt));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Approval owner unavailable.");
        await AppendWalletAuditAsync(db,tx,ownerId,"approval.created",now,ct);
        await tx.CommitAsync(ct);return quote;
    }

    public async Task<WalletApproval?> ReadWalletApprovalAsync(string ownerId,string id,DateTimeOffset now,CancellationToken ct)
    {
        if(!WalletSecurity.IsOpaqueReviewId(id))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT id,owner_id,merchant_id,merchant_name,amount_minor,currency,quote_version,status,expires_at
            FROM {SchemaPrefix}repay_wallet_payment_approvals WHERE id=@id AND owner_id=@owner AND expires_at>@now AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@owner)
            """;
        Add(cmd,"id",id);Add(cmd,"owner",ownerId);Add(cmd,"now",WalletTime(now));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new WalletApproval(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
            r.GetInt64(4),r.GetString(5),r.GetString(6),r.GetString(7),DateTimeOffset.Parse(r.GetString(8))) : null;
    }

    // Exact quote identity, authenticated owner, strict expiry, and atomic
    // compare-and-set. A stale/mismatched/duplicate decision fails closed.
    public Task<bool> DecideWalletApprovalAsync(string ownerId,string id,WalletApprovalDecision request,DateTimeOffset now,CancellationToken ct) =>
        request.Decision is "approve" or "deny"
            ? TransitionWalletApprovalAsync(ownerId,id,request,"pending",request.Decision=="approve"?"approved":"denied",now,ct)
            : Task.FromResult(false);

    // Reservation only. No merchant charge or payment credentials are handled
    // here. A future execution adapter must use the approval ID as its stable
    // provider idempotency key and reconcile ambiguous provider responses.
    public Task<bool> ConsumeWalletApprovalAsync(string ownerId,string id,WalletApprovalDecision quote,DateTimeOffset now,CancellationToken ct) =>
        TransitionWalletApprovalAsync(ownerId,id,quote,"approved","consumed",now,ct);

    private async Task<bool> TransitionWalletApprovalAsync(string ownerId,string id,WalletApprovalDecision quote,
        string previous,string next,DateTimeOffset now,CancellationToken ct)
    {
        if(!WalletSecurity.IsOpaqueReviewId(id)||!WalletSecurity.IsOpaqueReviewId(quote.QuoteVersion)
            ||quote.AmountMinor<=0||quote.Currency!="SAR"||string.IsNullOrWhiteSpace(quote.MerchantId))return false;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await LockWalletAccountAsync(db,tx,ownerId,ct)||await PendingDeletionAsync(db,tx,ownerId,ct) is not null)return false;
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        var dateColumn=next=="consumed"?"consumed_at":"decided_at"; // only two internal constants
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_payment_approvals SET status=@next,{dateColumn}=@now
            WHERE id=@id AND owner_id=@owner AND merchant_id=@merchant AND amount_minor=@amount
              AND currency=@currency AND quote_version=@version AND status=@previous AND expires_at>@now
            """;
        Add(cmd,"next",next);Add(cmd,"now",WalletTime(now));Add(cmd,"id",id);Add(cmd,"owner",ownerId);
        Add(cmd,"merchant",quote.MerchantId);AddApprovalAmount(cmd,quote.AmountMinor);Add(cmd,"currency",quote.Currency!);
        Add(cmd,"version",quote.QuoteVersion!);Add(cmd,"previous",previous);
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        await AppendWalletAuditAsync(db,tx,ownerId,"approval."+next,now,ct);
        await tx.CommitAsync(ct);return true;
    }
}
