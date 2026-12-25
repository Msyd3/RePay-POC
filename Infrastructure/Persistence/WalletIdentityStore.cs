using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletPrincipal(string UserId, string Phone);
public sealed record WalletAvatar(string Id);
public sealed record WalletProfile(string UserId, string FullName, string? Email, string Phone, WalletAvatar? Avatar, string? PublicId,bool RegistrationRequired=false);
public sealed record WalletTestCard(string Id,string Brand,string Last4);
public sealed partial class ConversationStore
{
    // No account table duplication. Wallet credentials reference the same
    // canonical user_id used by WhatsApp and the OS.
    public async Task InitializeWalletAsync()
    {
        await using var db=CreateConnection();
        await db.OpenAsync();
        await using var cmd=db.CreateCommand();
        foreach(var sql in new[]{
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_challenges (id TEXT PRIMARY KEY,phone TEXT NOT NULL UNIQUE,browser_hash TEXT NOT NULL,pin_hash TEXT NOT NULL,created_at TEXT NOT NULL,expires_at TEXT NOT NULL,attempts INTEGER NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_sms_acceptances (challenge_id TEXT PRIMARY KEY)",
            // Email channel marker + provider acceptance, mirroring the SMS
            // table so SMS acceptance semantics stay exactly as they were.
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_email_challenges (challenge_id TEXT PRIMARY KEY,email TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_sessions (token_hash TEXT PRIMARY KEY,user_id TEXT NOT NULL,expires_at TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_test_cards (id TEXT PRIMARY KEY,user_id TEXT NOT NULL,fixture TEXT NOT NULL,created_at TEXT NOT NULL,UNIQUE(user_id,fixture))",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_contact_emails (user_id TEXT PRIMARY KEY,email TEXT NOT NULL,created_at TEXT NOT NULL,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_preferences (user_id TEXT PRIMARY KEY,avatar_id TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_session_activity (token_hash TEXT PRIMARY KEY,last_seen TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_otp_budget (phone TEXT NOT NULL,bucket TEXT NOT NULL,window_start TEXT NOT NULL,used INTEGER NOT NULL,PRIMARY KEY(phone,bucket,window_start))",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_audit_events (id TEXT PRIMARY KEY,user_id TEXT NOT NULL,action TEXT NOT NULL,occurred_at TEXT NOT NULL)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_audit_time ON {SchemaPrefix}repay_wallet_audit_events(occurred_at)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_otp_budget_time ON {SchemaPrefix}repay_wallet_otp_budget(window_start)"
        }){cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync();}
        await InitializeWalletApprovalsAsync(db);
    }

    public static string NewWalletToken()=>Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static bool ValidWalletToken(string? value)=>value is {Length:64} && value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string WalletHash(string token)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string WalletMac(string token,string message)=>Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(token),Encoding.UTF8.GetBytes(message)));
    public static bool WalletEqual(string? a,string? b)=>a is not null && b is not null && a.Length==b.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));
    private static string WalletTime(DateTimeOffset timestamp)=>timestamp.ToUniversalTime().ToString("O");

    public async Task<bool> CreateWalletChallengeAsync(string id,string phone,string browserToken,string code,DateTimeOffset now,CancellationToken ct,bool limitPaidSms=false,bool limitPaidEmail=false)
    {
        await using var db=CreateConnection(); await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE expires_at <= @now";
        Add(cmd,"now",WalletTime(now.AddMinutes(-1))); await cmd.ExecuteNonQueryAsync(ct);cmd.Parameters.Clear();
        cmd.CommandText=$"""
            INSERT INTO {SchemaPrefix}repay_wallet_challenges(id,phone,browser_hash,pin_hash,created_at,expires_at,attempts)
            VALUES(@id,@phone,@browser,@pin,@now,@expires,0)
            ON CONFLICT(phone) DO UPDATE SET id=excluded.id,browser_hash=excluded.browser_hash,pin_hash=excluded.pin_hash,
                created_at=excluded.created_at,expires_at=excluded.expires_at,attempts=0
                WHERE repay_wallet_challenges.created_at <= @cutoff
            """;
        Add(cmd,"id",id);Add(cmd,"phone",phone);Add(cmd,"browser",WalletHash(browserToken));
        Add(cmd,"pin",WalletMac(browserToken,"otp:"+id+":"+code));Add(cmd,"now",WalletTime(now));Add(cmd,"expires",WalletTime(now.Add(WalletSecurity.ChallengeLifetime)));Add(cmd,"cutoff",WalletTime(now.AddMinutes(-1)));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        // Shared database quota is atomic across instances and independent of browser or IP.
        var utc=now.ToUniversalTime();
        var hour=new DateTimeOffset(utc.Year,utc.Month,utc.Day,utc.Hour,0,0,TimeSpan.Zero);
        var day=new DateTimeOffset(utc.Year,utc.Month,utc.Day,0,0,0,TimeSpan.Zero);
        var budgets=new List<(string Phone,string Name,DateTimeOffset Start,int Limit)>
        { (phone,"hour",hour,WalletSecurity.OtpSendsPerHour),(phone,"day",day,WalletSecurity.OtpSendsPerDay) };
        if(limitPaidSms)
        {
            // Sentinel cannot collide with a validated Saudi phone. Atomic across instances.
            budgets.Add(("@bevatel-global","hour",hour,WalletSecurity.SmsSendsPerHour));
            budgets.Add(("@bevatel-global","day",day,WalletSecurity.SmsSendsPerDay));
        }
        if(limitPaidEmail)
        {
            budgets.Add(("@resend-global","hour",hour,WalletSecurity.SmsSendsPerHour));
            budgets.Add(("@resend-global","day",day,WalletSecurity.SmsSendsPerDay));
        }
        foreach(var entry in budgets)
        {
            cmd.Parameters.Clear();
            cmd.CommandText=$"""
                INSERT INTO {SchemaPrefix}repay_wallet_otp_budget(phone,bucket,window_start,used)
                VALUES(@phone,@bucket,@start,1)
                ON CONFLICT(phone,bucket,window_start) DO UPDATE SET used=repay_wallet_otp_budget.used+1
                WHERE repay_wallet_otp_budget.used<@limit
                """;
            Add(cmd,"phone",entry.Phone);Add(cmd,"bucket",entry.Name);Add(cmd,"start",WalletTime(entry.Start));Add(cmd,"limit",entry.Limit);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        }
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_otp_budget WHERE window_start<@cutoff";
        Add(cmd,"cutoff",WalletTime(day.AddDays(-1)));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id NOT IN (SELECT id FROM {SchemaPrefix}repay_wallet_challenges)";
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id NOT IN (SELECT id FROM {SchemaPrefix}repay_wallet_challenges)";
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);return true;
    }
    public async Task<bool> MarkWalletSmsAcceptedAsync(string id,string browserToken,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_sms_acceptances(challenge_id) SELECT id FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser ON CONFLICT(challenge_id) DO NOTHING";
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    public async Task<bool> MarkWalletEmailAcceptedAsync(string id,string browserToken,string email,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_email_challenges(challenge_id,email) SELECT id,@email FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser ON CONFLICT(challenge_id) DO NOTHING";
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"email",email);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    // Resend target: email is non-null only for accepted email challenges.
    // SMS challenges keep the exact acceptance rule they had before.
    public async Task<(string Phone,string? Email)?> WalletChallengeTargetAsync(string id,string browserToken,DateTimeOffset now,CancellationToken ct,bool requireSmsAcceptance=false)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT c.phone,e.email FROM {SchemaPrefix}repay_wallet_challenges c
            LEFT JOIN {SchemaPrefix}repay_wallet_email_challenges e ON e.challenge_id=c.id
            WHERE c.id=@id AND c.browser_hash=@browser AND c.expires_at>@now
            {(requireSmsAcceptance?$"AND (e.challenge_id IS NOT NULL OR c.id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances))":"")}
            """;
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"now",WalletTime(now));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1)):null;
    }
    public async Task<string?> CurrentWalletChallengeAsync(string phone,string browserToken,DateTimeOffset now,CancellationToken ct,bool requireSmsAcceptance=false)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT id FROM {SchemaPrefix}repay_wallet_challenges WHERE phone=@phone AND browser_hash=@browser AND expires_at>@now" +(requireSmsAcceptance?$" AND id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances)":"");
        Add(cmd,"phone",phone);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"now",WalletTime(now));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // Seconds until a new code may be requested for this phone (60s
    // cooldown from the last challenge), or null when no live challenge
    // exists, which means a quota/rate limit is the blocker instead.
    public async Task<int?> WalletChallengeRetryAfterAsync(string phone,DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT created_at FROM {SchemaPrefix}repay_wallet_challenges WHERE phone=@phone AND expires_at>@now";
        Add(cmd,"phone",phone);Add(cmd,"now",WalletTime(now));
        var created=await cmd.ExecuteScalarAsync(ct) as string;
        if(created is null||!DateTimeOffset.TryParse(created,out var at))return null;
        var wait=(int)Math.Ceiling((at.AddMinutes(1)-now).TotalSeconds);
        return wait>0?wait:null;
    }

    public async Task<string?> WalletChallengePhoneAsync(string id,string browserToken,DateTimeOffset now,CancellationToken ct,bool requireSmsAcceptance=false)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser AND expires_at>@now" +(requireSmsAcceptance?$" AND id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances)":"");
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"now",WalletTime(now));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<bool> VerifyWalletChallengeAsync(string id,string browserToken,string code,string newToken,DateTimeOffset now,CancellationToken ct,bool splitFrontend=false,bool requireSmsAcceptance=false)
        => await VerifyWalletChallengeDetailedAsync(id,browserToken,code,newToken,now,ct,splitFrontend,requireSmsAcceptance)=="ok";
    // Exact failure reason so the UI can tell the user precisely what
    // happened: ok | invalid_code | expired | too_many_attempts |
    // invalid_challenge (unknown/consumed/wrong browser/not accepted).
    public async Task<string> VerifyWalletChallengeDetailedAsync(string id,string browserToken,string code,string newToken,DateTimeOffset now,CancellationToken ct,bool splitFrontend=false,bool requireSmsAcceptance=false)
    {
        {
            await using var probe=CreateConnection();await probe.OpenAsync(ct);await using var pc=probe.CreateCommand();
            pc.CommandText=$"""
                SELECT expires_at,attempts,
                (id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances) OR id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges))
                FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser
                """;
            Add(pc,"id",id);Add(pc,"browser",WalletHash(browserToken));
            await using var pr=await pc.ExecuteReaderAsync(ct);
            if(!await pr.ReadAsync(ct))return "invalid_challenge";
            var expires=pr.GetString(0);var attempts=pr.GetInt32(1);var accepted=!pr.IsDBNull(2)&&pr.GetValue(2) is true or 1L or 1;
            if(requireSmsAcceptance&&!accepted)return "invalid_challenge";
            if(string.CompareOrdinal(expires,WalletTime(now))<=0)return "expired";
            if(attempts>=5)return "too_many_attempts";
        }
        await using var db=CreateConnection(); await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // Atomic attempt count limits concurrent guesses across replicas.
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_challenges SET attempts=attempts+1
                WHERE id=@id AND browser_hash=@browser AND expires_at>@now AND attempts<5
                {(requireSmsAcceptance?$"AND (id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances) OR id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges))":"")}
                RETURNING phone,pin_hash
            """;
        Add(cmd,"id",id); Add(cmd,"browser",WalletHash(browserToken)); Add(cmd,"now",WalletTime(now));
        string? phone=null,pin=null;
        await using(var r=await cmd.ExecuteReaderAsync(ct)){if(await r.ReadAsync(ct)){phone=r.GetString(0);pin=r.GetString(1);}}
        if(phone is null){await tx.CommitAsync(ct);return "invalid_challenge";}
        if(!WalletEqual(pin,WalletMac(browserToken,"otp:"+id+":"+code)))
        {
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT attempts FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id";
            Add(cmd,"id",id);var used=Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)??5);
            await tx.CommitAsync(ct);return used>=5?"too_many_attempts":"invalid_code";
        }
        // Consume challenge before minting session; rollback on any failure.
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser";
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return "invalid_challenge";}
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id=@id";
        Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";
        Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
        var userId=await EnsureUserIdAsync(db,tx,phone,ct);
        await EnsurePublicIdAsync(db,tx,userId,ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sessions WHERE expires_at<=@now OR token_hash=@old";Add(cmd,"now",WalletTime(now));Add(cmd,"old",WalletHash(browserToken));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_sessions(token_hash,user_id,expires_at) VALUES(@token,@user,@expires)";
        Add(cmd,"token",WalletHash(newToken));Add(cmd,"user",userId);Add(cmd,"expires",WalletTime(now.Add(splitFrontend?WalletSecurity.SplitSessionLifetime:WalletSecurity.SessionLifetime)));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_session_activity WHERE token_hash NOT IN (SELECT token_hash FROM {SchemaPrefix}repay_wallet_sessions)";
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_session_activity(token_hash,last_seen) VALUES(@token,@now)";
        Add(cmd,"token",WalletHash(newToken));Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        await AppendWalletAuditAsync(db,tx,userId,"session.login",now,ct);
        await tx.CommitAsync(ct);return "ok";
    }

    public async Task<WalletPrincipal?> ReadWalletSessionAsync(string token,DateTimeOffset now,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_session_activity SET last_seen=CASE WHEN last_seen<@now THEN @now ELSE last_seen END
            WHERE token_hash=@token AND last_seen>@idle AND EXISTS
                (SELECT 1 FROM {SchemaPrefix}repay_wallet_sessions s WHERE s.token_hash=@token AND s.expires_at>@now)
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"idle",WalletTime(now-WalletSecurity.SessionIdleTimeout));Add(cmd,"now",WalletTime(now));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return null;}
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            SELECT u.user_id,u.phone FROM {SchemaPrefix}repay_wallet_sessions s
            JOIN {SchemaPrefix}repay_user_identities u ON u.user_id=s.user_id
            WHERE s.token_hash=@token AND s.expires_at>@now
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"now",WalletTime(now));
        WalletPrincipal? owner=null;
        await using(var r=await cmd.ExecuteReaderAsync(ct)){if(await r.ReadAsync(ct))owner=new WalletPrincipal(r.GetString(0),r.GetString(1));}
        await tx.CommitAsync(ct);return owner;
    }
    public async Task DeleteWalletSessionAsync(string token,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // Keep lock order consistent with session refresh: activity first.
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_session_activity WHERE token_hash=@token";Add(cmd,"token",WalletHash(token));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sessions WHERE token_hash=@token RETURNING user_id";Add(cmd,"token",WalletHash(token));
        if(await cmd.ExecuteScalarAsync(ct) is string userId)await AppendWalletAuditAsync(db,tx,userId,"session.logout",DateTimeOffset.UtcNow,ct);
        await tx.CommitAsync(ct);
    }

    private async Task AppendWalletAuditAsync(DbConnection db,DbTransaction? tx,string userId,string action,DateTimeOffset now,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_audit_events(id,user_id,action,occurred_at) VALUES(@id,@user,@action,@at)";
        Add(cmd,"id",Guid.NewGuid().ToString("N"));Add(cmd,"user",userId);Add(cmd,"action",action);Add(cmd,"at",WalletTime(now));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<WalletProfile?> ReadWalletProfileAsync(WalletPrincipal owner,CancellationToken ct)
    {
        var customer=await FindByMobileAsync(owner.Phone,ct);
        if(customer is not null&&customer.UserId!=owner.UserId)return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT avatar_id FROM {SchemaPrefix}repay_wallet_preferences WHERE user_id=@user";Add(cmd,"user",owner.UserId);
        var avatar=await cmd.ExecuteScalarAsync(ct) as string;
        cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_contact_emails WHERE user_id=@user";
        var email=await cmd.ExecuteScalarAsync(ct) as string;
        return new WalletProfile(owner.UserId,customer?.DisplayName??"",email,ConversationLifecycle.MaskPhone(owner.Phone),avatar is null?null:new WalletAvatar(avatar),customer?.PublicId??await EnsurePublicIdAsync(db,null,owner.UserId,ct),customer is null);
    }

    public async Task<bool> UpdateWalletProfileAsync(WalletPrincipal owner,string? fullName,string? avatarId,CancellationToken ct)
    {
        string? validatedName=null;
        if(fullName is not null && !NameConversation.TryFullName(fullName,out validatedName))return false;
        if(avatarId is not null && !Enumerable.Range(1,10).Select(i=>$"remoji-{i:00}").Contains(avatarId))return false;
        await using(var session=await OpenSessionAsync(owner.Phone,ct))
        {
            if(session.State.UserId!=owner.UserId || !RegistrationConversation.HasProfile(session.State))return false;
            if(validatedName is not null){session.State.Name=validatedName;await session.SaveAsync(ct);}
        }
        if(avatarId is not null)
        {
            await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_preferences(user_id,avatar_id) VALUES(@user,@avatar) ON CONFLICT(user_id) DO UPDATE SET avatar_id=excluded.avatar_id";
            Add(cmd,"user",owner.UserId);Add(cmd,"avatar",avatarId);await cmd.ExecuteNonQueryAsync(ct);
        }
        if(validatedName is not null || avatarId is not null)
        {
            await using var auditDb=CreateConnection();await auditDb.OpenAsync(ct);
            await AppendWalletAuditAsync(auditDb,null,owner.UserId,"profile.updated",DateTimeOffset.UtcNow,ct);
        }
        return true;
    }

    public async Task<bool> HasWalletIdentityAsync(string phone,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone";Add(cmd,"phone",phone);
        return await cmd.ExecuteScalarAsync(ct) is string;
    }
    // Identity stays phone-based: email login resolves the account's phone.
    // Contact emails are stored with a lowercased domain; compare the whole
    // address case-insensitively so login matches registration input.
    public async Task<(string Phone,string Email)?> FindWalletByEmailAsync(string email,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT u.phone,e.email FROM {SchemaPrefix}repay_wallet_contact_emails e
            JOIN {SchemaPrefix}repay_user_identities u ON u.user_id=e.user_id
            WHERE lower(e.email)=lower(@email) ORDER BY e.created_at LIMIT 1
            """;
        Add(cmd,"email",email);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?(r.GetString(0),r.GetString(1)):null;
    }
    public async Task<bool> WalletRegisteredAsync(string? phone,string? email,CancellationToken ct)
    {
        if(phone is not null&&await HasWalletIdentityAsync(phone,ct))return true;
        return email is not null&&await FindWalletByEmailAsync(email,ct) is not null;
    }
    // Email add/update: the pending address lives only on the accepted email
    // challenge until the code verifies; nothing is saved before that.
    public async Task<string> VerifyWalletEmailChangeAsync(WalletPrincipal owner,string id,string browserToken,string code,DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_challenges SET attempts=attempts+1
                WHERE id=@id AND browser_hash=@browser AND phone=@phone AND expires_at>@now AND attempts<5
                AND id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges)
                RETURNING pin_hash
            """;
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"phone",owner.Phone);Add(cmd,"now",WalletTime(now));
        var pin=await cmd.ExecuteScalarAsync(ct) as string;
        if(pin is null)
        {
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT expires_at,attempts FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser AND phone=@phone";
            Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"phone",owner.Phone);
            string reason="invalid_challenge";
            await using(var r=await cmd.ExecuteReaderAsync(ct))
                if(await r.ReadAsync(ct))reason=string.CompareOrdinal(r.GetString(0),WalletTime(now))<=0?"expired":r.GetInt32(1)>=5?"too_many_attempts":"invalid_challenge";
            await tx.CommitAsync(ct);return reason;
        }
        if(!WalletEqual(pin,WalletMac(browserToken,"otp:"+id+":"+code)))
        {
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT attempts FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id";
            Add(cmd,"id",id);var used=Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)??5);
            await tx.CommitAsync(ct);return used>=5?"too_many_attempts":"invalid_code";
        }
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";
        Add(cmd,"id",id);var email=await cmd.ExecuteScalarAsync(ct) as string;
        if(email is null){await tx.RollbackAsync(ct);return "invalid_challenge";}
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_contact_emails WHERE lower(email)=lower(@email) AND user_id<>@user LIMIT 1";
        Add(cmd,"email",email);Add(cmd,"user",owner.UserId);
        if(await cmd.ExecuteScalarAsync(ct) is string){await tx.CommitAsync(ct);return "conflict";}
        cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_contact_emails(user_id,email,created_at) VALUES(@user,@email,@at) ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,created_at=excluded.created_at";
        Add(cmd,"user",owner.UserId);Add(cmd,"email",email);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
        await AppendWalletAuditAsync(db,tx,owner.UserId,"profile.email.updated",now,ct);
        await tx.CommitAsync(ct);return "ok";
    }
    public async Task<bool> CompleteWalletRegistrationAsync(WalletPrincipal owner,string? name,string? email,string legalVersion,CancellationToken ct)
    {
        if(!WalletRegistrationName.TryValidate(name,out var validated)||!WalletRegistrationName.TryValidateEmail(email,out var validatedEmail)||!WalletRegistrationName.ValidLegalVersion(legalVersion))return false;
        await using var session=await OpenSessionAsync(owner.Phone,ct);
        if(session.State.UserId!=owner.UserId)return false;
        // Idempotent even if registration was completed via WhatsApp.
        if(RegistrationConversation.HasProfile(session.State))return true;
        session.State.Name=validated;
        session.State.RegisteredAt??=DateTimeOffset.UtcNow;
        session.State.ProfileNameRequested=false;
        session.State.Welcomed=true;
        session.State.AwaitingNameChange=false;
        session.State.Transfer=null;session.State.PendingReviewButton=null;session.State.Focus=null;session.State.Demo=null;
        await session.SaveWalletRegistrationAsync(legalVersion,validatedEmail,ct);
        return true;
    }
    // FIXTURES ONLY. No primary account number, expiry or CVV is accepted or stored.
    private static (string Brand,string Last4)? TestCardFixture(string? fixture)=>fixture switch
    {
        "visa"=>("Visa","4242"),"mada"=>("mada","0002"),"mastercard"=>("Mastercard","4444"),_=>null
    };
    public static bool ValidTestCardFixture(string? key)=>TestCardFixture(key) is not null;
    public async Task<List<WalletTestCard>> ReadWalletTestCardsAsync(string userId,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT id,fixture FROM {SchemaPrefix}repay_wallet_test_cards WHERE user_id=@user ORDER BY created_at,id";Add(cmd,"user",userId);
        var cards=new List<WalletTestCard>();
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))if(TestCardFixture(reader.GetString(1)) is {} fixture)cards.Add(new WalletTestCard(reader.GetString(0),fixture.Brand,fixture.Last4));
        return cards;
    }
    public async Task<bool> AddWalletTestCardAsync(string userId,string fixture,CancellationToken ct)
    {
        if(!ValidTestCardFixture(fixture))return false;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_test_cards(id,user_id,fixture,created_at) VALUES(@id,@user,@fixture,@at) ON CONFLICT(user_id,fixture) DO NOTHING";
        Add(cmd,"id",Guid.NewGuid().ToString("N"));Add(cmd,"user",userId);Add(cmd,"fixture",fixture);Add(cmd,"at",WalletTime(DateTimeOffset.UtcNow));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        await AppendWalletAuditAsync(db,tx,userId,"test-card.added",DateTimeOffset.UtcNow,ct);await tx.CommitAsync(ct);return true;
    }
    public async Task<bool> RemoveWalletTestCardAsync(string userId,string id,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_test_cards WHERE user_id=@user AND id=@id";Add(cmd,"user",userId);Add(cmd,"id",id);
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        await AppendWalletAuditAsync(db,tx,userId,"test-card.removed",DateTimeOffset.UtcNow,ct);await tx.CommitAsync(ct);return true;
    }
}
