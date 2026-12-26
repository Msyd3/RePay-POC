using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Npgsql;

namespace RePay.WhatsAppPoc.Services;

public sealed record ChatTurn(string Role, string Text);
public sealed record SharedContact(string Name, string Phone);
public sealed record WebhookInboxItem(string Id, string Payload, int Attempts);
public sealed class ConversationState
{
    public string? Name { get; set; }
    // Hydrated only by the durable account directory; never trusted from a
    // conversation import, model output, or a mutable JSON snapshot.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? UserId { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PublicId { get; internal set; }
    public bool ProfileNameRequested { get; set; }
    public bool PendingRegistrationReply { get; set; }
    public DateTimeOffset? RegisteredAt { get; set; }
    public List<SharedContact> Contacts { get; set; } = [];
    public string Language { get; set; } = "ar";
    public TransferDraft? Transfer { get; set; }
    public string? PendingReviewButton { get; set; }
    public ServiceReviewDraft? PendingServiceReview { get; set; }
    public bool AwaitingNameChange { get; set; }
    public string? Focus { get; set; }
    public bool AwaitingClarification { get; set; }
    public DemoState? Demo { get; set; }
    public long MessageCount { get; set; }
    public long ConversationCount { get; set; }
    public long SearchExamples { get; set; }
    public long TransferExamples { get; set; }
    public decimal TransferAmountTotal { get; set; }
    public long RecordedTransferAmounts { get; set; }
    public long PaymentExamples { get; set; }
    public DateTimeOffset? FirstMessageAt { get; set; }
    public long? WaitlistNumber { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
    public string? PendingMessageId { get; set; }
    public string? PendingReply { get; set; }
    public bool PendingVoiceReply { get; set; }
    public List<SourceOption> PendingImages {get;set;}=[];
    public List<SourceOption> PendingSources {get;set;}=[];
    public int PendingSourceNumber {get;set;}=1;
    public string? PendingSourceFollowUp {get;set;}
    public string? PendingReaction {get;set;}
    public ServiceTaskState? ServiceTask { get; set; }
    public List<ServiceTaskState> PausedServiceTasks { get; set; } = [];
    public ReminderDraft? ReminderDraft { get; set; }
    public string? PendingFollowUp { get; set; }
    public int PendingReplyIndex { get; set; }
    public bool Welcomed { get; set; }
    public List<ChatTurn> Turns { get; set; } = [];
    public List<string> Preferences { get; set; } = [];
    public string? PreferredDepartureAirport { get; set; }
    public string? LastTravelDestination { get; set; }
    public List<SourceOption> LastReferences { get; set; } = [];
    public string? PreferredReplyLanguage { get; set; }
    public List<string> ProcessedMessages { get; set; } = [];
    public void RecordTransferAmount()
    {
        if (Transfer is not { RequestedField: "review", Amount: { } amount } draft || !SendAmount.Valid(amount)) return;
        if (draft.RecordedAmount is { } previous) TransferAmountTotal += amount - previous;
        else { TransferAmountTotal += amount; RecordedTransferAmounts++; }
        draft.RecordedAmount = amount;
    }

}

public sealed partial class ConversationStore(IOptions<RePayOptions> options, IHostEnvironment environment) : IUserProfileDirectory
{
    // Fixed stripes bound memory and serialize a user's requests on this single-instance POC.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim _inboxLock = new(1, 1);
    private readonly SemaphoreSlim _waitlistLock = new(1, 1);
    public bool HasDurableWebhookInbox => !string.IsNullOrWhiteSpace(options.Value.DatabaseConnectionString);
    private string DirectoryPath => Path.GetFullPath(options.Value.DataDirectory, environment.ContentRootPath);
    // Poolers can reject search_path at startup. Qualify every table explicitly.
    private string SchemaPrefix => string.IsNullOrEmpty(options.Value.DatabaseSchema)
        ? "" : new NpgsqlCommandBuilder().QuoteIdentifier(options.Value.DatabaseSchema) + ".";

    private DbConnection CreateConnection()
    {
        if (!string.IsNullOrWhiteSpace(options.Value.DatabaseConnectionString))
        {
            var connection = PostgresConnectionStrings.Parse(options.Value.DatabaseConnectionString);
            if (!string.IsNullOrWhiteSpace(options.Value.DatabaseSchema))
                connection.Remove("Search Path");
            return new NpgsqlConnection(connection.ConnectionString);
        }
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("K_SERVICE")))
            throw new InvalidOperationException("Cloud Run requires durable PostgreSQL configuration; SQLite is ephemeral.");
        Directory.CreateDirectory(DirectoryPath);
        return new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(DirectoryPath, "repay.db") }.ToString());
    }

    public async Task InitializeAsync()
    {
        await using var db = CreateConnection();
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        if (!string.IsNullOrWhiteSpace(options.Value.DatabaseSchema))
        {
            cmd.CommandText = "SELECT schema_name FROM information_schema.schemata WHERE schema_name = @schema";
            Add(cmd, "@schema", options.Value.DatabaseSchema);
            if (!string.Equals(await cmd.ExecuteScalarAsync() as string, options.Value.DatabaseSchema, StringComparison.Ordinal))
                throw new InvalidOperationException("Configured chat schema is missing or inaccessible.");
            cmd.Parameters.Clear();
        }
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_conversations (phone TEXT PRIMARY KEY, state TEXT NOT NULL)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_user_identities (user_id TEXT PRIMARY KEY, phone TEXT NOT NULL UNIQUE, created_at TEXT NOT NULL)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_user_public_ids (user_id TEXT PRIMARY KEY, public_id TEXT NOT NULL UNIQUE CHECK(length(public_id)=10))";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_webhook_inbox (
                id TEXT PRIMARY KEY,
                payload TEXT,
                status TEXT NOT NULL,
                attempts INTEGER NOT NULL,
                available_at TEXT NOT NULL,
                created_at TEXT NOT NULL,
                lease_until TEXT,
                last_error TEXT
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_webhook_inbox_due ON {SchemaPrefix}repay_webhook_inbox(status,available_at,created_at)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_transfer_reviews (id TEXT PRIMARY KEY, payload TEXT NOT NULL, expires_at TEXT NOT NULL)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_transfer_reviews_expiry ON {SchemaPrefix}repay_transfer_reviews(expires_at)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_service_reviews (token_hash TEXT PRIMARY KEY, owner TEXT NOT NULL, payload TEXT NOT NULL, expires_at TEXT NOT NULL)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_service_reviews_owner ON {SchemaPrefix}repay_service_reviews(owner)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_service_reviews_expiry ON {SchemaPrefix}repay_service_reviews(expires_at)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_transfer_demo_notifications (id TEXT PRIMARY KEY)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_reminders (
                id TEXT PRIMARY KEY, phone TEXT NOT NULL, body TEXT NOT NULL,
                due_at TEXT NOT NULL, window_ends_at TEXT NOT NULL, language TEXT NOT NULL,
                status TEXT NOT NULL, provider_message_id TEXT, created_at TEXT NOT NULL
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS repay_reminders_due ON {SchemaPrefix}repay_reminders(status,due_at)";
        await cmd.ExecuteNonQueryAsync();
        // Preserve legacy names on upgrades when the original file is still available.
        var legacy = Path.Combine(environment.ContentRootPath, "App_Data", "users.json");
        if (File.Exists(legacy))
        {
            using var users = JsonDocument.Parse(await File.ReadAllTextAsync(legacy));
            foreach (var user in users.RootElement.EnumerateArray())
            {
                cmd.Parameters.Clear();
                cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_conversations(phone,state) VALUES (@phone,@state) ON CONFLICT(phone) DO NOTHING";
                Add(cmd, "phone", user.GetProperty("Phone").GetString()!);
                Add(cmd, "state", JsonSerializer.Serialize(new ConversationState { Name = user.GetProperty("Name").GetString(), Welcomed = true }));
                await cmd.ExecuteNonQueryAsync();
            }
        }
        await BackfillUserIdsAsync(db, CancellationToken.None);
    }

    public async Task<string> EnqueueWebhookAsync(string payload, CancellationToken ct)
    {
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_webhook_inbox(id,payload,status,attempts,available_at,created_at,lease_until,last_error)
            VALUES (@id,@payload,'pending',0,@now,@now,NULL,NULL)
            ON CONFLICT(id) DO NOTHING
            """;
        Add(cmd, "id", id);
        Add(cmd, "payload", payload);
        Add(cmd, "now", now);
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<WebhookInboxItem?> ClaimWebhookAsync(CancellationToken ct)
    {
        await _inboxLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var nowText = now.ToString("O");
            var leaseText = now.AddMinutes(2).ToString("O");
            await using var db = CreateConnection();
            await db.OpenAsync(ct);
            await using var select = db.CreateCommand();
            select.CommandText = $"""
                SELECT id,payload,attempts FROM {SchemaPrefix}repay_webhook_inbox
                WHERE payload IS NOT NULL AND (
                    (status='pending' AND available_at <= @now)
                    OR (status='processing' AND lease_until <= @now)
                )
                ORDER BY created_at LIMIT 1
                """;
            Add(select, "now", nowText);
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var id = reader.GetString(0);
            var payload = reader.GetString(1);
            var attempts = reader.GetInt32(2) + 1;
            await reader.DisposeAsync();

            await using var update = db.CreateCommand();
            update.CommandText = $"UPDATE {SchemaPrefix}repay_webhook_inbox SET status='processing',attempts=@attempts,lease_until=@lease WHERE id=@id";
            Add(update, "attempts", attempts);
            Add(update, "lease", leaseText);
            Add(update, "id", id);
            await update.ExecuteNonQueryAsync(ct);
            return new WebhookInboxItem(id, payload, attempts);
        }
        finally { _inboxLock.Release(); }
    }

    public async Task CompleteWebhookAsync(string id, CancellationToken ct)
    {
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_webhook_inbox WHERE id=@id";
        Add(cmd, "id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RetryWebhookAsync(WebhookInboxItem item, string errorType, CancellationToken ct)
    {
        const int maxAttempts = 8;
        var isDeadLetter = item.Attempts >= maxAttempts;
        var delaySeconds = Math.Min(600, 10 * Math.Pow(2, Math.Max(0, item.Attempts - 1)));
        var availableAt = DateTimeOffset.UtcNow.AddSeconds(delaySeconds).ToString("O");
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = isDeadLetter
            ? $"UPDATE {SchemaPrefix}repay_webhook_inbox SET status='failed',payload=NULL,lease_until=NULL,last_error=@error WHERE id=@id"
            : $"UPDATE {SchemaPrefix}repay_webhook_inbox SET status='pending',available_at=@available,lease_until=NULL,last_error=@error WHERE id=@id";
        Add(cmd, "id", item.Id);
        Add(cmd, "error", errorType);
        if (!isDeadLetter) Add(cmd, "available", availableAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> EnsureWaitlistNumberAsync(string phone, CancellationToken ct)
    {
        var numbers = await EnsureWaitlistNumbersAsync(ct);
        return numbers.TryGetValue(phone, out var number) ? number : throw new InvalidOperationException("Waitlist number was not assigned.");
    }

    private async Task<Dictionary<string, long>> EnsureWaitlistNumbersAsync(CancellationToken ct)
    {
        await _waitlistLock.WaitAsync(ct);
        try
        {
            await using var db = CreateConnection();
            await db.OpenAsync(ct);
            await using var select = db.CreateCommand();
            select.CommandText = $"SELECT phone,state FROM {SchemaPrefix}repay_conversations";
            var rows = new List<(string Phone, ConversationState State)>();
            await using (var reader = await select.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    rows.Add((reader.GetString(0), JsonSerializer.Deserialize<ConversationState>(reader.GetString(1)) ?? throw new InvalidDataException("Invalid conversation state")));

            var next = rows.Where(row => row.State.WaitlistNumber is not null).Select(row => row.State.WaitlistNumber!.Value).DefaultIfEmpty(0).Max() + 1;
            var changed = rows.Where(row => row.State.WaitlistNumber is null)
                .OrderBy(row => row.State.FirstMessageAt ?? DateTimeOffset.MaxValue)
                .ThenBy(row => row.Phone, StringComparer.Ordinal)
                .ToList();
            foreach (var row in changed) row.State.WaitlistNumber = next++;

            foreach (var row in changed)
            {
                await using var update = db.CreateCommand();
                update.CommandText = $"UPDATE {SchemaPrefix}repay_conversations SET state=@state WHERE phone=@phone";
                Add(update, "phone", row.Phone);
                Add(update, "state", JsonSerializer.Serialize(row.State));
                await update.ExecuteNonQueryAsync(ct);
            }
            return rows.ToDictionary(row => row.Phone, row => row.State.WaitlistNumber!.Value, StringComparer.Ordinal);
        }
        finally { _waitlistLock.Release(); }
    }

    public async Task<bool> TryMarkDemoNotificationAsync(string id, CancellationToken ct)
    {
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_transfer_demo_notifications(id) VALUES (@id) ON CONFLICT(id) DO NOTHING";
        Add(cmd, "id", id);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task RemoveDemoNotificationMarkAsync(string id, CancellationToken ct)
    {
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_transfer_demo_notifications WHERE id=@id";
        Add(cmd, "id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Session> OpenSessionAsync(string phone, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(phone) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            await using var db = CreateConnection();
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT c.state,u.user_id FROM {SchemaPrefix}repay_conversations c LEFT JOIN {SchemaPrefix}repay_user_identities u ON u.phone=c.phone WHERE c.phone=@phone";
            Add(cmd, "phone", phone);
            ConversationState state;
            bool existed;
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                existed = await reader.ReadAsync(ct);
                state = existed ? JsonSerializer.Deserialize<ConversationState>(reader.GetString(0)) ?? throw new InvalidDataException("Invalid conversation state") : new ConversationState();
                if (existed && !reader.IsDBNull(1)) state.UserId = reader.GetString(1);
            }
            if (existed && state.UserId is null)
                state.UserId = await EnsureUserIdAsync(db, null, phone, ct);
            if (!existed)
            {
                cmd.Parameters.Clear();
                cmd.CommandText=$"SELECT user_id FROM {SchemaPrefix}repay_user_identities WHERE phone=@phone";
                Add(cmd,"phone",phone);
                state.UserId=await cmd.ExecuteScalarAsync(ct) as string;
            }
            if (state.UserId is not null) state.PublicId = await EnsurePublicIdAsync(db, null, state.UserId, ct);
            ConversationMemory.Sanitize(state);
            state.RecordTransferAmount(); // Preserve an available legacy summary before idle expiry/new requests.
            return new Session(this, phone, state, gate);
        }
        catch { gate.Release(); throw; }
    }

    // Temporary Tarout adapter. The user-profile port is intentionally kept
    // outside the chat workflow so it can be replaced with Google Cloud later.
    public async Task<RegisteredUserProfile?> FindByMobileAsync(string phone, CancellationToken ct)
    {
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT c.state,u.user_id FROM {SchemaPrefix}repay_conversations c LEFT JOIN {SchemaPrefix}repay_user_identities u ON u.phone=c.phone WHERE c.phone=@phone";
        Add(cmd, "phone", phone);
        ConversationState? state;
        string? userId;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            state = JsonSerializer.Deserialize<ConversationState>(reader.GetString(0));
            userId = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        if (state is null || !RegistrationConversation.HasProfile(state)) return null;
        userId ??= await EnsureUserIdAsync(db, null, phone, ct);
        return new RegisteredUserProfile(state.Name!.Trim(), userId, await EnsurePublicIdAsync(db, null, userId, ct));
    }

    // Returns false only when wallet registration loses a uniqueness race
    // (verified/contact email claimed by another account); the whole save,
    // including the profile, rolls back in that case.
    private async Task<bool> SaveAsync(string phone, ConversationState state, CancellationToken ct,string? walletConsentVersion=null,string? walletContactEmail=null,string? walletSessionToken=null)
    {
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        // Create the first identity and conversation atomically. Established
        // sessions reuse their directory ID without regenerating it on save.
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
        var userId = state.UserId ?? await EnsureUserIdAsync(db, tx, phone, ct);
        var publicId = await EnsurePublicIdAsync(db, tx, userId, ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_conversations(phone,state) VALUES (@phone,@state) ON CONFLICT(phone) DO UPDATE SET state=excluded.state";
        Add(cmd, "phone", phone);
        ConversationMemory.Sanitize(state);
        Add(cmd, "state", JsonSerializer.Serialize(state));
        await cmd.ExecuteNonQueryAsync(ct);
        if(walletConsentVersion is not null)
        {
            if(walletContactEmail is null)throw new InvalidOperationException("Wallet registration requires an email.");
            // The caller passes only the OTP-proven canonical email. Save it
            // as both contact and verified in this transaction; a unique
            // conflict with another account aborts the whole registration.
            // Account contact data stays out of conversation JSON/model context.
            var canonicalEmail=walletContactEmail.Trim().ToLowerInvariant();
            cmd.Parameters.Clear();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@user,@email,@at,@email) ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,created_at=excluded.created_at,email_normalized=excluded.email_normalized";
            Add(cmd,"user",userId);Add(cmd,"email",canonicalEmail);Add(cmd,"at",WalletTime(DateTimeOffset.UtcNow));
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();
            cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@user,@email,@at,'otp') ON CONFLICT(user_id) DO UPDATE SET email=excluded.email,verified_at=excluded.verified_at,proof_kind=excluded.proof_kind";
            Add(cmd,"user",userId);Add(cmd,"email",canonicalEmail);Add(cmd,"at",WalletTime(DateTimeOffset.UtcNow));
            await cmd.ExecuteNonQueryAsync(ct);
            if(walletSessionToken is not null&&ValidWalletToken(walletSessionToken))
            {
                cmd.Parameters.Clear();
                cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_wallet_pending_registrations WHERE token_hash=@token";
                Add(cmd,"token",WalletHash(walletSessionToken));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await AppendWalletAuditAsync(db,tx,userId,"registration.legal.accepted:"+walletConsentVersion,DateTimeOffset.UtcNow,ct);
        }
        await tx.CommitAsync(ct);
        state.UserId = userId;
        state.PublicId = publicId;
        return true;
        }
        catch(DbException ex) when(walletConsentVersion is not null&&IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            return false;
        }
    }

    public async Task PublishTransferReviewAsync(TransferReview review, DateTimeOffset expiresAt, CancellationToken ct)
    {
        var expiresText = expiresAt.ToUniversalTime().ToString("O");
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"DELETE FROM {SchemaPrefix}repay_transfer_reviews WHERE expires_at <= @now";
        Add(cmd, "now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_transfer_reviews(id,payload,expires_at) VALUES (@id,@payload,@expires) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,expires_at=excluded.expires_at";
        Add(cmd, "id", review.Id);
        Add(cmd, "payload", JsonSerializer.Serialize(review));
        Add(cmd, "expires", expiresText);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<TransferReview?> GetTransferReviewAsync(string id, CancellationToken ct)
    {
        if (id.Length != 32 || !id.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        // Compare parsed timestamps rather than database text values. This is
        // consistent across SQLite and PostgreSQL and ensures old links expire.
        cmd.CommandText = $"SELECT payload,expires_at FROM {SchemaPrefix}repay_transfer_reviews WHERE id=@id";
        Add(cmd, "id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        var expiresText = reader.GetString(1);
        if (!DateTimeOffset.TryParse(expiresText, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var expiresAt)
            || expiresAt <= DateTimeOffset.UtcNow)
            return null;

        return JsonSerializer.Deserialize<TransferReview>(reader.GetString(0));
    }

    public async Task<object> AnalyticsAsync(CancellationToken ct)
    {
        var waitlistNumbers = await EnsureWaitlistNumbersAsync(ct);
        await using var db = CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        // Wallet tables may not exist yet on a fresh database; create the
        // ones analytics reads so the user list never fails on schema.
        foreach (var table in new[] {
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_preferences (user_id TEXT PRIMARY KEY,avatar_id TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_verified_emails (user_id TEXT PRIMARY KEY,email TEXT NOT NULL UNIQUE,verified_at TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_contact_emails (user_id TEXT PRIMARY KEY,email TEXT NOT NULL,created_at TEXT NOT NULL,email_normalized TEXT)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_linked_phones (user_id TEXT PRIMARY KEY,phone TEXT NOT NULL UNIQUE,verified_at TEXT NOT NULL)",
            $"CREATE TABLE IF NOT EXISTS {SchemaPrefix}repay_wallet_pending_phones (user_id TEXT PRIMARY KEY,phone TEXT NOT NULL,created_at TEXT NOT NULL)" })
        { cmd.CommandText = table; await cmd.ExecuteNonQueryAsync(ct); }

        var conversations = new Dictionary<string, ConversationState>();
        cmd.CommandText = $"SELECT phone,state FROM {SchemaPrefix}repay_conversations";
        await using (var rows = await cmd.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                conversations[rows.GetString(0)] = JsonSerializer.Deserialize<ConversationState>(rows.GetString(1))!;

        // Every registered identity is a user, with or without a WhatsApp
        // conversation. Email, mobile and memoji come from the wallet
        // tables (single source the user edits in the wallet).
        var identities = new List<(string UserId,string Phone,string CreatedAt,string? PublicId,string? Avatar,string? Email,string? Linked,string? Pending)>();
        cmd.CommandText = $"""
            SELECT u.user_id,u.phone,u.created_at,p.public_id,pr.avatar_id,
                   COALESCE(v.email,c.email),l.phone,pp.phone
            FROM {SchemaPrefix}repay_user_identities u
            LEFT JOIN {SchemaPrefix}repay_user_public_ids p ON p.user_id=u.user_id
            LEFT JOIN {SchemaPrefix}repay_wallet_preferences pr ON pr.user_id=u.user_id
            LEFT JOIN {SchemaPrefix}repay_wallet_verified_emails v ON v.user_id=u.user_id
            LEFT JOIN {SchemaPrefix}repay_wallet_contact_emails c ON c.user_id=u.user_id
            LEFT JOIN {SchemaPrefix}repay_wallet_linked_phones l ON l.user_id=u.user_id
            LEFT JOIN {SchemaPrefix}repay_wallet_pending_phones pp ON pp.user_id=u.user_id
            ORDER BY u.created_at,u.user_id
            """;
        await using (var rows = await cmd.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                identities.Add((rows.GetString(0),rows.GetString(1),rows.GetString(2),
                    rows.IsDBNull(3)?null:rows.GetString(3),rows.IsDBNull(4)?null:rows.GetString(4),
                    rows.IsDBNull(5)?null:rows.GetString(5),rows.IsDBNull(6)?null:rows.GetString(6),
                    rows.IsDBNull(7)?null:rows.GetString(7)));

        static bool ValidAvatar(string? id) => id is not null && Enumerable.Range(1,10).Select(i=>$"remoji-{i:00}").Contains(id);
        // Assign+persist a memoji for users who have none yet, exactly like
        // the wallet profile read, so Control and wallet always agree.
        for (var i=0;i<identities.Count;i++)
        {
            if (ValidAvatar(identities[i].Avatar)) continue;
            var assigned = $"remoji-{RandomNumberGenerator.GetInt32(1,11):00}";
            cmd.Parameters.Clear();
            cmd.CommandText = $"INSERT INTO {SchemaPrefix}repay_wallet_preferences(user_id,avatar_id) VALUES(@user,@avatar) ON CONFLICT(user_id) DO UPDATE SET avatar_id=excluded.avatar_id WHERE {SchemaPrefix}repay_wallet_preferences.avatar_id NOT LIKE 'remoji-%'";
            Add(cmd,"user",identities[i].UserId); Add(cmd,"avatar",assigned);
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.Clear();
            cmd.CommandText = $"SELECT avatar_id FROM {SchemaPrefix}repay_wallet_preferences WHERE user_id=@user";
            Add(cmd,"user",identities[i].UserId);
            var stored = await cmd.ExecuteScalarAsync(ct) as string;
            identities[i] = identities[i] with { Avatar = ValidAvatar(stored) ? stored : assigned };
        }

        string AvatarKey(string phone) => Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(string.IsNullOrEmpty(options.Value.AnalyticsAvatarKey) ? options.Value.AnalyticsPassword ?? "" : options.Value.AnalyticsAvatarKey),
                Encoding.UTF8.GetBytes("repay-avatar-phone:" + phone))).ToLowerInvariant();
        static bool Digits(string? v) => !string.IsNullOrEmpty(v) && v.All(char.IsDigit);

        var userList = new List<object>();
        long conversationsCount = 0, transfers = 0, repeats = 0, recordedAmounts = 0;
        decimal totalAmounts = 0;
        var nextNumber = waitlistNumbers.Values.DefaultIfEmpty(0).Max() + 1;
        // Canonical identity keys always belong to their own account. Link
        // only an exact verified phone not already owned by another identity;
        // unverified pending values and shared last digits never merge rows.
        var identityKeys = identities.Select(id => id.Phone).ToHashSet(StringComparer.Ordinal);
        var seenPhones = new HashSet<string>(identityKeys, StringComparer.Ordinal);
        foreach (var id in identities)
        {
            var linked = id.Linked is { } phone && (!identityKeys.Contains(phone) || phone == id.Phone)
                ? phone : null;
            var verifiedMobile = linked ?? (Digits(id.Phone) ? id.Phone : null);
            var mobile = verifiedMobile ?? id.Pending;
            var phoneDetails=AnalyticsPhone.Describe(mobile);
            var phoneStatus=linked is not null?"verified":verifiedMobile is not null?"unknown":id.Pending is not null?"pending":"none";
            if (linked is not null) seenPhones.Add(linked);
            var state = conversations.TryGetValue(id.Phone,out var byId) ? byId
                : linked is not null && conversations.TryGetValue(linked,out var byLink) ? byLink : null;
            state?.RecordTransferAmount();
            var email = (id.Email ?? (id.Phone.StartsWith("email:",StringComparison.Ordinal) ? id.Phone[6..] : null))?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(email)) email = null;
            var known = new[]{id.Phone,linked}.Where(k=>k is not null&&waitlistNumbers.ContainsKey(k!)).Select(k=>waitlistNumbers[k!]).ToList();
            var number = known.Count>0 ? known.Min() : nextNumber++;
            userList.Add(new { userId = id.UserId, publicId = id.PublicId, waitlistNumber = number, userNumber = number,
                phoneAvatarKey = verifiedMobile is null ? null : AvatarKey(verifiedMobile), avatarId = id.Avatar,
                name = state?.Name ?? "لم يحدد الاسم", email,
                mobile = phoneDetails.Masked, phoneStatus, phoneCountry = phoneDetails.Country, phoneDialCode = phoneDetails.DialCode,
                operations = state?.RecordedTransferAmounts ?? 0,
                averageOperations = state is null || state.ConversationCount == 0 ? 0 : (decimal)state.RecordedTransferAmounts / state.ConversationCount,
                conversations = state?.ConversationCount ?? 0,
                registeredAt = state?.RegisteredAt?.ToString("O") ?? id.CreatedAt });
            if (state is not null) { conversationsCount += state.ConversationCount; transfers += state.RecordedTransferAmounts; repeats += state.RecordedTransferAmounts; recordedAmounts += state.RecordedTransferAmounts; totalAmounts += state.TransferAmountTotal; }
        }
        // Conversation-only rows (no identity yet) still appear.
        foreach (var (phone, state) in conversations)
        {
            if (seenPhones.Contains(phone)) continue;
            state.RecordTransferAmount();
            var number = waitlistNumbers.TryGetValue(phone, out var assignedNumber) ? assignedNumber : nextNumber++;
            var phoneDetails=AnalyticsPhone.Describe(phone);
            userList.Add(new { userId = (string?)null, publicId = (string?)null, waitlistNumber = number, userNumber = number,
                phoneAvatarKey = AvatarKey(phone), avatarId = (string?)null,
                name = state.Name ?? "لم يحدد الاسم", email = (string?)null,
                mobile = phoneDetails.Masked, phoneStatus = "unknown", phoneCountry = phoneDetails.Country, phoneDialCode = phoneDetails.DialCode, operations = state.RecordedTransferAmounts,
                averageOperations = state.ConversationCount == 0 ? 0 : (decimal)state.RecordedTransferAmounts / state.ConversationCount,
                conversations = state.ConversationCount,
                registeredAt = state.RegisteredAt?.ToString("O") ?? (string.IsNullOrWhiteSpace(state.Name) ? null : state.FirstMessageAt?.ToString("O")) });
            conversationsCount += state.ConversationCount; transfers += state.RecordedTransferAmounts; repeats += state.RecordedTransferAmounts; recordedAmounts += state.RecordedTransferAmounts; totalAmounts += state.TransferAmountTotal;
        }
        long users = userList.Count;
        return new { userList, users, conversations = conversationsCount, transfers, totalAmounts,
            averageAmounts = recordedAmounts == 0 ? 0 : totalAmounts / recordedAmounts,
            averageOperations = users == 0 ? 0 : (decimal)repeats / users,
            recordedAmounts, updatedAt = DateTimeOffset.UtcNow };
    }

    private static void Add(DbCommand cmd, string name, string value)
    {
        var parameter = cmd.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; cmd.Parameters.Add(parameter);
    }

    private static void Add(DbCommand cmd, string name, int value)
    {
        var parameter = cmd.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; cmd.Parameters.Add(parameter);
    }

    public sealed class Session(ConversationStore store, string phone, ConversationState state, SemaphoreSlim gate) : IAsyncDisposable
    {
        public ConversationState State { get; } = state;
        public async Task SaveAsync(CancellationToken ct) => await store.SaveAsync(phone, State, ct);
        public Task<bool> SaveWalletRegistrationAsync(string legalVersion,string email,string? sessionToken,CancellationToken ct) => store.SaveAsync(phone,State,ct,legalVersion,email,sessionToken);
        public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
    }
}
