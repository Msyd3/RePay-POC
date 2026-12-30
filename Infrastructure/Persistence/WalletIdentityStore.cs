using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletPrincipal(string UserId, string Phone);
public sealed record WalletAvatar(string Id);
// Phone is null for email-only accounts with no verified linked phone; it is
// never a placeholder or an unverified number the user merely typed.
// Phone is the masked verified phone, or the masked pending phone when
// none is verified yet. PendingPhone is the full unverified number typed
// at signup (own account only, needed to start activation); it is never
// an identity or login credential until SMS-verified and linked.
public sealed record WalletProfile(string UserId, string FullName, string? Email, string? Phone, WalletAvatar? Avatar, string? PublicId,bool RegistrationRequired=false,bool PhoneVerified=false,string? PendingPhone=null,bool EmailVerified=false);
public sealed record WalletTestCard(string Id,string Brand,string Last4,string? Nickname=null);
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
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_contact_emails (user_id TEXT PRIMARY KEY,email TEXT NOT NULL,created_at TEXT NOT NULL,email_normalized TEXT,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_preferences (user_id TEXT PRIMARY KEY,avatar_id TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_session_activity (token_hash TEXT PRIMARY KEY,last_seen TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_otp_budget (phone TEXT NOT NULL,bucket TEXT NOT NULL,window_start TEXT NOT NULL,used INTEGER NOT NULL,PRIMARY KEY(phone,bucket,window_start))",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_audit_events (id TEXT PRIMARY KEY,user_id TEXT NOT NULL,action TEXT NOT NULL,occurred_at TEXT NOT NULL)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_audit_time ON {SchemaPrefix}repay_wallet_audit_events(occurred_at)",
            $"CREATE INDEX IF NOT EXISTS repay_wallet_otp_budget_time ON {SchemaPrefix}repay_wallet_otp_budget(window_start)",
            // Email-first identity (additive): an OTP-verified email and an
            // SMS-verified linked phone are each unique across accounts.
            // Email is stored canonical (fully lowercased). An email-only
            // account's identity row carries the sentinel phone
            // "email:<canonical email>" and claims no real phone.
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_verified_emails (user_id TEXT PRIMARY KEY,email TEXT NOT NULL UNIQUE,verified_at TEXT NOT NULL,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_linked_phones (user_id TEXT PRIMARY KEY,phone TEXT NOT NULL UNIQUE,verified_at TEXT NOT NULL,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)",
            // Binds the email proven by an OTP verify to the session token it
            // minted, so registration completion cannot substitute another
            // address. Consumed (deleted) on successful registration.
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_pending_registrations (token_hash TEXT PRIMARY KEY,email TEXT NOT NULL,created_at TEXT NOT NULL)",
            // Phone typed at signup or added from the profile, saved for
            // display/activation. Unique across accounts (index below) so
            // a number is never duplicated even before activation, but it
            // is still not an identity until SMS verification links it.
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_pending_phones (user_id TEXT PRIMARY KEY,phone TEXT NOT NULL,created_at TEXT NOT NULL,FOREIGN KEY(user_id) REFERENCES {SchemaPrefix}repay_user_identities(user_id) ON DELETE CASCADE)"
        }){cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync();}
        // Existing contact-email tables predate email_normalized. ADD COLUMN
        // IF NOT EXISTS is PostgreSQL-only, so attempt and ignore the
        // duplicate-column error on both engines.
        try{cmd.CommandText=$"ALTER TABLE {SchemaPrefix}repay_wallet_contact_emails ADD COLUMN email_normalized TEXT";await cmd.ExecuteNonQueryAsync();}
        catch(DbException){/* column already present */}
        // Signup phone rides on the email challenge so it can be saved as
        // pending for the account the verified email resolves to.
        try{cmd.CommandText=$"ALTER TABLE {SchemaPrefix}repay_wallet_email_challenges ADD COLUMN phone TEXT";await cmd.ExecuteNonQueryAsync();}
        catch(DbException){/* column already present */}
        try
        {
            cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_contact_emails SET email_normalized=lower(trim(email)) WHERE email_normalized IS NULL OR email_normalized<>lower(trim(email))";
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText=$"CREATE UNIQUE INDEX IF NOT EXISTS repay_wallet_contact_emails_normalized ON {SchemaPrefix}repay_wallet_contact_emails(email_normalized)";
            await cmd.ExecuteNonQueryAsync();
        }
        catch(DbException)
        {
            // Historical duplicate contact emails (same canonical address on
            // more than one account) block the unique index (or, if it
            // already exists, the backfill update). Never delete or merge
            // accounts at startup: report and continue. The verified email
            // table's unique constraint still prevents new duplicate
            // claims; operators must resolve duplicates manually, after
            // which a restart creates the index.
            cmd.CommandText=$"SELECT COUNT(*) FROM (SELECT lower(trim(email)) AS canonical FROM {SchemaPrefix}repay_wallet_contact_emails GROUP BY lower(trim(email)) HAVING COUNT(*)>1) duplicates";
            var duplicateGroups=Convert.ToInt64(await cmd.ExecuteScalarAsync()??0);
            Console.WriteLine($"WARNING wallet migration: unique index on contact email_normalized not created; {duplicateGroups} duplicate canonical email group(s) need manual resolution. No rows deleted.");
        }
        try
        {
            cmd.Parameters.Clear();
            cmd.CommandText=$"CREATE UNIQUE INDEX IF NOT EXISTS repay_wallet_pending_phones_phone ON {SchemaPrefix}repay_wallet_pending_phones(phone)";
            await cmd.ExecuteNonQueryAsync();
        }
        catch(DbException)
        {
            // Historical duplicate pending rows block the index. Never
            // delete rows at startup: report and continue; SavePending
            // still checks for another owner transactionally, and the
            // earliest pending row wins SMS login until resolved.
            cmd.Parameters.Clear();
            cmd.CommandText=$"SELECT COUNT(*) FROM (SELECT phone FROM {SchemaPrefix}repay_wallet_pending_phones GROUP BY phone HAVING COUNT(*)>1) duplicates";
            var duplicatePhones=Convert.ToInt64(await cmd.ExecuteScalarAsync()??0);
            Console.WriteLine($"WARNING wallet migration: unique index on pending phone not created; {duplicatePhones} duplicate pending phone group(s) need manual resolution. No rows deleted.");
        }
        // Backfill linked phones from legacy identities: a digits-only
        // identity phone was historically phone-verified (WhatsApp/SMS OTP),
        // so it counts as linked. Sentinel ("email:...") rows are excluded
        // by the digits-only test, done in code because the SQL spelling of
        // that test differs between PostgreSQL and SQLite. Idempotent.
        var legacyIdentities=new List<(string UserId,string Phone,string CreatedAt)>();
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id,phone,created_at FROM {SchemaPrefix}repay_user_identities";
        await using(var reader=await cmd.ExecuteReaderAsync())
            while(await reader.ReadAsync())legacyIdentities.Add((reader.GetString(0),reader.GetString(1),reader.GetString(2)));
        foreach(var identity in legacyIdentities.Where(identity=>IsDigitPhone(identity.Phone)))
        {
            cmd.Parameters.Clear();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_linked_phones(user_id,phone,verified_at) VALUES(@user,@phone,@at) ON CONFLICT DO NOTHING";
            Add(cmd,"user",identity.UserId);Add(cmd,"phone",identity.Phone);Add(cmd,"at",identity.CreatedAt);
            await cmd.ExecuteNonQueryAsync();
        }
        // Never infer verified ownership from a historical contact address.
        // Establish explicit proof and quarantine ambiguous legacy credentials
        // without deleting or moving accounts.
        await InitializeWalletEmailRecoveryAsync(db);
        await InitializeWalletApprovalsAsync(db);
        await InitializeWalletSubscriptionsAsync(db);
        await InitializeWalletDeletionAsync(db);
        await InitializeWalletCardNicknamesAsync(db);
        await InitializeWalletCardVaultAsync(db);
        await InitializeWalletOAuthAsync(db);
        await InitializeWalletPasskeysAsync(db);
    }

    public static string NewWalletToken()=>Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static bool ValidWalletToken(string? value)=>value is {Length:64} && value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string WalletHash(string token)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string WalletMac(string token,string message)=>Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(token),Encoding.UTF8.GetBytes(message)));
    public static bool WalletEqual(string? a,string? b)=>a is not null && b is not null && a.Length==b.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));
    private static string WalletTime(DateTimeOffset timestamp)=>timestamp.ToUniversalTime().ToString("O");
    // Challenge/identity key for email OTP. It can never collide with a
    // validated phone (digits only), and an email-only identity carrying it
    // claims no phone number.
    public static string EmailChallengeKey(string canonicalEmail)=>"email:"+canonicalEmail;
    private static bool IsEmailSentinel(string? value)=>value is not null&&value.StartsWith("email:",StringComparison.Ordinal);
    private static bool IsDigitPhone(string? value)=>value is {Length:>=7}&&value.All(c=>c is >= '0' and <= '9');
    private static string? CanonicalEmail(string? email)=>WalletRegistrationName.TryValidateEmail(email,out var canonical)?canonical:null;
    private static bool IsUniqueViolation(DbException ex)=>ex switch
    {
        PostgresException pg=>pg.SqlState=="23505",
        SqliteException lite=>lite.SqliteErrorCode==19,
        _=>false
    };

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
        if(limitPaidEmail&&!limitPaidSms)
        {
            // One parameterized UPSERT for the four email quota buckets.
            // The affected-row count includes only successful increments; if
            // any bucket is full roll back ALL increments and the challenge,
            // exactly as before. This saves three PostgreSQL round trips on
            // the email-only path without changing SMS or quota semantics.
            cmd.Parameters.Clear();
            var rows=new List<string>(budgets.Count);
            var limits=new List<string>(budgets.Count);
            for(var i=0;i<budgets.Count;i++)
            {
                var entry=budgets[i];
                rows.Add($"(@phone{i},@bucket{i},@start{i},1)");
                limits.Add($"WHEN excluded.phone=@phone{i} AND excluded.bucket=@bucket{i} THEN @limit{i}");
                Add(cmd,$"phone{i}",entry.Phone);Add(cmd,$"bucket{i}",entry.Name);
                Add(cmd,$"start{i}",WalletTime(entry.Start));Add(cmd,$"limit{i}",entry.Limit);
            }
            cmd.CommandText=$"""
                INSERT INTO {SchemaPrefix}repay_wallet_otp_budget(phone,bucket,window_start,used)
                VALUES {string.Join(",",rows)}
                ON CONFLICT(phone,bucket,window_start) DO UPDATE SET used=repay_wallet_otp_budget.used+1
                WHERE repay_wallet_otp_budget.used < CASE {string.Join(" ",limits)} END
                """;
            if(await cmd.ExecuteNonQueryAsync(ct)!=budgets.Count){await tx.RollbackAsync(ct);return false;}
        }
        else
        {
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
    public async Task<bool> MarkWalletEmailAcceptedAsync(string id,string browserToken,string email,CancellationToken ct,string? signupPhone=null)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_email_challenges(challenge_id,email,phone) SELECT id,@email,@phone FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser ON CONFLICT(challenge_id) DO NOTHING";
        Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"email",email);
        {var phoneParameter=cmd.CreateParameter();phoneParameter.ParameterName="phone";phoneParameter.Value=(object?)signupPhone??DBNull.Value;cmd.Parameters.Add(phoneParameter);}
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    // Save a typed-but-unverified phone as pending for display/activation.
    // Returns false (saving nothing) when the number already belongs to
    // another account in any state: verified-linked, legacy identity, or
    // pending/unactivated. The unique index on pending phone makes the
    // concurrent claim safe: exactly one account wins.
    public async Task<bool> SavePendingWalletPhoneAsync(string userId,string? phone,CancellationToken ct)
    {
        if(phone is null||!IsDigitPhone(phone))return false;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone";Add(cmd,"phone",phone);
        if(await cmd.ExecuteScalarAsync(ct) is string linked)return linked==userId;
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone AND user_id<>@user";
        Add(cmd,"phone",phone);Add(cmd,"user",userId);
        if(await cmd.ExecuteScalarAsync(ct) is string)return false;
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone AND user_id<>@user";
        Add(cmd,"phone",phone);Add(cmd,"user",userId);
        if(await cmd.ExecuteScalarAsync(ct) is string)return false;
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_linked_phones WHERE user_id=@user";Add(cmd,"user",userId);
        if(await cmd.ExecuteScalarAsync(ct) is string)return false;
        try
        {
            cmd.Parameters.Clear();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_pending_phones(user_id,phone,created_at) VALUES(@user,@phone,@at) ON CONFLICT DO NOTHING";
            Add(cmd,"user",userId);Add(cmd,"phone",phone);Add(cmd,"at",WalletTime(DateTimeOffset.UtcNow));
            if(await cmd.ExecuteNonQueryAsync(ct)==1)return true;
            // Own pending row exists (replace it) or a concurrent claim of
            // this number won. The NOT EXISTS guard keeps the replace from
            // ever duplicating another account's pending number.
            cmd.Parameters.Clear();
            cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_pending_phones SET phone=@phone,created_at=@at WHERE user_id=@user AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone AND user_id<>@user)";
            Add(cmd,"user",userId);Add(cmd,"phone",phone);Add(cmd,"at",WalletTime(DateTimeOffset.UtcNow));
            if(await cmd.ExecuteNonQueryAsync(ct)==1)return true;
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_pending_phones WHERE user_id=@user";Add(cmd,"user",userId);
            return await cmd.ExecuteScalarAsync(ct) as string==phone;
        }
        catch(DbException ex) when(IsUniqueViolation(ex)){return false;}
    }
    public async Task<string?> FindPendingWalletPhoneOwnerAsync(string phone,CancellationToken ct)
    {
        if(!IsDigitPhone(phone))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone ORDER BY created_at LIMIT 1";Add(cmd,"phone",phone);
        return await cmd.ExecuteScalarAsync(ct) as string;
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
        var emailChallenge=false;
        var authChannel="phone";
        try
        {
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
            // The accepted email row, not the challenge key, decides the
            // channel: legacy in-flight email challenges were keyed by phone.
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT email,phone FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";
            Add(cmd,"id",id);string? challengeEmail=null,signupPhone=null;
            await using(var er=await cmd.ExecuteReaderAsync(ct))
                if(await er.ReadAsync(ct)){challengeEmail=er.GetString(0);signupPhone=er.IsDBNull(1)?null:er.GetString(1);}
            emailChallenge=challengeEmail is not null;
            // Consume challenge before minting session; rollback on any failure.
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser";
            Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));
            if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return "invalid_challenge";}
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id=@id";
            Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";
            Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            string userId;string? verifiedEmail=null;var priorVerifiedLogin=false;
            if(challengeEmail is not null)
            {
                verifiedEmail=CanonicalEmail(challengeEmail);
                if(verifiedEmail is null){await tx.RollbackAsync(ct);return "invalid_challenge";}
                // Only a credential with explicit independent provenance
                // may select an existing account by email. Contact addresses
                // and formerly auto-promoted rows reserve the address but
                // cannot mint a session for any existing or duplicate owner.
                authChannel="email";
                cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_verified_emails WHERE email=@email AND proof_kind IS NOT NULL";
                Add(cmd,"email",verifiedEmail);
                userId=await cmd.ExecuteScalarAsync(ct) as string??"";
                var verifiedOwner=userId.Length>0;
                priorVerifiedLogin=verifiedOwner;
                if(userId.Length==0)
                {
                    if(await WalletEmailReservedAsync(db,tx,verifiedEmail,null,ct))
                    {await tx.CommitAsync(ct);return "email_reverification_required";}
                    userId=await EnsureUserIdAsync(db,tx,EmailChallengeKey(verifiedEmail),ct);
                }
                var deletionLogin=await HandleDeletionLoginAsync(db,tx,userId,newToken,verifiedOwner,"email",now,ct);
                if(deletionLogin is not null){await tx.CommitAsync(ct);return deletionLogin;}

                // Claim/refresh the verified email. If a concurrent claim by
                // another account won the unique constraint, the catch below
                // reports already_registered and nothing is minted.
                cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@user,@email,@at,'otp') ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,verified_at=excluded.verified_at,proof_kind=excluded.proof_kind";
                Add(cmd,"user",userId);Add(cmd,"email",verifiedEmail);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
                // Phone typed at signup is saved pending (display +
                // activation) for this account. It claims nothing: skipped
                // if verified-linked/legacy-owned by anyone or this account
                // already has a verified phone.
                if(signupPhone is not null&&IsDigitPhone(signupPhone))
                {
                    cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone";Add(cmd,"phone",signupPhone);
                    var phoneClaimed=await cmd.ExecuteScalarAsync(ct) is string;
                    if(!phoneClaimed)
                    {
                        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone AND user_id<>@user";
                        Add(cmd,"phone",signupPhone);Add(cmd,"user",userId);
                        phoneClaimed=await cmd.ExecuteScalarAsync(ct) is string;
                    }
                    if(!phoneClaimed)
                    {
                        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone AND user_id<>@user";
                        Add(cmd,"phone",signupPhone);Add(cmd,"user",userId);
                        phoneClaimed=await cmd.ExecuteScalarAsync(ct) is string;
                    }
                    if(!phoneClaimed)
                    {
                        cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_linked_phones WHERE user_id=@user";Add(cmd,"user",userId);
                        phoneClaimed=await cmd.ExecuteScalarAsync(ct) is string;
                    }
                    if(!phoneClaimed)
                    {
                        cmd.Parameters.Clear();
                        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_pending_phones(user_id,phone,created_at) VALUES(@user,@phone,@at) ON CONFLICT DO NOTHING";
                        Add(cmd,"user",userId);Add(cmd,"phone",signupPhone);Add(cmd,"at",WalletTime(now));
                        if(await cmd.ExecuteNonQueryAsync(ct)!=1)
                        {
                            cmd.Parameters.Clear();
                            cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_pending_phones SET phone=@phone,created_at=@at WHERE user_id=@user AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone AND user_id<>@user)";
                            Add(cmd,"user",userId);Add(cmd,"phone",signupPhone);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
                        }
                    }
                }
            }
            else
            {
                // Phone channel: a linked phone signs into its account (which
                // may be email-first); a legacy phone keeps its identity.
                cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone";
                Add(cmd,"phone",phone);
                var linkedOwner=await cmd.ExecuteScalarAsync(ct) as string;
                var previouslyVerified=linkedOwner is not null;
                if(linkedOwner is not null)userId=linkedOwner;
                else
                {
                    // An original legacy phone is an independent identity.
                    // A merely typed/pending number is not: even possession
                    // of a correct OTP cannot choose its associated account.
                    cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone";Add(cmd,"phone",phone);
                    var legacyOwner=await cmd.ExecuteScalarAsync(ct) as string;
                    if(legacyOwner is not null){userId=legacyOwner;previouslyVerified=true;}
                    else
                    {
                        cmd.Parameters.Clear();cmd.CommandText=$"SELECT 1 FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone LIMIT 1";Add(cmd,"phone",phone);
                        if(await cmd.ExecuteScalarAsync(ct) is not null)
                        {
                            // Consume the stale code, but leave the pending
                            // reservation, credentials and owner unchanged.
                            // The independent authenticated Profile flow is
                            // the only route that may link this phone.
                            await tx.CommitAsync(ct);return "phone_verification_required";
                        }
                        userId=await EnsureUserIdAsync(db,tx,phone,ct);
                    }
                }
                priorVerifiedLogin=previouslyVerified;
                var deletionLogin=await HandleDeletionLoginAsync(db,tx,userId,newToken,previouslyVerified,authChannel,now,ct);
                if(deletionLogin is not null){await tx.CommitAsync(ct);return deletionLogin;}
                if(IsDigitPhone(phone))
                {
                    cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_linked_phones(user_id,phone,verified_at) VALUES(@user,@phone,@at) ON CONFLICT DO NOTHING";
                    Add(cmd,"user",userId);Add(cmd,"phone",phone);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
                    cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone";Add(cmd,"phone",phone);await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            await EnsurePublicIdAsync(db,tx,userId,ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sessions WHERE expires_at<=@now OR token_hash=@old";Add(cmd,"now",WalletTime(now));Add(cmd,"old",WalletHash(browserToken));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_registrations WHERE token_hash=@old";Add(cmd,"old",WalletHash(browserToken));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_sessions(token_hash,user_id,expires_at,auth_channel) VALUES(@token,@user,@expires,@channel)";
            Add(cmd,"token",WalletHash(newToken));Add(cmd,"user",userId);Add(cmd,"channel",authChannel);Add(cmd,"expires",WalletTime(now.Add(splitFrontend?WalletSecurity.SplitSessionLifetime:WalletSecurity.SessionLifetime)));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_session_activity WHERE token_hash NOT IN (SELECT token_hash FROM {SchemaPrefix}repay_wallet_sessions)";
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_session_activity(token_hash,last_seen) VALUES(@token,@now)";
            Add(cmd,"token",WalletHash(newToken));Add(cmd,"now",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
            if(verifiedEmail is not null)
            {
                // Bind the proven email to this exact session token for
                // registration completion (harmless for returning users;
                // consumed or replaced on the next verify/logout).
                cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_pending_registrations(token_hash,email,created_at) VALUES(@token,@email,@at) ON CONFLICT(token_hash) DO UPDATE SET email=excluded.email,created_at=excluded.created_at";
                Add(cmd,"token",WalletHash(newToken));Add(cmd,"email",verifiedEmail);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
            }
            if(priorVerifiedLogin)await RecordFreshWalletAuthAsync(db,tx,userId,newToken,now,ct);
            await AppendWalletAuditAsync(db,tx,userId,"session.login",now,ct);
            await tx.CommitAsync(ct);return "ok";
        }
        catch(DbException ex) when(emailChallenge&&IsUniqueViolation(ex))
        {
            // Exactly one concurrent claim of the email wins. The whole
            // verify (including challenge consumption) rolls back.
            await tx.RollbackAsync(ct);return "already_registered";
        }
    }

    public async Task<WalletPrincipal?> ReadWalletSessionAsync(string token,DateTimeOffset now,CancellationToken ct)
    {
        if(!ValidWalletToken(token))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // Touch throttle: write last_seen only when it is at least
        // SessionTouchInterval old. Idle (last_seen within
        // SessionIdleTimeout) and absolute expiry are still enforced on
        // every read, by this update or by the validity select below.
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_wallet_session_activity SET last_seen=@now
            WHERE token_hash=@token AND last_seen>@idle AND last_seen<=@touch AND EXISTS
                (SELECT 1 FROM {SchemaPrefix}repay_wallet_sessions s WHERE s.token_hash=@token AND s.expires_at>@now AND {WalletSessionProvenancePredicate("s")} AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests d WHERE d.user_id=s.user_id))
            """;
        Add(cmd,"token",WalletHash(token));Add(cmd,"idle",WalletTime(now-WalletSecurity.SessionIdleTimeout));
        Add(cmd,"touch",WalletTime(now-WalletSecurity.SessionTouchInterval));Add(cmd,"now",WalletTime(now));
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            SELECT u.user_id,u.phone FROM {SchemaPrefix}repay_wallet_sessions s
            JOIN {SchemaPrefix}repay_user_identities u ON u.user_id=s.user_id
            JOIN {SchemaPrefix}repay_wallet_session_activity a ON a.token_hash=s.token_hash
            WHERE s.token_hash=@token AND s.expires_at>@now AND a.last_seen>@idle
              AND {WalletSessionProvenancePredicate("s")}
              AND NOT EXISTS (SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests d WHERE d.user_id=s.user_id)
            """;
        Add(cmd,"idle",WalletTime(now-WalletSecurity.SessionIdleTimeout));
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
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_registrations WHERE token_hash=@token";Add(cmd,"token",WalletHash(token));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_reauth_proofs WHERE token_hash=@token";Add(cmd,"token",WalletHash(token));await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_restore_tokens WHERE token_hash=@token";Add(cmd,"token",WalletHash(token));await cmd.ExecuteNonQueryAsync(ct);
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
        if(avatar is null||!Enumerable.Range(1,10).Select(i=>$"remoji-{i:00}").Contains(avatar))
        {
            // Every user gets a random memoji once, saved permanently:
            // assigned server-side on first profile read (new and existing
            // users alike), never re-rolled. ON CONFLICT keeps the winner
            // under concurrent first reads; the user can still change it.
            var assigned=$"remoji-{RandomNumberGenerator.GetInt32(1,11):00}";
            cmd.Parameters.Clear();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_preferences(user_id,avatar_id) VALUES(@user,@avatar) ON CONFLICT(user_id) DO NOTHING";
            Add(cmd,"user",owner.UserId);Add(cmd,"avatar",assigned);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT avatar_id FROM {SchemaPrefix}repay_wallet_preferences WHERE user_id=@user";Add(cmd,"user",owner.UserId);
            avatar=await cmd.ExecuteScalarAsync(ct) as string??assigned;
            if(!Enumerable.Range(1,10).Select(i=>$"remoji-{i:00}").Contains(avatar))
            {
                cmd.Parameters.Clear();
                cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_preferences SET avatar_id=@avatar WHERE user_id=@user";
                Add(cmd,"user",owner.UserId);Add(cmd,"avatar",assigned);await cmd.ExecuteNonQueryAsync(ct);
                avatar=assigned;
            }
        }
        // Shown email is the verified one, falling back to the legacy
        // contact address (canonicalized) before any verification exists.
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL";Add(cmd,"user",owner.UserId);
        var email=await cmd.ExecuteScalarAsync(ct) as string;
        var emailVerified=email is not null;
        if(email is null)
        {
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_contact_emails WHERE user_id=@user";Add(cmd,"user",owner.UserId);
            email=CanonicalEmail(await cmd.ExecuteScalarAsync(ct) as string);
        }
        // Shown phone is only a verified linked phone, or the legacy digit
        // identity phone; an email-only account shows null, never a typed
        // but unverified number.
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_linked_phones WHERE user_id=@user";Add(cmd,"user",owner.UserId);
        var linkedPhone=await cmd.ExecuteScalarAsync(ct) as string;
        var verifiedPhone=linkedPhone??(IsDigitPhone(owner.Phone)?owner.Phone:null);
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_pending_phones WHERE user_id=@user";Add(cmd,"user",owner.UserId);
        var pendingPhone=await cmd.ExecuteScalarAsync(ct) as string;
        if(verifiedPhone is not null)pendingPhone=null;
        var shownPhone=verifiedPhone??pendingPhone;
        return new WalletProfile(owner.UserId,customer?.DisplayName??"",email,shownPhone is null?null:ConversationLifecycle.MaskPhone(shownPhone),new WalletAvatar(avatar),customer?.PublicId??await EnsurePublicIdAsync(db,null,owner.UserId,ct),customer is null,verifiedPhone is not null,pendingPhone is null?null:"+"+pendingPhone,emailVerified);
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

    // A phone counts as registered/loginable only when it is SMS-verified
    // linked to an account or is a legacy digits-only identity phone
    // (historically phone-verified; backfilled into linked phones). A number
    // merely typed at signup has neither and cannot log in.
    public async Task<bool> HasWalletIdentityAsync(string phone,CancellationToken ct)
        => await FindWalletPhoneOwnerAsync(phone,ct) is not null;
    public async Task<string?> FindWalletPhoneOwnerAsync(string phone,CancellationToken ct)
    {
        if(!IsDigitPhone(phone))return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone";Add(cmd,"phone",phone);
        if(await cmd.ExecuteScalarAsync(ct) is string linked)return linked;
        cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone";Add(cmd,"phone",phone);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }
    public async Task<bool> HasLinkedWalletPhoneAsync(string phone,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone";Add(cmd,"phone",phone);
        return await cmd.ExecuteScalarAsync(ct) is string;
    }
    // A verified email / linked phone is immutable: once proven by code it
    // can never be changed from the profile. These return the account's
    // proven value (null when none is verified yet, e.g. an unverified
    // legacy contact email that may still verify once).
    public async Task<string?> GetVerifiedWalletEmailAsync(string userId,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL";Add(cmd,"user",userId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }
    public async Task<string?> GetVerifiedWalletPhoneAsync(WalletPrincipal owner,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_linked_phones WHERE user_id=@user";Add(cmd,"user",owner.UserId);
        return await cmd.ExecuteScalarAsync(ct) as string??(IsDigitPhone(owner.Phone)?owner.Phone:null);
    }
    // Resolve only authoritative email credentials, never a legacy contact.
    // Phone is the identity key, potentially a non-dialable email sentinel.
    public async Task<(string UserId,string Phone,string Email)?> FindWalletAccountByEmailAsync(string email,CancellationToken ct)
    {
        var canonical=CanonicalEmail(email);if(canonical is null)return null;
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            SELECT u.user_id,u.phone,v.email FROM {SchemaPrefix}repay_wallet_verified_emails v
            JOIN {SchemaPrefix}repay_user_identities u ON u.user_id=v.user_id
            WHERE v.email=@email AND v.proof_kind IS NOT NULL
            """;
        Add(cmd,"email",canonical);
        await using(var r=await cmd.ExecuteReaderAsync(ct))
            if(await r.ReadAsync(ct))return (r.GetString(0),r.GetString(1),r.GetString(2));
        return null;
    }
    public async Task<(string Phone,string Email)?> FindWalletByEmailAsync(string email,CancellationToken ct)
    {
        var account=await FindWalletAccountByEmailAsync(email,ct);
        return account is null?null:(account.Value.Phone,account.Value.Email);
    }
    public async Task<bool> WalletRegisteredAsync(string? phone,string? email,CancellationToken ct)
    {
        if(phone is not null&&await HasWalletIdentityAsync(phone,ct))return true;
        return email is not null&&await WalletEmailReservedAsync(email,null,ct);
    }
    // Email add/update: the pending address lives only on the accepted email
    // challenge until the code verifies; nothing is saved before that. The
    // challenge is keyed by the email sentinel; owner binding comes from
    // browser_hash, which for this authenticated route is the session token
    // hash, so another account's session cannot redeem it.
    public async Task<string> VerifyWalletEmailChangeAsync(WalletPrincipal owner,string id,string browserToken,string code,DateTimeOffset now,CancellationToken ct)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        try
        {
            cmd.CommandText=$"""
                UPDATE {SchemaPrefix}repay_wallet_challenges SET attempts=attempts+1
                    WHERE id=@id AND browser_hash=@browser AND expires_at>@now AND attempts<5
                    AND id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges)
                    AND (phone='email:'||(SELECT email FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id) OR phone=@ownerPhone)
                    RETURNING pin_hash
                """;
            Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"now",WalletTime(now));Add(cmd,"ownerPhone",owner.Phone);
            var pin=await cmd.ExecuteScalarAsync(ct) as string;
            if(pin is null)
            {
                cmd.Parameters.Clear();cmd.CommandText=$"SELECT expires_at,attempts FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser";
                Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));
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
            Add(cmd,"id",id);var email=CanonicalEmail(await cmd.ExecuteScalarAsync(ct) as string);
            if(email is null){await tx.RollbackAsync(ct);return "invalid_challenge";}
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL";
            Add(cmd,"user",owner.UserId);
            if(await cmd.ExecuteScalarAsync(ct) is string){await tx.CommitAsync(ct);return "email_verified";}
            if(!await WalletEmailRecoverySessionAsync(db,tx,owner.UserId,browserToken,now,ct))
            {await tx.CommitAsync(ct);return "email_reverification_required";}
            if(await WalletEmailReservedAsync(db,tx,email,owner.UserId,ct))
            {await tx.CommitAsync(ct);return "conflict";}
            cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@user,@email,@at,@email) ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,created_at=excluded.created_at,email_normalized=excluded.email_normalized";
            Add(cmd,"user",owner.UserId);Add(cmd,"email",email);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@user,@email,@at,'otp') ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,verified_at=excluded.verified_at,proof_kind=excluded.proof_kind";
            Add(cmd,"user",owner.UserId);Add(cmd,"email",email);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
            // Keep a not-yet-registered session's pending email in step with
            // the address just proven, so registration cannot mismatch it.
            cmd.Parameters.Clear();cmd.CommandText=$"UPDATE {SchemaPrefix}repay_wallet_pending_registrations SET email=@email WHERE token_hash=@token";
            Add(cmd,"email",email);Add(cmd,"token",WalletHash(browserToken));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            await AppendWalletAuditAsync(db,tx,owner.UserId,"profile.email.updated",now,ct);
            await tx.CommitAsync(ct);return "ok";
        }
        catch(DbException ex) when(IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);return "conflict";
        }
    }
    // Phone linking: verifies an SMS challenge for the authenticated owner
    // WITHOUT creating an identity or a session. The phone becomes
    // loginable only when the code proves control of it. Owner binding is
    // browser_hash (the session token hash), as with email change.
    // Returns ok | invalid_code | expired | too_many_attempts |
    // invalid_challenge | conflict (phone belongs to another account).
    public async Task<string> VerifyWalletPhoneLinkAsync(WalletPrincipal owner,string id,string browserToken,string code,DateTimeOffset now,CancellationToken ct,bool requireSmsAcceptance=false)
    {
        await using var db=CreateConnection();await db.OpenAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        try
        {
            cmd.CommandText=$"""
                UPDATE {SchemaPrefix}repay_wallet_challenges SET attempts=attempts+1
                    WHERE id=@id AND browser_hash=@browser AND expires_at>@now AND attempts<5
                    AND phone NOT LIKE 'email:%'
                    AND id NOT IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_email_challenges)
                    {(requireSmsAcceptance?$"AND id IN (SELECT challenge_id FROM {SchemaPrefix}repay_wallet_sms_acceptances)":"")}
                    RETURNING phone,pin_hash
                """;
            Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));Add(cmd,"now",WalletTime(now));
            string? phone=null,pin=null;
            await using(var r=await cmd.ExecuteReaderAsync(ct)){if(await r.ReadAsync(ct)){phone=r.GetString(0);pin=r.GetString(1);}}
            if(phone is null||!IsDigitPhone(phone))
            {
                cmd.Parameters.Clear();cmd.CommandText=$"SELECT expires_at,attempts FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id AND browser_hash=@browser";
                Add(cmd,"id",id);Add(cmd,"browser",WalletHash(browserToken));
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
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT phone FROM {SchemaPrefix}repay_wallet_linked_phones WHERE user_id=@user";
            Add(cmd,"user",owner.UserId);
            var ownLinked=await cmd.ExecuteScalarAsync(ct) as string;
            if((ownLinked is not null&&ownLinked!=phone)||(ownLinked is null&&IsDigitPhone(owner.Phone)&&owner.Phone!=phone)){await tx.CommitAsync(ct);return "phone_verified";}
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_linked_phones WHERE phone=@phone AND user_id<>@user";
            Add(cmd,"phone",phone);Add(cmd,"user",owner.UserId);
            if(await cmd.ExecuteScalarAsync(ct) is string){await tx.CommitAsync(ct);return "conflict";}
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone AND user_id<>@user";
            Add(cmd,"phone",phone);Add(cmd,"user",owner.UserId);
            if(await cmd.ExecuteScalarAsync(ct) is string){await tx.CommitAsync(ct);return "conflict";}
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone AND user_id<>@user";
            Add(cmd,"phone",phone);Add(cmd,"user",owner.UserId);
            if(await cmd.ExecuteScalarAsync(ct) is string){await tx.CommitAsync(ct);return "conflict";}
            cmd.Parameters.Clear();cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_linked_phones(user_id,phone,verified_at) VALUES(@user,@phone,@at) ON CONFLICT(user_id) DO UPDATE SET phone=excluded.phone,verified_at=excluded.verified_at";
            Add(cmd,"user",owner.UserId);Add(cmd,"phone",phone);Add(cmd,"at",WalletTime(now));await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_phones WHERE phone=@phone";Add(cmd,"phone",phone);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_challenges WHERE id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_sms_acceptances WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_email_challenges WHERE challenge_id=@id";Add(cmd,"id",id);await cmd.ExecuteNonQueryAsync(ct);
            await AppendWalletAuditAsync(db,tx,owner.UserId,"profile.phone.linked",now,ct);
            await tx.CommitAsync(ct);return "ok";
        }
        catch(DbException ex) when(IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);return "conflict";
        }
    }
    public async Task<bool> CompleteWalletRegistrationAsync(WalletPrincipal owner,string? name,string? email,string legalVersion,CancellationToken ct)
        => await CompleteWalletRegistrationDetailedAsync(owner,null,name,email,legalVersion,ct)=="ok";
    // Registration completion is bound to the email proven at OTP verify:
    // the pending registration for this session token (falling back to the
    // account's verified email) is the only address that can be saved. A
    // different client-supplied address is rejected, never stored.
    // Returns ok | email_mismatch | email_verification_required |
    // already_registered | invalid.
    public async Task<string> CompleteWalletRegistrationDetailedAsync(WalletPrincipal owner,string? sessionToken,string? name,string? email,string legalVersion,CancellationToken ct)
    {
        if(!WalletRegistrationName.TryValidate(name,out var validated)||!WalletRegistrationName.ValidLegalVersion(legalVersion))return "invalid";
        string? clientEmail=null;
        if(!string.IsNullOrWhiteSpace(email))
        {
            if(!WalletRegistrationName.TryValidateEmail(email,out var canonical))return "invalid";
            clientEmail=canonical;
        }
        await using var session=await OpenSessionAsync(owner.Phone,ct);
        if(session.State.UserId!=owner.UserId)return "invalid";
        string? pendingEmail=null,verifiedEmail=null,contactEmail=null;
        await using(var db=CreateConnection())
        {
            await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
            if(sessionToken is not null&&ValidWalletToken(sessionToken))
            {
                cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_pending_registrations WHERE token_hash=@token";
                Add(cmd,"token",WalletHash(sessionToken));
                pendingEmail=CanonicalEmail(await cmd.ExecuteScalarAsync(ct) as string);
            }
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_verified_emails WHERE user_id=@user AND proof_kind IS NOT NULL";Add(cmd,"user",owner.UserId);
            verifiedEmail=await cmd.ExecuteScalarAsync(ct) as string;
            cmd.Parameters.Clear();cmd.CommandText=$"SELECT email FROM {SchemaPrefix}repay_wallet_contact_emails WHERE user_id=@user";Add(cmd,"user",owner.UserId);
            contactEmail=CanonicalEmail(await cmd.ExecuteScalarAsync(ct) as string);
        }
        // Idempotent even if registration was completed via WhatsApp: ok
        // only when the client sends no email or the account's own email.
        if(RegistrationConversation.HasProfile(session.State))
        {
            var existing=verifiedEmail??contactEmail;
            if(clientEmail is not null&&clientEmail!=existing)return "email_mismatch";
            if(sessionToken is not null&&ValidWalletToken(sessionToken))
            {
                await using var db=CreateConnection();await db.OpenAsync(ct);await using var cmd=db.CreateCommand();
                cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_registrations WHERE token_hash=@token";
                Add(cmd,"token",WalletHash(sessionToken));await cmd.ExecuteNonQueryAsync(ct);
            }
            return "ok";
        }
        var effectiveEmail=pendingEmail??verifiedEmail;
        if(effectiveEmail is null)return "email_verification_required";
        if(clientEmail is not null&&clientEmail!=effectiveEmail)return "email_mismatch";
        session.State.Name=validated;
        session.State.RegisteredAt??=DateTimeOffset.UtcNow;
        session.State.ProfileNameRequested=false;
        session.State.Welcomed=true;
        session.State.AwaitingNameChange=false;
        session.State.Transfer=null;session.State.PendingReviewButton=null;session.State.Focus=null;session.State.Demo=null;
        var saved=await session.SaveWalletRegistrationAsync(legalVersion,effectiveEmail,sessionToken,ct);
        return saved?"ok":"already_registered";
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
        cmd.CommandText=$"""
            SELECT c.id,c.fixture,n.nickname FROM {SchemaPrefix}repay_wallet_test_cards c
            LEFT JOIN {SchemaPrefix}repay_wallet_test_card_nicknames n ON n.user_id=c.user_id AND n.backend='legacy' AND n.card_id=c.id
            WHERE c.user_id=@user AND NOT EXISTS(SELECT 1 FROM {SchemaPrefix}repay_wallet_deletion_requests WHERE user_id=@user)
            ORDER BY c.created_at,c.id
            """;
        Add(cmd,"user",userId);
        var cards=new List<WalletTestCard>();
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))if(TestCardFixture(reader.GetString(1)) is {} fixture)
        {
            var nickname=reader.IsDBNull(2)?null:reader.GetString(2);
            cards.Add(new WalletTestCard(reader.GetString(0),fixture.Brand,fixture.Last4,WalletCardNickname.TryNormalize(nickname,out var label)?label:null));
        }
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
        if(!await CardMetadataOwnerActiveAsync(db,tx,userId,ct))return false;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_test_cards WHERE user_id=@user AND id=@id";Add(cmd,"user",userId);Add(cmd,"id",id);
        if(await cmd.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return false;}
        await DeleteCardNicknameAsync(db,tx,userId,"legacy",id,ct);
        await AppendWalletAuditAsync(db,tx,userId,"test-card.removed",DateTimeOffset.UtcNow,ct);await tx.CommitAsync(ct);return true;
    }
}
