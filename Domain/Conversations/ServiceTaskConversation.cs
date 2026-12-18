using System.Text.RegularExpressions;
namespace RePay.WhatsAppPoc.Services;

public sealed record ServiceTaskState(string Kind,string Request,List<SourceOption> Options,DateTimeOffset ExpiresAt,List<string>? Details=null,DateTimeOffset? UpdatedAt=null);
public sealed class ServiceTaskConversation(StudioAgentClient core)
{
    public IReadOnlyList<SourceOption> LastSources {get;private set;}=[];
    public IReadOnlyList<SourceOption> LastReferences {get;private set;}=[];
    public string? LastFollowUp {get;private set;}
    public ServiceReviewDraft? LastReview {get;private set;}
    public void ResetSources(){LastSources=[];LastReferences=[];LastFollowUp=null;LastReview=null;}
    private static bool Intent(string input)=>Regex.IsMatch(NameConversation.Normalize(input).Trim(),
        @"^(?:(?:ابي|ابغي|ابغى|اريد|ودي|ممكن|لو سمحت)\s+)?(?:احجز|احجزي|حجز لي|اطلب لي|اطلب|اشتري لي|اشتري|اشتر لي|book|reserve|order|buy me)(?:\s|$)",RegexOptions.IgnoreCase);
    public static bool TrySelection(ConversationState state,string input,DateTimeOffset now,out string reply)
    =>TrySelection(state,input,now,out reply,out _);
    private static bool TrySelection(ConversationState state,string input,DateTimeOffset now,out string reply,out SourceOption? selected)
    {
        reply="";selected=null;
        if(state.ServiceTask is not { } task)return false;
        if(task.ExpiresAt<=now||task.Options.Count==0)return false;
        var normalized=NameConversation.Normalize(ConversationLifecycle.EnglishDigits(input)).Trim().ToLowerInvariant();
        var match=Regex.Match(normalized,@"^(?:(?:اختار|اختر|ابغى|ابي|احجز|اطلب|خذ|الخيار|option|choose|select|book|order)\s+)*(?:رقم\s+)?([1-9]|الاول|الاولى|الثاني|الثانية|الثالث|الثالثة|first|second|third)[.!؟?]?$");
        if(!match.Success)return false;
        var n=match.Groups[1].Value switch {"1" or "الاول" or "الاولى" or "first"=>1,"2" or "الثاني" or "الثانية" or "second"=>2,"3" or "الثالث" or "الثالثة" or "third"=>3,_=>int.Parse(match.Groups[1].Value)};
        var en=state.PreferredReplyLanguage=="en"||(!Regex.IsMatch(input,@"[ء-ي]")&&state.Language=="en");
        if(n>task.Options.Count){reply=en?"That option isn't available. Pick one of the displayed options.":"هذا الخيار غير موجود، اختر من الخيارات المعروضة.";return true;}
        var chosen=task.Options[n-1];selected=chosen;
        if(chosen.Card is {Kind:"flight"} card)
        {
            reply=en?$"Option {n}: {card.Caption}\n{chosen.Url}\nReview this itinerary and current fare on the provider page. No booking or payment has been made.":$"الخيار {n}: {card.Caption}\n{chosen.Url}\nراجع الرحلة والسعر الحالي في صفحة الحجز. ما تم حجز أو دفع.";
            return true;
        }
        reply=en?$"{chosen.Title}\n{chosen.Url}\nContinue directly with the provider. Check the current price and terms. No booking, order, or payment has been made.":$"{chosen.Title}\n{chosen.Url}\nتابع من رابط الجهة وراجع السعر والشروط الحالية. ما تم حجز أو طلب أو دفع.";
        return true;
    }
    public async Task<string?> TryReplyAsync(ConversationState state,string input,CancellationToken ct)
    {
        ResetSources();
        var now=DateTimeOffset.UtcNow;
        ServiceTaskMemory.Sanitize(state,now);
        if(TrySelection(state,input,now,out var selection,out var chosen))
        {
            if(chosen is not null&&state.ServiceTask is { } task)
            {
                var language=state.PreferredReplyLanguage??(Regex.IsMatch(input,@"[ء-ي]")?"ar":state.Language);
                LastReferences=[chosen];
                LastReview=ServiceReviewDraft.Prepare(task,chosen,language,now);
                if(LastReview is not null)
                    return language=="en"?"Here’s your selected option. Review the details and continue with the provider. No booking or payment has been made.":"جهزت لك الخيار اللي اخترته. راجع التفاصيل وكمل مع الجهة. ما تم حجز أو دفع.";
                if(chosen.Card is not {Kind:"flight"})LastSources=[chosen];
            }
            return selection;
        }
        var control=ServiceTaskMemory.TryControl(state,input,now);
        if(control is not null)return control;
        if((state.ServiceTask?.Options.Count is null or 0)&&ServiceTaskMemory.IsSelection(input)&&!SendAmount.TryParseReply(input,out _))
            return state.Language=="en"?"There are no active options. Tell me which task to resume or search again.":"ما فيه خيارات نشطة، قل لي أي مهمة نكملها أو نبحث من جديد.";
        var continuing=false;
        if(!Intent(input)) {
            if(state.ServiceTask is {Options.Count:>0}&&ServiceTaskMemory.IsContinuation(input))
                return state.Language=="en"?"Which option? Send me its number.":"أكيد، أي خيار تبي؟ اكتب رقمه.";
            if(state.ServiceTask is {Options.Count:>0}&&Regex.IsMatch(NameConversation.Normalize(input),@"^(?:اكد|اكد الحجز|اكد الطلب|تمم الحجز|confirm|confirm booking|confirm order)$",RegexOptions.IgnoreCase))
                return state.Language=="en"?"Select a numbered option to continue with the provider. I cannot confirm it yet.":"اختر رقم الخيار عشان أعطيك رابط الجهة. ما أقدر أؤكد الحجز أو الطلب بالنيابة عنك حاليًا.";
            // Only affirmative responses or explicit edits continue a task with
            // existing options. A new topic must never silently reuse its options.
            continuing=state.ServiceTask is { } active&&(
                ServiceTaskMemory.IsContinuation(input)||
                Regex.IsMatch(NameConversation.Normalize(input),@"^(?:غير|عدل|خلها|خله|بدل|ابي نفس|ابغى نفس|change|update|make it|instead|same)",RegexOptions.IgnoreCase)||
                active.Options.Count==0&&input.Length<=150&&!Regex.IsMatch(NameConversation.Normalize(input),@"[؟?]|^(?:وش|كيف|هل|ما|ابي|ابغى|اريد|دور|ابحث|ذكرني|why|what|how|hello|hi|هلا|السلام|find|search|remind|i want)(?:\s|$)",RegexOptions.IgnoreCase));
            if(!continuing){ServiceTaskMemory.Pause(state,now);return null;}
        } else {
            ServiceTaskMemory.Pause(state,now);
        }
        if(!core.IsConfigured)return null;
        TransferConversation.DetectLanguage(state,input);
        state.Transfer=null;state.PendingReviewButton=null;
        try
        {
            var result=await core.ReplyDetailedAsync(ContextConversation.Context(state,input),ct);
            var options=StudioAgentClient.SafeSources(result.Results);
            LastSources=options;LastReferences=StudioAgentClient.SafeSources(result.References??result.Results);LastFollowUp=StudioAgentClient.SafeFollowUp(result.FollowUp);
            var request=ConversationMemory.Redact(input);
            var status=result.Service;
            if(status is not null && status.Kind is ("booking" or "order") && status.Status is ("options_ready" or "clarifying"))
                ServiceTaskMemory.Set(state,status.Kind,request,options,now,continuing);
            else ServiceTaskMemory.Pause(state,now);
            return StudioAgentClient.Format(result);
        }
        catch when(!ct.IsCancellationRequested){ServiceTaskMemory.Pause(state,now);return state.Language=="en"?"I couldn't check the available options right now. Please try again.":"ما قدرت أتحقق من الخيارات الآن، جرّب مرة ثانية.";}
    }
}
