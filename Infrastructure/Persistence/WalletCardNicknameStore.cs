using System.Data.Common;

namespace RePay.WhatsAppPoc.Services;

// Display metadata lives in the authenticated gateway, not the card vault.
// All mutations serialize against the canonical account row and deletion
// marker. For vault cards, the existing signed/verified fixture list is
// the ownership authority and no nickname is ever sent to the vault.
public sealed partial class ConversationStore
{
    private async Task InitializeWalletCardNicknamesAsync(DbConnection db)
    {
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_test_card_nicknames (
                user_id TEXT NOT NULL REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE,
                backend TEXT NOT NULL CHECK(backend IN ('legacy','vault')),
                card_id TEXT NOT NULL CHECK(length(card_id)=32),
                nickname TEXT NOT NULL CHECK(length(nickname) BETWEEN 1 AND 40),
                PRIMARY KEY(user_id,backend,card_id)
            )
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<bool> CardMetadataOwnerActiveAsync(DbConnection db,DbTransaction tx,string userId,CancellationToken ct)=>
        await LockWalletAccountAsync(db,tx,userId,ct)&&await PendingDeletionAsync(db,tx,userId,ct) is null;

    private async Task<Dictionary<string,string>> ReadCardNicknamesAsync(DbConnection db,DbTransaction? tx,string userId,string backend,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            SELECT card_id,nickname FROM {SchemaPrefix}repay_wallet_test_card_nicknames
            WHERE user_id=@user AND backend=@backend
            AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@user)
            """;
        Add(cmd,"user",userId);Add(cmd,"backend",backend);
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))if(WalletCardNickname.TryNormalize(r.GetString(1),out var label)&&label is not null)names[r.GetString(0)]=label;
        return names;
    }
    public async Task<Dictionary<string,string>> ReadVaultTestCardNicknamesAsync(string userId,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);
        return await ReadCardNicknamesAsync(db,null,userId,"vault",ct);
    }

    private async Task DeleteCardNicknameAsync(DbConnection db,DbTransaction tx,string userId,string backend,string cardId,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_test_card_nicknames WHERE user_id=@user AND backend=@backend AND card_id=@card";
        Add(cmd,"user",userId);Add(cmd,"backend",backend);Add(cmd,"card",cardId);await cmd.ExecuteNonQueryAsync(ct);
    }
    private async Task PruneVaultNicknamesLockedAsync(DbConnection db,DbTransaction tx,string userId,IReadOnlyCollection<string> verifiedCards,CancellationToken ct)
    {
        var existing=await ReadCardNicknamesAsync(db,tx,userId,"vault",ct);
        foreach(var id in existing.Keys)
            if(!verifiedCards.Contains(id))await DeleteCardNicknameAsync(db,tx,userId,"vault",id,ct);
    }
    // Reconcile only on detecting stale rows after an authoritative list.
    // Re-read the list under the owner lock to avoid pruning a concurrently
    // created nickname using an older provider list. No guessed deletes.
    public async Task ReconcileVaultCardNicknamesAsync(string userId,Func<CancellationToken,Task<string[]?>> list,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await CardMetadataOwnerActiveAsync(db,tx,userId,ct))return;
        if(await list(ct) is not {} ids)return;
        await PruneVaultNicknamesLockedAsync(db,tx,userId,ids,ct);await tx.CommitAsync(ct);
    }
    public async Task<string> SetWalletTestCardNicknameAsync(string userId,string cardId,string? nickname,
        Func<CancellationToken,Task<string[]?>>? vaultList,CancellationToken ct)
    {
        if(!WalletSecurity.IsOpaqueReviewId(cardId)||!WalletCardNickname.TryNormalize(nickname,out var normalized))return "invalid";
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await CardMetadataOwnerActiveAsync(db,tx,userId,ct))return "not_found";
        var backend=vaultList is null?"legacy":"vault";
        if(vaultList is not null)
        {
            var ids=await vaultList(ct);
            if(ids is null)return "unavailable";
            await PruneVaultNicknamesLockedAsync(db,tx,userId,ids,ct);
            if(!ids.Contains(cardId)){await tx.CommitAsync(ct);return "not_found";}
        }
        else
        {
            await using var owns=db.CreateCommand();owns.Transaction=tx;
            owns.CommandText=$"SELECT fixture FROM {SchemaPrefix}repay_wallet_test_cards WHERE user_id=@user AND id=@card";
            Add(owns,"user",userId);Add(owns,"card",cardId);
            if(await owns.ExecuteScalarAsync(ct) is not string fixture||!ValidTestCardFixture(fixture))return "not_found";
        }
        if(normalized is null)await DeleteCardNicknameAsync(db,tx,userId,backend,cardId,ct);
        else
        {
            await using var cmd=db.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText=$"""
                INSERT INTO {SchemaPrefix}repay_wallet_test_card_nicknames(user_id,backend,card_id,nickname)
                VALUES(@user,@backend,@card,@name)
                ON CONFLICT(user_id,backend,card_id) DO UPDATE SET nickname=excluded.nickname
                """;
            Add(cmd,"user",userId);Add(cmd,"backend",backend);Add(cmd,"card",cardId);Add(cmd,"name",normalized);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await AppendWalletAuditAsync(db,tx,userId,"test-card.nickname.updated",DateTimeOffset.UtcNow,ct);
        await tx.CommitAsync(ct);return "ok";
    }

    // Vault delete and nickname changes share the same owner lock. Clean
    // local metadata only after the signed owner-specific provider operation
    // confirms removal or not-found. Any uncertain provider failure retains
    // metadata until a successful authoritative reconciliation.
    public async Task<int> RemoveVaultCardWithNicknameAsync(string userId,string cardId,
        Func<CancellationToken,Task<int>> remove,CancellationToken ct)
    {
        if(!WalletSecurity.IsOpaqueReviewId(cardId))return 400;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        if(!await CardMetadataOwnerActiveAsync(db,tx,userId,ct))return 404;
        var status=await remove(ct);
        if(status is not (204 or 404))return status;
        await DeleteCardNicknameAsync(db,tx,userId,"vault",cardId,ct);
        await tx.CommitAsync(ct);return status;
    }
}
