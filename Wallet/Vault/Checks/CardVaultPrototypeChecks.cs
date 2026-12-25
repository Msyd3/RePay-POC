using System.Security.Cryptography;
using RePay.Vault;

// Only public gateway test fixtures; no real PAN, CVV, network or database.
internal static class CardVaultPrototypeChecks
{
    public static void Run(Action<bool,string> check)
    {
        var material = RandomNumberGenerator.GetBytes(32);
        using var keys = new KeyRingMasterKeyProvider(1, new Dictionary<int,byte[]> { [1]=material });
        CryptographicOperations.ZeroMemory(material);
        void Denied(Action op, string label)
        {
            try { op(); }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or ArgumentException or CryptographicException)
            { check(true,label); return; }
            check(false,label);
        }
        var options = new CardVaultOptions { Enabled=true, TestFixturesEnabled=true };
        var clock = new DateTimeOffset(2026,12,25,0,0,0,TimeSpan.Zero);
        Denied(() => new CardVaultService(new InMemoryCardVaultStore(),keys,
            options with { RealCardsEnabled=true, PciAttested=true }),"Prototype refuses real-card flags even if a config claims PCI attestation");
        var vault = new CardVaultService(new InMemoryCardVaultStore(),keys,options,()=>clock);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var card = vault.Enroll(owner,"4242424242424242",12,2099,true);
        var mada = vault.Enroll(owner,"5297410000000002",12,2099,true);
        check(mada.Brand=="mada" && mada.Last4=="0002","Public mada fixture displays the correct network");
        check(vault.AgentListCards(other).Count==0,"Prototype masks and isolates fixture cards by owner");
        Denied(()=>vault.MintGrant(other,card.Id,"merchant-a",15000,"SAR","session-a"),"Unrelated user cannot mint fixture grant");
        Denied(()=>vault.MintGrant(owner,card.Id,"merchant-a",15000,"invalid","session-a"),"Fixture grant rejects malformed currency");
        var grant=vault.MintGrant(owner,card.Id,"merchant-a",15000,"SAR","session-a");
        Denied(()=>vault.Redeem(VaultRole.Agent,grant,"merchant-a",15000,"SAR","session-a"),"Agent cannot redeem private filler grant");
        Denied(()=>vault.Redeem(VaultRole.Filler,grant,"merchant-a",15000,"USD","session-a"),"Filler rejects a changed currency");
        Denied(()=>vault.Redeem(VaultRole.Filler,grant,"merchant-a",15000,"SAR","session-a"),"Currency mismatch consumes fixture grant");
        var next=vault.MintGrant(owner,card.Id,"merchant-a",15000,"SAR","session-a");
        var filled=vault.Redeem(VaultRole.Filler,next,"merchant-a",15000,"SAR","session-a");
        check(filled.Number=="4242424242424242","Authorized private filler redeems only the fixture");
        Denied(()=>vault.Redeem(VaultRole.Filler,next,"merchant-a",15000,"SAR","session-a"),"Fixture grant cannot be replayed");

        Denied(()=>vault.IssueAliases(owner,card.Id,"http://shop.example",15000,"SAR","session-a"),"Alias simulation rejects plaintext HTTP");
        Denied(()=>vault.IssueAliases(owner,card.Id,"https://shop.example:444",15000,"SAR","session-a"),"Alias simulation rejects alternate ports");
        Denied(()=>vault.IssueAliases(owner,card.Id,"https://shop.example@other.example",15000,"SAR","session-a"),"Alias simulation rejects URL userinfo");
        Denied(()=>vault.IssueAliases(owner,card.Id,"https://shop.example/redirect",15000,"SAR","session-a"),"Alias simulation accepts exact origins, not paths");
        Denied(()=>vault.IssueAliases(owner,card.Id,"https://127.0.0.1",15000,"SAR","session-a"),"Alias simulation rejects IP origins");
        var alias=vault.IssueAliases(owner,card.Id,"https://shop.example:443",15000,"SAR","session-a");
        var body=System.Text.Json.JsonSerializer.Serialize(new { number=alias.PanAlias });
        check(alias.PanAlias!="4242424242424242" && alias.MerchantHost=="shop.example","Only a synthetic alias is returned to the simulated agent");
        Denied(()=>vault.ProxySwap(VaultRole.Proxy,"https://shop.example","session-a",15000,"USD",body),"Proxy simulation rejects changed currency");
        Denied(()=>vault.ProxySwap(VaultRole.Proxy,"https://shop.example","session-a",15000,"SAR",body),"Changed currency burns fixture alias");
        var alias2=vault.IssueAliases(owner,card.Id,"shop.example",15000,"SAR","session-a");
        var body2=System.Text.Json.JsonSerializer.Serialize(new { number=alias2.PanAlias });
        Denied(()=>vault.ProxySwap(VaultRole.Proxy,"https://other.example","session-a",15000,"SAR",body2),"Proxy simulation rejects different origin");
        var alias3=vault.IssueAliases(owner,card.Id,"shop.example",15000,"SAR","session-a");
        var body3=System.Text.Json.JsonSerializer.Serialize(new { number=alias3.PanAlias });
        clock=clock.AddMinutes(11);
        Denied(()=>vault.ProxySwap(VaultRole.Proxy,"shop.example","session-a",15000,"SAR",body3),"Alias expires before fixture redemption");
        check(!System.Text.Json.JsonSerializer.Serialize(vault.Audit).Contains("4242424242424242"),"Prototype audit omits the public test card number");
    }
}
