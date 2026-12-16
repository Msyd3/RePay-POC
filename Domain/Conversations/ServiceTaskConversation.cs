using System.Text.RegularExpressions;
namespace RePay.WhatsAppPoc.Services;

public sealed record ServiceTaskState(string Kind,string Request,List<SourceOption> Options,DateTimeOffset ExpiresAt);
public sealed class ServiceTaskConversation(StudioAgentClient core)
{
    public IReadOnlyList<SourceOption> LastSources {get;private set;}=[];
    public void ResetSources()=>LastSources=[];
    private static bool Intent(string input)=>Regex.IsMatch(NameConversation.Normalize(input).Trim(),
        @"^(?:(?:ابي|ابغي|ابغى|اريد|ودي|ممكن|لو سمحت)\s+)?(?:احجز|احجزي|حجز لي|اطلب لي|اطلب|اشتري لي|اشتري|اشتر لي|book|reserve|order|buy me)(?:\s|$)",RegexOptions.IgnoreCase);
    public static bool TrySelection(ConversationState state,string input,DateTimeOffset now,out string reply)
    {
        reply="";
        if(state.ServiceTask is not { } task)return false;
        if(task.ExpiresAt<=now){state.ServiceTask=null;return false;}
        var normalized=NameConversation.Normalize(ConversationLifecycle.EnglishDigits(input)).Trim().ToLowerInvariant();
        var match=Regex.Match(normalized,@"^(?:(?:اختار|اختر|ابغى|ابي|احجز|اطلب|خذ|الخيار|option|choose|select|book|order)\s+)*(?:رقم\s+)?([1-3]|الاول|الاولى|الثاني|الثانية|الثالث|الثالثة|first|second|third)[.!؟?]?$");
        if(!match.Success)return false;
        var n=match.Groups[1].Value switch {"1" or "الاول" or "الاولى" or "first"=>1,"2" or "الثاني" or "الثانية" or "second"=>2,_=>3};
        var en=state.PreferredReplyLanguage=="en"||(!Regex.IsMatch(input,@"[ء-ي]")&&state.Language=="en");
        if(n>task.Options.Count){reply=en?"That option isn't available. Pick one of the displayed options.":"هذا الخيار غير موجود، اختر من الخيارات المعروضة.";return true;}
        var chosen=task.Options[n-1];
        reply=en?$"{chosen.Title}\n{chosen.Url}\nContinue directly with the provider. Check the current price and terms. No booking, order, or payment has been made.":$"{chosen.Title}\n{chosen.Url}\nتابع من رابط الجهة وراجع السعر والشروط الحالية. ما تم حجز أو طلب أو دفع.";
        return true;
    }
    public async Task<string?> TryReplyAsync(ConversationState state,string input,CancellationToken ct)
    {
        ResetSources();
        var now=DateTimeOffset.UtcNow;
        if(TrySelection(state,input,now,out var selection))return selection;
        if(state.ServiceTask is { ExpiresAt:var expiry } && expiry<=now)state.ServiceTask=null;
        if(!Intent(input)) {
            // Let clarification turns use the normal agent and its recent history.
            if(state.ServiceTask is { Options.Count:>0 } && Regex.IsMatch(NameConversation.Normalize(input),@"^(?:اكد|اكد الحجز|اكد الطلب|تمم الحجز|confirm|confirm booking|confirm order)$",RegexOptions.IgnoreCase))
                return state.Language=="en"?"Select a numbered option to continue with the provider. I cannot confirm it yet.":"اختر رقم الخيار عشان أعطيك رابط الجهة. ما أقدر أؤكد الحجز أو الطلب بالنيابة عنك حاليًا.";
            if(state.ServiceTask is { Options.Count:>0 })state.ServiceTask=null;
            if(state.ServiceTask is not {Options.Count:0})return null;
            // Only use short clearly responsive details; unrelated topics route normally.
            if(input.Length>150||NameConversation.IsRequest(input)||TransferConversation.IsTransferRequest(input)||Regex.IsMatch(input,@"[؟?]|^(?:وش|كيف|هل|ما|why|what|how|hello|hi|هلا|السلام)\b",RegexOptions.IgnoreCase)){state.ServiceTask=null;return null;}
        }
        if(!core.IsConfigured)return null;
        TransferConversation.DetectLanguage(state,input);
        state.Transfer=null;state.PendingReviewButton=null;
        try
        {
            var result=await core.ReplyDetailedAsync(ContextConversation.Context(state,input),ct);
            var options=StudioAgentClient.SafeSources(result.Results);
            LastSources=options;
            var request=state.ServiceTask?.Options.Count==0?state.ServiceTask.Request:ConversationMemory.Redact(input);
            var status=result.Service;
            if(status is not null && status.Kind is ("booking" or "order"))
                state.ServiceTask=new ServiceTaskState(status.Kind,request,options,now.AddMinutes(30));
            else state.ServiceTask=null;
            return StudioAgentClient.Format(result);
        }
        catch when(!ct.IsCancellationRequested){state.ServiceTask=null;return state.Language=="en"?"I couldn't check the available options right now. Please try again.":"ما قدرت أتحقق من الخيارات الآن، جرّب مرة ثانية.";}
    }
}
