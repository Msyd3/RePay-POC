using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// Public read-only snapshot. A link carries no authorization to book, purchase,
// authenticate, or charge. Prices shown from search results are indicative only.
public sealed record ServiceReview(string Kind,string Title,string ProviderDomain,string ProviderUrl,
    string? Details,string? DisplayedFare,string Language,DateTimeOffset ExpiresAt)
{
    public string Status => "review_only";
    public bool ExecutionAllowed => false;
}
public sealed record ServiceReviewDraft(string Token,ServiceReview Review)
{
    public static bool ValidToken(string? token)=>token is {Length:64}&&token.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string TokenHash(string token)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    private static string RedactFlightDetails(string caption)
    {
        // Date/time pairs are public itinerary facts, not phone/card numbers.
        var dates=new List<string>();
        var protectedText=Regex.Replace(caption,@"\b20[0-9]{2}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}\b",m=>{
            dates.Add(m.Value);return $"__ITINERARY_DATE_{dates.Count-1}__";
        });
        var safe=ConversationMemory.Redact(protectedText);
        for(var i=0;i<dates.Count;i++)safe=safe.Replace($"__ITINERARY_DATE_{i}__",dates[i],StringComparison.Ordinal);
        return safe;
    }
    public static ServiceReviewDraft? Prepare(ServiceTaskState task,SourceOption chosen,string language,DateTimeOffset now)
    {
        if(task.Kind is not ("booking" or "order")||task.ExpiresAt<=now)return null;
        var safe=StudioAgentClient.SafeSources([chosen]).SingleOrDefault();
        if(safe is null||!task.Options.Any(o=>o.Title==chosen.Title&&o.Url==chosen.Url&&o.Card?.Caption==chosen.Card?.Caption))return null;
        var title=ConversationMemory.Redact(safe.Title);
        if(title.Contains("محجوب")||title.Length==0)return null;
        // The only structured fare supplied by the current verified search adapter
        // is the generated flight caption. Never interpret arbitrary prices or URLs
        // as a seller's payable quote.
        var detail=safe.Card?.Kind=="flight"?RedactFlightDetails(safe.Card.Caption):null;
        if(detail?.Contains("محجوب")==true)detail=null;
        var first=detail?.Split('\n')[0].Split(" | ",StringSplitOptions.None)[0].Trim();
        var fare=first is not null&&Regex.IsMatch(first,@"^[0-9]{1,3}(?:,[0-9]{3})*(?:\.[0-9]{1,2})? SAR$|^[0-9]{1,7}(?:\.[0-9]{1,2})? SAR$")?first:null;
        var expires=now.AddMinutes(5)<task.ExpiresAt?now.AddMinutes(5):task.ExpiresAt;
        return new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            new(task.Kind,title,new Uri(safe.Url).Host,safe.Url,detail,fare,language=="en"?"en":"ar",expires));
    }
}
