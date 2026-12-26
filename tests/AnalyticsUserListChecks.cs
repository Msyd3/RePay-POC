using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using RePay.WhatsAppPoc.Services;

public static class AnalyticsUserListChecks
{
    public static async Task RunAsync(Action<bool,string> check)
    {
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
                userId=session.State.UserId!;
                await session.SaveAsync(default);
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
            }
            await using(var session=await store.OpenSessionAsync(emailKey,default))
            {
                session.State.Name="Edited Wallet";await session.SaveAsync(default);
            }
            using(var report=JsonDocument.Parse(JsonSerializer.Serialize(await store.AnalyticsAsync(default))))
            {
                var wallet=report.RootElement.GetProperty("userList").EnumerateArray().Single(r=>r.GetProperty("userId").GetString()==userId);
                check(wallet.GetProperty("name").GetString()=="Edited Wallet","Analytics exposes profile edits with unchanged account ID");
            }
        }
        finally { if(Directory.Exists(dir))Directory.Delete(dir,true); }
    }
}
