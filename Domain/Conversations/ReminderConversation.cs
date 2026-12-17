using System.Globalization;
using System.Text.RegularExpressions;
namespace RePay.WhatsAppPoc.Services;

public sealed record ReminderDraft(string? Body, DateTimeOffset? DueAt, DateTimeOffset ExpiresAt, bool Offer=false);

public static class ReminderConversation
{
    private static readonly Regex Request = new(@"^(?:(?:لو سمحت|ممكن|تكفى|ابي|ابيك|ابغى|ابغاك|اريد|ودي|احتاج|please|can you|could you|i want you to)\s+){0,3}(?:ذكرني|تذكرني|ذكريني|تذكريني|نبهني|تنبهني|remind me)\b",RegexOptions.IgnoreCase);
    private static readonly Regex Delay = new(@"(?:بعد\s*|\bin\s+)(?:(?<n>-?\d{1,4}(?:[.٫]\d+)?|نص|نصف|ربع|واحد[هة]?|اثنين|اثنتين|ثلاث[هة]?|اربع[هة]?|خمس[هة]?|ست[هة]?|سبع[هة]?|ثمان[يهة]*|تسع[هة]?|عشر[هة]?|عشرين|ثلاثين|اربعين|خمسين|ستين|a|an|one|two|three|four|five|six|seven|eight|nine|ten|fifteen|twenty|thirty|forty|fifty|sixty|half(?: an?)?)\s*)?(?<u>دقيقتين|دقيقتان|دقايق|دقائق|دقيق[هة]|دقايق|ساعتين|ساعتان|ساع[هة]|ساعات|minutes?|mins?|hours?|hrs?)\b",RegexOptions.IgnoreCase);
    private static readonly Regex Clock = new(@"(?:(?<tomorrow>بكر[هة]|غدا|tomorrow)\s+)?(?:الساع[هة]|\bat)\s*(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>صباح[ا]?|مساء[ا]?|ص|م|am|pm)?(?=\s|$|[،,.])",RegexOptions.IgnoreCase);
    private static readonly Regex LongDelay = new(@"(?:بعد\s+(?:(?:\d+|ثلاثه|اربعه|خمسه|ست[هة]|سبع[هة]|عشر[هة])\s*)?(?:يوم|يومين|ايام|اسبوع|اسبوعين|اسابيع|شهر|شهرين|اشهر|سنه|سنين|سنوات)|\bin\s+(?:\d+|a|an|one|two|three)\s+(?:days?|weeks?|months?|years?)\b)",RegexOptions.IgnoreCase);
    private const string Yes = @"^(?:اي|ايه|ايوه|نعم|اكيد|تمام|اوكي|اوكيه|ابشر|صح|يلا|ذكرني|ايه ذكرني|yes|yeah|sure|ok|okay|please do)$";
    private const string No = @"^(?:لا|لا شكرا|لا تذكرني|الغاء|الغي|كنسل|خلاص|cancel|no|no thanks)$";
    private static bool IsSecret(string text) => ConversationMemory.IsSensitive(text) || ConversationMemory.Redact(text).Contains("محجوب") ||
        Regex.IsMatch(text,@"(?:\b(?:otp|cvv|password|passcode|api.?key|access.?token|card number|passport number|national id)\b|رمز التحقق|الرقم السري|كلم[هة] (?:السر|المرور)|رقم (?:البطاق[هة]|الهوي[هة]|الجواز|الحساب))",RegexOptions.IgnoreCase);

    private static decimal? DelayMinutes(Match m)
    {
        var u=m.Groups["u"].Value.ToLowerInvariant();var n=m.Groups["n"].Value.ToLowerInvariant();
        decimal count;
        if(n.Length==0)count=u is "دقيقتين" or "دقيقتان" or "ساعتين" or "ساعتان"?2:1;
        else if(n is "a" or "an")count=1;
        else if(n=="ربع")count=.25m;
        else if(n.StartsWith("half"))count=.5m;
        else if(!SendAmount.TryParseReply(n,out count))return null;
        return u.StartsWith("ساع")||u.StartsWith("hour")||u.StartsWith("hr")?count*60:count;
    }
    private static DateTimeOffset? ClockDue(Match m,DateTimeOffset now)
    {
        if(!int.TryParse(m.Groups["h"].Value,out var h))return null;
        var minutes=m.Groups["m"].Success?int.Parse(m.Groups["m"].Value):0;
        var ap=m.Groups["ap"].Value.ToLowerInvariant();
        if(minutes>59||h>23||h<0)return null;
        if(ap.Length>0){if(h is <1 or >12)return null;h=h%12+(ap.StartsWith("م")||ap=="pm"?12:0);}
        else if(h is >=1 and <=12)return null; // Do not guess AM/PM.
        var local=now.ToOffset(TimeSpan.FromHours(3));var date=local.Date.AddDays(m.Groups["tomorrow"].Success?1:0);
        return new DateTimeOffset(date.AddHours(h).AddMinutes(minutes),local.Offset);
    }
    private static string CleanBody(string text)=>Regex.Replace(text.Trim(),@"^(?:to\s+|ان\s+|اني\s+|بـ?خصوص\s+)", "",RegexOptions.IgnoreCase).Trim(' ','.','،',':','!','؟','?');
    private static bool NewTopic(string text)=>TransferConversation.IsTransferRequest(text)||TransferConversation.IsPhoneReply(text)||text.StartsWith("contact:")||NameConversation.IsRequest(text)||Regex.IsMatch(text,@"[?؟]|^(?:وش|كيف|هل|متى|ليش|وين|كم|هلا|السلام|ابحث|دور|احجز|اشتري|ابي|ابغى|what|how|when|where|why|hi|hello|find|search|book|buy)\b",RegexOptions.IgnoreCase);
    private static string Limit(bool english)=>english?"I can currently schedule WhatsApp reminders from 1 minute to 23 hours. Longer reminders are planned for the RePay app, not WhatsApp.":"أقدر أجدول تذكير واتساب من دقيقة إلى 23 ساعة حاليًا. التذكيرات الأطول بنوفرها في تطبيق ري باي، مو الواتساب.";
    private static string AskTime(bool english)=>english?"When should I remind you? For example, in 2 minutes or at 7 PM.":"متى تبي أذكّرك؟ مثلاً بعد دقيقتين أو الساعة 7 مساءً.";
    private static string AskBody(bool english)=>english?"What should I remind you about?":"وش تبي أذكّرك فيه؟";

    // Offers are derived only from a source-backed, explicitly Riyadh-timed
    // sports answer. Never infer a time from the user's message or a model's guess.
    public static bool TryOfferMatch(ConversationState state,string reply,string? followUp,DateTimeOffset now,out string? question)
    {
        question=null;
        if(string.IsNullOrWhiteSpace(followUp)||!Regex.IsMatch(followUp,@"(?:اذكرك|أذكّرك|أذكرك|remind|reminder)",RegexOptions.IgnoreCase))return false;
        var text=ConversationLifecycle.EnglishDigits(NameConversation.Normalize(reply));
        var time=Regex.Match(text,@"(?:الساع[هة]|kickoff\s*:)\s*(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>مساء[ا]?|صباح[ا]?|am|pm)\s*(?:بتوقيت (?:الرياض|السعودية)|riyadh time)",RegexOptions.IgnoreCase);
        if(!time.Success)return false;
        string[] months=["يناير","فبراير","مارس","ابريل","مايو","يونيو","يوليو","اغسطس","سبتمبر","اكتوبر","نوفمبر","ديسمبر"];
        var monthPattern=string.Join("|",months);
        var date=Regex.Match(text,@"(?<!\d)(?<day>\d{1,2})\s+(?<month>"+monthPattern+@")(?:\s+(?<year>20\d{2}))?\b",RegexOptions.IgnoreCase);
        int day,month,year;var local=now.ToOffset(TimeSpan.FromHours(3));
        if(date.Success){day=int.Parse(date.Groups["day"].Value);month=Array.IndexOf(months,date.Groups["month"].Value)+1;year=date.Groups["year"].Success?int.Parse(date.Groups["year"].Value):local.Year;}
        else
        {
            date=Regex.Match(text,@"\b(?<month>January|February|March|April|May|June|July|August|September|October|November|December)\s+(?<day>\d{1,2})(?:,?\s+(?<year>20\d{2}))?\b",RegexOptions.IgnoreCase);
            if(!date.Success)return false;day=int.Parse(date.Groups["day"].Value);month=DateTime.ParseExact(date.Groups["month"].Value,"MMMM",CultureInfo.InvariantCulture).Month;year=date.Groups["year"].Success?int.Parse(date.Groups["year"].Value):local.Year;
        }
        var h=int.Parse(time.Groups["h"].Value);var min=time.Groups["m"].Success?int.Parse(time.Groups["m"].Value):0;
        if(h is <1 or >12||min>59||month<1)return false;
        var ap=time.Groups["ap"].Value.ToLowerInvariant();h=h%12+(ap.StartsWith("م")||ap=="pm"?12:0);
        DateTimeOffset kickoff;
        try{kickoff=new DateTimeOffset(year,month,day,h,min,0,local.Offset);}catch(ArgumentOutOfRangeException){return false;}
        if(kickoff<=now&&!date.Groups["year"].Success&&month<local.Month)try{kickoff=kickoff.AddYears(1);}catch{return false;}
        var due=kickoff.AddMinutes(-30);
        if(due<=now.AddMinutes(1)||due>now.AddHours(23))return false;
        var english=!Regex.IsMatch(reply,@"[ء-ي]");
        var body=english?"The match starts in 30 minutes.":"باقي نص ساعة على المباراة.";
        state.ReminderDraft=new(body,due,now.AddMinutes(15),true);
        question=english?"Want me to remind you 30 minutes before the match?":"تبي أذكّرك قبل المباراة بنص ساعة؟";
        return true;
    }

    public static async Task<string?> TryReplyAsync(ConversationStore store,ConversationState state,string phone,string messageId,string raw,DateTimeOffset sentAt,DateTimeOffset now,CancellationToken ct)
    {
        var normalized=ConversationLifecycle.EnglishDigits(NameConversation.Normalize(raw));
        var english=state.PreferredReplyLanguage=="en"||(state.PreferredReplyLanguage!="ar"&&!Regex.IsMatch(raw,@"[ء-ي]"));
        if(Regex.IsMatch(normalized,@"^(?:الغ (?:كل )?تذكيراتي|الغي (?:كل )?تذكيراتي|cancel all (?:my )?reminders)[.!؟?]?$",RegexOptions.IgnoreCase))
        {
            state.ReminderDraft=null;var cancelled=await store.CancelRemindersAsync(phone,ct);
            return english?$"Cancelled {cancelled} pending reminders.":$"تم إلغاء {cancelled} تذكير من التذكيرات المعلقة.";
        }
        var draft=state.ReminderDraft;
        if(draft?.ExpiresAt<=now)state.ReminderDraft=draft=null;
        var start=Request.Match(normalized);
        if(!start.Success&&draft is null)return null;
        if(draft is not null&&Regex.IsMatch(normalized,No,RegexOptions.IgnoreCase)){state.ReminderDraft=null;return english?"Okay, reminder cancelled.":"تمام، ما راح أضبط التذكير.";}
        if(draft is {Offer:true}&&Regex.IsMatch(normalized,Yes,RegexOptions.IgnoreCase))
            return await SaveAsync(draft.Body!,draft.DueAt!.Value);
        if(!start.Success&&(draft is {Offer:true}||(NewTopic(normalized)||raw.Contains('?')||raw.Contains('؟')))){state.ReminderDraft=null;return null;}
        var rest=start.Success?normalized[start.Length..].Trim():normalized;
        var delay=Delay.Match(rest);var clock=Clock.Match(rest);
        if(!delay.Success&&!clock.Success&&LongDelay.IsMatch(rest)){state.ReminderDraft=null;return Limit(english);}
        DateTimeOffset? due=null;
        Match time=delay.Success?delay:clock;
        if(delay.Success)
        {
            var minutes=DelayMinutes(delay);
            if(minutes is null||minutes<1||minutes>1380){state.ReminderDraft=null;return Limit(english);}
            due=now.AddMinutes((double)minutes.Value);
        }
        else if(clock.Success)
        {
            due=ClockDue(clock,now);
            if(due is null)return english?"Is that AM or PM?":"تقصد صباحًا أو مساءً؟ اكتب الوقت كاملًا.";
        }
        var body=CleanBody(time.Success?(rest[..time.Index]+" "+rest[(time.Index+time.Length)..]):rest);
        if(!start.Success&&draft is not null)
        {
            if(draft.Body is not null)
            {
                if(!time.Success){state.ReminderDraft=null;return null;}
                if(body.Length==0)body=draft.Body;
                else if(body!=draft.Body){state.ReminderDraft=null;return null;}
            }
            if(due is null&&draft.DueAt is not null)due=draft.DueAt;
        }
        if(due is { } d&&(d<=now||d>now.AddHours(23)||d>=sentAt.AddHours(24))){state.ReminderDraft=null;return Limit(english);}
        if(body.Length>320)return english?"Add a short reminder text (up to 320 characters).":"اكتب وش أذكّرك فيه بنص قصير.";
        if(IsSecret(body)||Regex.IsMatch(body,@"\b\d{4,8}\b")){state.ReminderDraft=null;return english?"I can’t store sensitive information in reminders.":"ما أقدر أحفظ معلومات حساسة ضمن التذكيرات.";}
        if(due is null||body.Length==0)
        {
            state.ReminderDraft=new(body.Length==0?null:body,due,now.AddMinutes(15));
            return due is null?AskTime(english):AskBody(english);
        }
        return await SaveAsync(body,due.Value);

        async Task<string> SaveAsync(string content,DateTimeOffset at)
        {
            state.ReminderDraft=null;
            if(at<=now||at>now.AddHours(23)||at>=sentAt.AddHours(24))return Limit(english);
            var scheduled=await store.ScheduleReminderAsync(phone,messageId,content,at,sentAt.AddHours(24),english?"en":"ar",now,ct);
            if(scheduled is null)return english?"You have 10 pending reminders. Cancel some before adding more.":"عندك 10 تذكيرات معلقة. ألغِها قبل إضافة المزيد.";
            if(scheduled.Status!="pending")return english?"That reminder was already processed.":"تمت معالجة هذا التذكير سابقًا.";
            var local=scheduled.DueAt.ToOffset(TimeSpan.FromHours(3));
            return english?$"Done, I’ll remind you at {local:HH:mm} Riyadh time: {content} ⏰":$"تم، بذكّرك الساعة {local:HH:mm} بتوقيت الرياض: {content} ⏰";
        }
    }
}
