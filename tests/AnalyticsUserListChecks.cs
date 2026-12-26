using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using RePay.WhatsAppPoc.Services;

public static class AnalyticsUserListChecks
{
    public static async Task RunAsync(Action<bool,string> check)
    {
        var sa=AnalyticsPhone.Describe("966500000123");
        check(sa.Masked=="050 XXXX 0123"&&sa.Country=="SA"&&sa.DialCode=="966","Saudi phone is masked as before; country comes from validated calling code");
        var ae=AnalyticsPhone.Describe("971501234567");
        check(ae.Masked=="+971 XXXX 4567"&&ae.Country=="AE"&&ae.DialCode=="971","International phone shows masked value and country");
        var shared=AnalyticsPhone.Describe("12025550100");
        check(shared.Masked=="+1 XXXX 0100"&&shared.Country is null&&shared.DialCode=="1","Shared calling codes do not guess a country");
        var invalid=AnalyticsPhone.Describe("99912345678");
        check(invalid.Masked=="XXXX 5678"&&invalid.Country is null&&invalid.DialCode is null,"Invalid typed number remains masked without inferred country");
        var missing=AnalyticsPhone.Describe(null);
        check(missing.Masked is null&&missing.Country is null,"Missing phone has no invented country");
        var dir=Path.Combine(Path.GetTempPath(),"repay-analytics-users-"+Guid.NewGuid());
        var options=Options.Create(new RePayOptions{ DataDirectory=dir, AnalyticsPassword="synthetic-only" });
        var store=new ConversationStore(options,new TestEnvironment{ContentRootPath=dir});
        try
        {
            await store.InitializeAsync();
            await store.InitializeWalletAsync();
            // Email-first account with typed number; a separate conversation
            // for that exact number must not become this account's profile.
            const string emailKey="email:synthetic@example.test";
            const string sharedPhone="966500000123";
            const string sameSuffixDifferentCountry="971500000123";
            string userId;
            await using(var session=await store.OpenSessionAsync(emailKey,default))
            {
                session.State.Name="Example Wallet";
                await session.SaveAsync(default);
                userId=session.State.UserId!;
            }
            check(await store.SavePendingWalletPhoneAsync(userId,sharedPhone,default),"Analytics fixture stores unverified pending number");
            await using(var db=new SqliteConnection($"Data Source={Path.Combine(dir,"repay.db")}"))
            {
                await db.OpenAsync();
                await using var cmd=db.CreateCommand();
                cmd.CommandText="INSERT INTO repay_conversations(phone,state) VALUES($phone,$state)";
                cmd.Parameters.AddWithValue("$phone",sharedPhone);
                cmd.Parameters.AddWithValue("$state",JsonSerializer.Serialize(new ConversationState{Name="Example Chat",ConversationCount=2,WaitlistNumber=88}));
                await cmd.ExecuteNonQueryAsync();
                cmd.Parameters["$phone"].Value=sameSuffixDifferentCountry;
                cmd.Parameters["$state"].Value=JsonSerializer.Serialize(new ConversationState{Name="Other Country",WaitlistNumber=89});
                await cmd.ExecuteNonQueryAsync();
            }
            using(var report=JsonDocument.Parse(JsonSerializer.Serialize(await store.AnalyticsAsync(default))))
            {
                var rows=report.RootElement.GetProperty("userList").EnumerateArray().ToArray();
                var wallet=rows.Single(r=>r.GetProperty("userId").GetString()==userId);
                check(rows.Length==3 && rows.Any(r=>r.GetProperty("name").GetString()=="Example Chat")&&rows.Any(r=>r.GetProperty("name").GetString()=="Other Country"),"Analytics includes all distinct account and conversation rows despite matching pending or suffix phone");
                check(wallet.GetProperty("name").GetString()=="Example Wallet"&&wallet.GetProperty("phoneAvatarKey").ValueKind==JsonValueKind.Null,"Analytics does not derive account avatar identity from unverified pending phone");
                check(wallet.GetProperty("mobile").GetString()=="050 XXXX 0123"&&wallet.GetProperty("phoneStatus").GetString()=="pending"&&wallet.GetProperty("phoneCountry").GetString()=="SA","Analytics exposes pending masked phone and labels it as unverified");
                check(!report.RootElement.GetRawText().Contains(sharedPhone),"Analytics response never contains the raw typed phone");
            }
            // A separately verified link may now identify the matching
            // legacy conversation. This fixture modifies only its disposable DB.
            await using(var db=new SqliteConnection($"Data Source={Path.Combine(dir,"repay.db")}"))
            {
                await db.OpenAsync();
                await using var cmd=db.CreateCommand();
                cmd.CommandText="INSERT INTO repay_wallet_linked_phones(user_id,phone,verified_at) VALUES($id,$phone,$at)";
                cmd.Parameters.AddWithValue("$id",userId);
                cmd.Parameters.AddWithValue("$phone",sharedPhone);
                cmd.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }
            await using(var session=await store.OpenSessionAsync(emailKey,default))
            {
                session.State.Name="Edited Wallet";await session.SaveAsync(default);
            }
            using(var report=JsonDocument.Parse(JsonSerializer.Serialize(await store.AnalyticsAsync(default))))
            {
                var wallet=report.RootElement.GetProperty("userList").EnumerateArray().Single(r=>r.GetProperty("userId").GetString()==userId);
                check(wallet.GetProperty("name").GetString()=="Edited Wallet","Analytics exposes profile edits with unchanged account ID");
                check(wallet.GetProperty("phoneStatus").GetString()=="verified"&&wallet.GetProperty("phoneCountry").GetString()=="SA"&&wallet.GetProperty("mobile").GetString()=="050 XXXX 0123","Verified phone state and country follow the account on refresh");
            }
        }
        finally { if(Directory.Exists(dir))Directory.Delete(dir,true); }
    }
}
