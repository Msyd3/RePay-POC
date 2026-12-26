using RePay.WhatsAppPoc.Services;

internal static class WalletDeletionChecks
{
    public static async Task RunAsync(ConversationStore db,Action<bool,string> check)
    {
        var now=new DateTimeOffset(2040,1,1,0,0,0,TimeSpan.Zero);
        var email=$"deletion-{Guid.NewGuid():N}@example.com";
        var otherEmail=$"other-{Guid.NewGuid():N}@example.com";
        // No provider call and no real recipient. All codes are synthetic.
        async Task<(string Token,string Verdict)> Login(string address,DateTimeOffset at)
        {
            var browser=ConversationStore.NewWalletToken();var id=ConversationStore.NewWalletToken();var token=ConversationStore.NewWalletToken();
            check(await db.CreateWalletChallengeAsync(id,ConversationStore.EmailChallengeKey(address),browser,"123456",at,default),"Synthetic deletion login challenge");
            check(await db.MarkWalletEmailAcceptedAsync(id,browser,address,default),"Synthetic accepted email marker");
            return (token,await db.VerifyWalletChallengeDetailedAsync(id,browser,"123456",token,at,default));
        }
        var first=await Login(email,now);
        check(first.Verdict=="ok","First synthetic login");
        var owner=await db.ReadWalletSessionAsync(first.Token,now,default);
        check(owner is not null,"Synthetic account exists");
        check(await db.CompleteWalletRegistrationAsync(owner!,"Test Customer",email,"2026-12",default),"Synthetic registration");
        check((await db.RequestWalletDeletionAsync(first.Token,now.AddMinutes(10),default)).Status=="reauthentication_required","Deletion requires fresh OTP, exact expiry not accepted");
        var second=await Login(email,now.AddMinutes(12));
        var unrelated=await Login(otherEmail,now.AddMinutes(12));
        check(second.Verdict=="ok"&&unrelated.Verdict=="ok","Multiple independent sessions");
        var quote=await db.CreateWalletApprovalAsync(owner!.UserId,"synthetic","Synthetic shop",500,"SAR",now.AddMinutes(12),TimeSpan.FromMinutes(5),default);
        var subscription=new WalletSubscriptionData(null,"Synthetic service",500,"SAR","monthly","2040-01-01","2040-02-01",null);
        var saved=await db.CreateWalletSubscriptionAsync(owner.UserId,subscription,default);
        check(saved is not null,"Subscription exists before deletion request");
        check(await db.AddWalletTestCardAsync(owner.UserId,"mada",default),"Synthetic named card exists before deletion");
        var namedCard=(await db.ReadWalletTestCardsAsync(owner.UserId,default)).Single(c=>c.Brand=="mada");
        check(await db.SetWalletTestCardNicknameAsync(owner.UserId,namedCard.Id,"Travel",null,default)=="ok","Synthetic card nickname saved before deletion");
        var deletion=await db.RequestWalletDeletionAsync(second.Token,now.AddMinutes(13),default);
        check(deletion.Status=="deletion_pending"&&deletion.Deadline==now.AddMinutes(13).AddDays(30),"Confirmed deletion gets exact 30 day deadline");
        check(await db.ReadWalletSessionAsync(first.Token,now.AddMinutes(13),default) is null&&await db.ReadWalletSessionAsync(second.Token,now.AddMinutes(13),default) is null,"All owner sessions immediately revoked");
        check(await db.ReadWalletSessionAsync(unrelated.Token,now.AddMinutes(13),default) is not null,"Other owner unaffected");
        check(await db.ReadWalletApprovalAsync(owner.UserId,quote.Id,now.AddMinutes(13),default) is null,"Pending account cannot see approval");
        check((await db.ListWalletSubscriptionsAsync(owner.UserId,default)).Count==0,"Pending deletion hides subscription records");
        check((await db.ReadWalletTestCardsAsync(owner.UserId,default)).Count==0&&await db.SetWalletTestCardNicknameAsync(owner.UserId,namedCard.Id,"Changed",null,default)=="not_found","Pending deletion hides card metadata and blocks stale nickname writes");
        check(await db.CreateWalletSubscriptionAsync(owner.UserId,subscription,default) is null
            &&await db.UpdateWalletSubscriptionAsync(owner.UserId,saved!.Id,subscription,default) is null
            &&!await db.DeleteWalletSubscriptionAsync(owner.UserId,saved.Id,default)
            &&!await db.ConsumeWalletSubscriptionSearchAsync(owner.UserId,"2040-01-01",default),"Pending deletion blocks stale subscription mutations and provider quota reservation");
        check(!await db.DecideWalletApprovalAsync(owner.UserId,quote.Id,new WalletApprovalDecision(quote.MerchantId,quote.AmountMinor,quote.Currency,quote.QuoteVersion,"approve"),now.AddMinutes(13),default),"Pending account cannot approve a quote");
        check(await db.ClaimWalletErasureAsync(now.AddDays(29),default) is null,"Not due before 30 day deadline");
        // An OTP request alone does not unblock access; even successful OTP
        // mints ONLY a restricted restoration credential.
        var restricted=await Login(email,now.AddDays(1));
        check(restricted.Verdict=="deletion_pending","Fresh OTP returns restricted restoration state");
        check(await db.ReadWalletSessionAsync(restricted.Token,now.AddDays(1),default) is null,"Restricted credential cannot access wallet");
        check(await db.ReadWalletRestoreDeadlineAsync(restricted.Token,now.AddDays(1),default)==deletion.Deadline,"Restricted credential sees only its deadline");
        var wrong=await db.RestoreWalletDeletionAsync(unrelated.Token,ConversationStore.NewWalletToken(),now.AddDays(1),true,default);
        check(wrong.Status=="session_expired","Other user's token cannot restore account");
        var fresh=ConversationStore.NewWalletToken();
        check((await db.RestoreWalletDeletionAsync(restricted.Token,fresh,now.AddDays(1),true,default)).Status=="verified","Explicit restoration rotates to normal session");
        check((await db.ReadWalletSessionAsync(fresh,now.AddDays(1),default))?.UserId==owner.UserId,"Restored owner identity preserved");
        check((await db.ListWalletSubscriptionsAsync(owner.UserId,default)).Any(x=>x.Id==saved!.Id),"Restored account may access unchanged subscription metadata");
        check((await db.ReadWalletTestCardsAsync(owner.UserId,default)).Single(c=>c.Id==namedCard.Id).Nickname=="Travel","Restoration preserves existing nickname");
        check((await db.RestoreWalletDeletionAsync(restricted.Token,ConversationStore.NewWalletToken(),now.AddDays(1),true,default)).Status!="verified","Restricted token cannot be replayed");
        // Request again, then verify deadline enforcement on fresh login,
        // claim lease and final indexed sweep on disposable test records.
        var secondDeletion=await db.RequestWalletDeletionAsync(fresh,now.AddDays(1).AddMinutes(1),default);
        check(secondDeletion.Deadline is not null,"Restored user may explicitly delete again");
        var deadline=secondDeletion.Deadline!.Value;
        var last=await Login(email,deadline.AddMinutes(-1));
        check(last.Verdict=="deletion_pending","OTP before deadline remains restricted");
        check((await db.RestoreWalletDeletionAsync(last.Token,ConversationStore.NewWalletToken(),deadline,true,default)).Status=="deletion_expired","Restore rejected at exact deadline");
        var claim=await db.ClaimWalletErasureAsync(deadline,default);
        check(claim?.UserId==owner.UserId,"Only due synthetic account claimed");
        check(await db.ClaimWalletErasureAsync(deadline,default) is null,"Active durable lease prevents duplicate worker");
        // Simulate coordinator success for synthetic data only.
        check(await db.CompleteWalletErasureAsync(claim!,deadline,default),"Final owner-indexed sweep succeeds");
        check(!await db.CompleteWalletErasureAsync(claim!,deadline,default),"Repeat sweep is idempotently rejected");
        check(await db.FindWalletAccountByEmailAsync(email,default) is null&&await db.FindWalletAccountByEmailAsync(otherEmail,default) is not null,"Purged account no longer resolves; other owner remains");
        check(await db.ReadWalletSessionAsync(fresh,deadline,default) is null,"Revoked session remains dead after purge");
        check((await db.ListWalletSubscriptionsAsync(owner.UserId,default)).Count==0,"Purged account cannot access former subscriptions");
        check((await db.ReadWalletTestCardsAsync(owner.UserId,default)).Count==0,"Purged account cannot access former test-card nicknames");
        check(!new RePayOptions().WalletAccountDeletionEnabled,"Deletion requests disabled by default pending coordinator");
    }
}
