using RePay.WhatsAppPoc.Services;

internal static class WalletCardNicknameChecks
{
    public static async Task RunAsync(ConversationStore db,string owner,Action<bool,string> check)
    {
        check(WalletCardNickname.TryNormalize("  بطاقة   السفر  ",out var normalized)&&normalized=="بطاقة السفر","Arabic display label normalized");
        check(WalletCardNickname.TryNormalize("Work Card 2026",out var english)&&english=="Work Card 2026","English label with short date accepted");
        check(WalletCardNickname.TryNormalize(null,out var empty)&&empty is null&&WalletCardNickname.TryNormalize("  ",out empty)&&empty is null,"Null or empty nickname resets to default");
        foreach(var invalid in new[]{"4242 4242 4242 4242","Card 4242-4242-4242-4242","بطاقة ٤٢٤٢٤٢٤٢٤٢٤٢٤٢٤٢","CVV 123","رمز التحقق 123","123","hello@example.com","<b>card</b>","card\nname","card\u202Ename",new string('a',41)})
            check(!WalletCardNickname.TryNormalize(invalid,out _),"Nickname rejects credentials, control/markup, excessive length or PAN-like input");

        check(await db.AddWalletTestCardAsync(owner,"visa",default),"Synthetic legacy card available for nickname");
        var legacy=(await db.ReadWalletTestCardsAsync(owner,default)).Single(c=>c.Brand=="Visa");
        check(legacy.Nickname is null,"Existing fixture default nickname null");
        check(await db.SetWalletTestCardNicknameAsync(owner,legacy.Id,"  بطاقة العمل  ",null,default)=="ok","Owner persists legacy nickname");
        check((await db.ReadWalletTestCardsAsync(owner,default)).Single(c=>c.Id==legacy.Id).Nickname=="بطاقة العمل","Stored nickname survives a fresh database read");
        check(await db.SetWalletTestCardNicknameAsync(owner,Guid.NewGuid().ToString("N"),"Missing",null,default)=="not_found","Unknown legacy fixture cannot acquire metadata");
        check(await db.SetWalletTestCardNicknameAsync(owner,legacy.Id,null,null,default)=="ok"&&(await db.ReadWalletTestCardsAsync(owner,default)).Single(c=>c.Id==legacy.Id).Nickname is null,"Legacy nickname reset restores default");
        check(await db.SetWalletTestCardNicknameAsync(owner,legacy.Id,"Work",null,default)=="ok"&&await db.RemoveWalletTestCardAsync(owner,legacy.Id,default),"Delete legacy fixture and its nickname");
        check(await db.AddWalletTestCardAsync(owner,"visa",default),"Re-add synthetic fixture");
        var replacement=(await db.ReadWalletTestCardsAsync(owner,default)).Single(c=>c.Brand=="Visa");
        check(replacement.Id!=legacy.Id&&replacement.Nickname is null,"New card ID does not inherit deleted nickname");
        check(await db.RemoveWalletTestCardAsync(owner,replacement.Id,default),"Clean synthetic legacy record");

        var id=Guid.NewGuid().ToString("N");var missing=Guid.NewGuid().ToString("N");
        Task<string[]?> listed(CancellationToken ct)=>Task.FromResult<string[]?>([id]);
        Task<string[]?> unavailable(CancellationToken ct)=>Task.FromResult<string[]?>(null);
        check(await db.SetWalletTestCardNicknameAsync(owner,id,"Travel",listed,default)=="ok","Vault nickname uses only signed owner-list evidence");
        check(await db.SetWalletTestCardNicknameAsync(owner,missing,"Foreign",listed,default)=="not_found","Unknown/foreign vault card denied");
        check(await db.SetWalletTestCardNicknameAsync(owner,id,"Changed",unavailable,default)=="unavailable","Provider failure cannot update nickname");
        check((await db.ReadVaultTestCardNicknamesAsync(owner,default)).GetValueOrDefault(id)=="Travel","Persisted vault nickname remains after provider failure");
        check(await db.RemoveVaultCardWithNicknameAsync(owner,id,_=>Task.FromResult(503),default)==503&&(await db.ReadVaultTestCardNicknamesAsync(owner,default)).ContainsKey(id),"Uncertain remote deletion preserves local metadata");
        check(await db.RemoveVaultCardWithNicknameAsync(owner,id,_=>Task.FromResult(204),default)==204&&!(await db.ReadVaultTestCardNicknamesAsync(owner,default)).ContainsKey(id),"Confirmed remote deletion removes nickname");
        check(await db.SetWalletTestCardNicknameAsync(owner,id,"Stale",listed,default)=="ok","Create metadata fixture for reconciliation");
        await db.ReconcileVaultCardNicknamesAsync(owner,_=>Task.FromResult<string[]?>([]),default);
        check(!(await db.ReadVaultTestCardNicknamesAsync(owner,default)).ContainsKey(id),"Fresh authoritative empty list prunes stale metadata");
    }
}
