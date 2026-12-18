using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// A non-financial task can be paused independently of conversation history.
// Do not retain approvals, credentials, transfer drafts or generated images here.
public static class ServiceTaskMemory
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    public static readonly TimeSpan QuoteLifetime = TimeSpan.FromMinutes(30);
    private static string SafeText(string? input) {
        var text=ConversationMemory.Redact(input??"");
        return text.Contains("محجوب",StringComparison.Ordinal)||text.Contains("https://",StringComparison.OrdinalIgnoreCase)
            ? "" : text.Length>400?text[..400]:text;
    }
    private static ServiceTaskState? Clean(ServiceTaskState? task,DateTimeOffset now)
    {
        if(task is null||task.Kind is not ("booking" or "order"))return null;
        var updated=task.UpdatedAt??task.ExpiresAt-QuoteLifetime;
        var request=SafeText(task.Request);
        if(string.IsNullOrWhiteSpace(request)||updated<now-Retention||updated>now.AddMinutes(1))return null;
        var details=(task.Details??[]).Select(SafeText).Where(t=>t.Length>0).Distinct().TakeLast(5).ToList();
        // An expired quote is never selectable, even after a user resumes it.
        var options=task.ExpiresAt>now?StudioAgentClient.SafeSources(task.Options).Select(StudioAgentClient.PersistedOption).ToList():[];
        return task with {Request=request,Options=options,Details=details,UpdatedAt=updated};
    }
    public static void Sanitize(ConversationState state,DateTimeOffset now)
    {
        state.ServiceTask=Clean(state.ServiceTask,now);
        state.PausedServiceTasks=(state.PausedServiceTasks??[]).Select(t=>Clean(t,now))
            .OfType<ServiceTaskState>().OrderByDescending(t=>t.UpdatedAt).DistinctBy(t=>t.Kind).Take(2).ToList();
    }
    public static void Pause(ConversationState state,DateTimeOffset now)
    {
        Sanitize(state,now);
        if(state.ServiceTask is not { } task)return;
        state.PausedServiceTasks.RemoveAll(t=>t.Kind==task.Kind);
        state.PausedServiceTasks.Insert(0,task with {Options=[]});
        state.ServiceTask=null;
    }
    public static void Set(ConversationState state,string kind,string request,IEnumerable<SourceOption> options,DateTimeOffset now,bool continuing=false)
    {
        var prior=continuing&&state.ServiceTask?.Kind==kind?state.ServiceTask:null;
        if(!continuing||prior is null)Pause(state,now);
        var details=prior is null?new List<string>():new List<string>(prior.Details??[]);
        if(prior is not null&&SafeText(request) is {Length:>0} detail&&detail!=prior.Request)details.Add(detail);
        var next=new ServiceTaskState(kind,prior?.Request??request,options.ToList(),now+QuoteLifetime,details,now);
        state.ServiceTask=Clean(next,now);
    }
    private static bool IsMatch(string text,string pattern)=>Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    public static bool IsSelection(string text)=>IsMatch(NameConversation.Normalize(ConversationLifecycle.EnglishDigits(text)).Trim(),
        @"^(?:(?:اختار|اختر|ابغى|ابي|احجز|اطلب|خذ|الخيار|option|choose|select|book|order)\s+)*(?:رقم\s+)?([1-9]|الاول|الاولى|الثاني|الثانية|الثالث|الثالثة|first|second|third)[.!؟?]?$");
    public static bool IsContinuation(string text)=>IsMatch(NameConversation.Normalize(text).Trim(),
        @"^(?:اي|ايه|نعم|تمام|اكمل|كمل|نكمل|yes|sure|continue|resume|go ahead)[.!؟?]?$");
    public static bool IsSpecificResume(string text)=>IsMatch(NameConversation.Normalize(text).Trim(),
        @"^(?:(?:اكمل|كمل|نكمل|استكمل|ارجع ل|نرجع ل)\s*(?:ال)?(?:حجز|رحل[هة]|طلب|شراء)(?:\s+(?:السابق|القديم))?|(?:resume|continue)\s+(?:the\s+|my\s+)?(?:booking|trip|order|purchase))[.!؟?]?$");
    public static bool IsSpecificCancel(string text)=>IsMatch(NameConversation.Normalize(text).Trim(),
        @"^(?:(?:الغ|الغي|الغي|الغاء|كنسل)\s+(?:ال)?(?:حجز|رحل[هة]|طلب|شراء)(?:\s+(?:السابق|القديم))?|cancel\s+(?:my\s+|the\s+)?(?:booking|trip|order|purchase))[.!؟?]?$");
    private static string Kind(string text)=>IsMatch(NameConversation.Normalize(text),@"طلب|شراء|order|purchase")?"order":"booking";
    public static string? TryControl(ConversationState state,string input,DateTimeOffset now)
    {
        Sanitize(state,now);
        var text=NameConversation.Normalize(input).Trim();
        var en=state.PreferredReplyLanguage=="en"||state.PreferredReplyLanguage!="ar"&&!Regex.IsMatch(input,@"[ء-ي]")&&Regex.IsMatch(input,@"[A-Za-z]");
        if(IsMatch(text,@"^(?:مهامي|طلباتي المعلقه|الطلبات المعلقه|الحجوزات المعلقه|my tasks|pending tasks)[؟?!.]?$"))
        {
            var tasks=(state.ServiceTask is { } active?new[]{active}:Array.Empty<ServiceTaskState>()).Concat(state.PausedServiceTasks).DistinctBy(t=>t.Kind).ToList();
            if(tasks.Count==0)return en?"You have no saved service tasks.":"ما عندك مهام محفوظة.";
            return (en?"Your saved tasks:\n":"مهامك المحفوظة:\n")+string.Join("\n",tasks.Select(t=>(en?(t.Kind=="booking"?"Booking: ":"Order: "):(t.Kind=="booking"?"حجز: ":"طلب: "))+t.Request))+
                (en?"\nSay ‘resume booking’ or ‘resume order’ to continue.":"\nقل «كمل الحجز» أو «كمل الطلب» عشان نرجع له.");
        }
        if(IsSpecificCancel(text))
        {
            var kind=Kind(text);
            if(state.ServiceTask?.Kind==kind)state.ServiceTask=null;
            state.PausedServiceTasks.RemoveAll(t=>t.Kind==kind);
            return en?"I cleared that saved task. No booking, order or payment was made.":"حذفت المهمة المحفوظة. ما تم حجز أو طلب أو دفع.";
        }
        if(!IsSpecificResume(text))return null;
        var desired=Kind(text);
        var task=state.ServiceTask?.Kind==desired?state.ServiceTask:state.PausedServiceTasks.FirstOrDefault(t=>t.Kind==desired);
        if(task is null)return en?"I don't have a saved task of that type. What would you like to arrange?":"ما عندي مهمة محفوظة من هالنوع، وش تبي أجهز لك؟";
        if(state.ServiceTask!=task)Pause(state,now);
        state.PausedServiceTasks.RemoveAll(t=>t.Kind==desired);
        // Explicit resume identifies the task but does not renew prices or accept an old option.
        state.ServiceTask=task with {Options=[],ExpiresAt=now};
        var summary=string.Join("، ",new[]{task.Request}.Concat(task.Details??[]));
        return en?$"Let's pick up where we left off: {summary}. What details should I update before checking fresh options?":$"نكمل من هنا: {summary}\nوش تبي تعدّل قبل ما أشيّك على الخيارات من جديد؟";
    }
}
