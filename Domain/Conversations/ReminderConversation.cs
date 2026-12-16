using System.Text.RegularExpressions;
namespace RePay.WhatsAppPoc.Services;

public static class ReminderConversation
{
    private static readonly Regex Request = new(@"^(?:لو سمحت\s+|please\s+)?(?:ذكرني|ذكّرني|remind me)\b",RegexOptions.IgnoreCase);
    private static readonly Regex Delay = new(@"(?:بعد\s*|\bin\s+)(?:(?<n>\d{1,4}|واحد[هة]?|اثنين|اثنتين|ثلاث[هة]?|اربع[هة]?|خمس[هة]?|عشر[هة]?|one|two|three|four|five|ten)\s*)?(?<u>دقيقتين|دقيقتان|دقايق|دقائق|دقيق[هة]|ساعتين|ساعتان|ساع[هة]|ساعات|minutes?|mins?|hours?|hrs?)\b",RegexOptions.IgnoreCase);
    private static bool IsSecret(string text) => ConversationMemory.IsSensitive(text) || ConversationMemory.Redact(text).Contains("محجوب") ||
        Regex.IsMatch(text,@"(?:\b(?:otp|cvv|password|passcode|api.?key|access.?token|card number|passport number|national id)\b|رمز التحقق|الرقم السري|كلم[هة] (?:السر|المرور)|رقم (?:البطاق[هة]|الهوي[هة]|الجواز|الحساب))",RegexOptions.IgnoreCase);

    public static async Task<string?> TryReplyAsync(ConversationStore store,ConversationState state,string phone,string messageId,string raw,DateTimeOffset sentAt,DateTimeOffset now,CancellationToken ct)
    {
        var normalized=ConversationLifecycle.EnglishDigits(NameConversation.Normalize(raw));
        var english=state.PreferredReplyLanguage=="en"||(state.PreferredReplyLanguage!="ar"&&!Regex.IsMatch(raw,@"[ء-ي]"));
        if(Regex.IsMatch(normalized,@"^(?:الغ (?:كل )?تذكيراتي|الغي (?:كل )?تذكيراتي|cancel all (?:my )?reminders)[.!؟?]?$",RegexOptions.IgnoreCase))
        {
            var cancelled=await store.CancelRemindersAsync(phone,ct);
            return english?$"Cancelled {cancelled} pending reminders.":$"تم إلغاء {cancelled} تذكير من التذكيرات المعلقة.";
        }
        var start=Request.Match(normalized);
        if(!start.Success)return null;
        var m=Delay.Match(normalized,start.Length);
        if(!m.Success && Regex.IsMatch(normalized,@"(?:بعد\s+(?:(?:\d+|ثلاثه|اربعه|خمسه|ست[هة]|سبع[هة]|عشر[هة])\s*)?(?:يوم|يومين|ايام|اسبوع|اسبوعين|اسابيع|شهر|شهرين|اشهر|سنه|سنين|سنوات)|\bin\s+(?:\d+|a|an|one|two|three)\s+(?:days?|weeks?|months?|years?)\b)",RegexOptions.IgnoreCase))
            return english?"Longer reminders are planned for the RePay app, not WhatsApp. WhatsApp supports reminders up to 23 hours.":"التذكيرات الأطول بنوفرها في تطبيق ري باي، مو الواتساب. حاليًا واتساب يدعم تذكير من دقيقة إلى 23 ساعة.";
        if(!m.Success)return english?"Tell me what to remind you about and when, for example: Remind me in 2 minutes to drink water.":"قل لي وش أذكّرك فيه وبعد كم، مثلا: ذكرني بعد دقيقتين أشرب موية.";
        var u=m.Groups["u"].Value.ToLowerInvariant(); var nText=m.Groups["n"].Value.ToLowerInvariant();
        var n=int.TryParse(nText,out var parsed)?parsed:nText switch {"اثنين" or "اثنتين" or "two"=>2,"ثلاث" or "ثلاثة" or "ثلاثه" or "three"=>3,"اربع" or "اربعة" or "اربعه" or "four"=>4,"خمس" or "خمسة" or "خمسه" or "five"=>5,"عشر" or "عشرة" or "عشره" or "ten"=>10,_=>u is "دقيقتين" or "دقيقتان" or "ساعتين" or "ساعتان"?2:1};
        var minutes=u.StartsWith("ساع")||u.StartsWith("hour")||u.StartsWith("hr")?n*60:n;
        if(minutes is < 1 or > 1380 || now.AddMinutes(minutes)>=sentAt.AddHours(24))
            return english?"I can currently schedule WhatsApp reminders from 1 minute to 23 hours. Longer reminders are planned for the RePay app, not WhatsApp.":"أقدر أجدول تذكير واتساب من دقيقة إلى 23 ساعة حاليًا. التذكيرات الأطول بنوفرها في تطبيق ري باي، مو الواتساب.";
        // Preserve original meaning; normalization only strips Arabic marks/normalizes letters.
        var body=(normalized[start.Length..m.Index]+" "+normalized[(m.Index+m.Length)..]).Trim();
        body=Regex.Replace(body,@"^(?:to\s+|ان\s+|اني\s+)","",RegexOptions.IgnoreCase).Trim();
        if(body.Length==0||body.Length>320)return english?"Add a short reminder text (up to 320 characters).":"اكتب وش أذكّرك فيه بنص قصير.";
        if(IsSecret(body)||Regex.IsMatch(body,@"\b\d{4,8}\b"))return english?"I can’t store sensitive information in reminders.":"ما أقدر أحفظ معلومات حساسة ضمن التذكيرات.";
        var scheduled=await store.ScheduleReminderAsync(phone,messageId,body,now.AddMinutes(minutes),sentAt.AddHours(24),english?"en":"ar",now,ct);
        if(scheduled is null)return english?"You have 10 pending reminders. Cancel some before adding more.":"عندك 10 تذكيرات معلقة. ألغِها قبل إضافة المزيد.";
        if(scheduled.Status!="pending")return english?"That reminder was already processed.":"تمت معالجة هذا التذكير سابقًا.";
        var local=scheduled.DueAt.ToOffset(TimeSpan.FromHours(3));
        return english?$"Done, I’ll remind you at {local:HH:mm} Riyadh time: {body} ⏰":$"تم، بذكّرك الساعة {local:HH:mm} بتوقيت الرياض: {body} ⏰";
    }
}
