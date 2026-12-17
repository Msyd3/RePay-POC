using System.Security.Cryptography;
using System.Text;
using System.Globalization;
namespace RePay.WhatsAppPoc.Services;

public sealed record ScheduledReminder(string Id, string Phone, string Body, DateTimeOffset DueAt, string Language, string Status);

public sealed partial class ConversationStore
{
    private static string ReminderTime(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public async Task<ScheduledReminder?> ScheduleReminderAsync(string phone, string inboundId, string body, DateTimeOffset due, DateTimeOffset windowEnds, string language, DateTimeOffset now, CancellationToken ct)
    {
        if (due <= now || due >= windowEnds || body.Length is < 1 or > 320) throw new ArgumentException("Invalid reminder");
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(phone + ":" + inboundId)));
        await using var db = CreateConnection(); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {SchemaPrefix}repay_reminders (id,phone,body,due_at,window_ends_at,language,status,created_at)
            SELECT @id,@phone,@body,@due,@window,@lang,'pending',@now
            WHERE (SELECT COUNT(*) FROM {SchemaPrefix}repay_reminders WHERE phone=@phone AND status='pending') < 10
            ON CONFLICT(id) DO NOTHING
            """;
        Add(cmd,"id",id); Add(cmd,"phone",phone); Add(cmd,"body",body); Add(cmd,"due",ReminderTime(due));
        Add(cmd,"window",ReminderTime(windowEnds)); Add(cmd,"lang",language); Add(cmd,"now",ReminderTime(now));
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText = $"SELECT id,phone,body,due_at,language,status FROM {SchemaPrefix}repay_reminders WHERE id=@id AND phone=@phone";
        Add(cmd,"id",id); Add(cmd,"phone",phone);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadReminder(r) : null;
    }

    public async Task<ScheduledReminder?> ClaimDueReminderAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db=CreateConnection(); await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_reminders SET status='expired',body='' WHERE status='pending' AND window_ends_at <= @now";
        Add(cmd,"now",ReminderTime(now)); await cmd.ExecuteNonQueryAsync(ct);
        // A process interrupted during send must not send twice. Leave it uncertain.
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_reminders SET status='uncertain',body='' WHERE status='sending' AND due_at <= @stale";
        cmd.Parameters.Clear(); Add(cmd,"stale",ReminderTime(now.AddMinutes(-5))); await cmd.ExecuteNonQueryAsync(ct);
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_reminders WHERE status NOT IN ('pending','sending') AND created_at < @before";
        cmd.Parameters.Clear(); Add(cmd,"before",ReminderTime(now.AddDays(-7))); await cmd.ExecuteNonQueryAsync(ct);
        cmd.Parameters.Clear();
        cmd.CommandText=$"""
            UPDATE {SchemaPrefix}repay_reminders SET status='sending'
            WHERE id = (SELECT id FROM {SchemaPrefix}repay_reminders WHERE status='pending' AND due_at <= @now AND window_ends_at > @now ORDER BY due_at,id LIMIT 1)
            AND status='pending'
            RETURNING id,phone,body,due_at,language,status
            """;
        Add(cmd,"now",ReminderTime(now));
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?ReadReminder(r):null;
    }

    private static ScheduledReminder ReadReminder(System.Data.Common.DbDataReader r) =>
        new(r.GetString(0),r.GetString(1),r.GetString(2),DateTimeOffset.Parse(r.GetString(3),CultureInfo.InvariantCulture),r.GetString(4),r.GetString(5));

    public async Task FinishReminderAsync(string id,string? providerId,CancellationToken ct,bool rejected=false)
    {
        await using var db=CreateConnection(); await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_reminders SET status=@state,provider_message_id=@provider,body='' WHERE id=@id AND status='sending'";
        Add(cmd,"state",rejected?"failed":string.IsNullOrWhiteSpace(providerId)?"uncertain":"accepted");
        Add(cmd,"provider",providerId??""); Add(cmd,"id",id); await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordReminderStatusAsync(string providerId,string status,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerId)||status is not ("delivered" or "read" or "failed"))return;
        await using var db=CreateConnection(); await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_reminders SET status=@state WHERE provider_message_id=@provider AND status='accepted'";
        Add(cmd,"state",status=="failed"?"failed":"delivered"); Add(cmd,"provider",providerId); await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> CancelRemindersAsync(string phone,CancellationToken ct)
    {
        await using var db=CreateConnection(); await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"UPDATE {SchemaPrefix}repay_reminders SET status='cancelled',body='' WHERE phone=@phone AND status='pending'";
        Add(cmd,"phone",phone); return await cmd.ExecuteNonQueryAsync(ct);
    }
}
