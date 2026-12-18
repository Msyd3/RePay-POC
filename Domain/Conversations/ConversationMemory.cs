using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// Channel adapters persist this bounded, non-sensitive context alongside their
// authenticated customer state. The agent receives only the sanitized history
// and closed preference IDs, never the user's phone, national ID or card data.
public static class ConversationMemory
{
    public const int MaxTurns = 24;
    public static readonly TimeSpan HistoryLifetime = TimeSpan.FromDays(30);
    private const string Hidden = "[بيانات حساسة محجوبة]";
    private static readonly Dictionary<string,string> PreferencePatterns = new()
    {
        ["coffee"] = @"قهو[هة]|coffee|كوفي", ["tea"] = @"شاي|tea", ["football"] = @"كرة القدم|الكورة|football|soccer",
        ["travel"] = @"السفر|travel", ["technology"] = @"التقنية|التكنولوجيا|technology|tech", ["books"] = @"القراءة|الكتب|reading|books",
        ["pizza"] = @"بيتزا|pizza", ["burgers"] = @"برجر|burger", ["italian"] = @"ايطالي|إيطالي|italian",
        ["japanese"] = @"ياباني|japanese", ["localFood"] = @"اكل سعودي|أكل سعودي|سعودي|saudi food",
        ["quiet"] = @"اماكن هادئ[هة]|أماكن هادئ[هة]|quiet places", ["budget"] = @"اقتصادي[هة]|رخيص[هة]|budget.friendly",
        ["luxury"] = @"فاخر[هة]|luxury", ["outdoors"] = @"اماكن مفتوح[هة]|أماكن مفتوح[هة]|outdoors",
        ["shortReplies"] = @"ردود مختصر[هة]|رد مختصر|short replies|brief answers", ["detailedReplies"] = @"ردود مفصل[هة]|detailed replies"
    };
    // Only closed city/airport IDs are stored, not addresses or location coordinates.
    private static readonly Dictionary<string,string> Airports = new()
    {
        ["RUH"]=@"(?:ال)?رياض|riyadh", ["JED"]=@"جد[هة]|jeddah|jiddah", ["DMM"]=@"الدمام|dammam",
        ["MED"]=@"المدينة(?: المنورة)?|medina|madinah", ["AHB"]=@"ابها|abha", ["TUU"]=@"تبوك|tabuk",
        ["ELQ"]=@"القصيم|بريدة|qassim|buraidah", ["GIZ"]=@"جازان|جيزان|jazan|jizan",
        ["LON"]=@"لندن|london", ["PAR"]=@"باريس|paris", ["DXB"]=@"دبي|dubai", ["DOH"]=@"الدوحة|doha",
        ["CAI"]=@"القاهرة|cairo", ["IST"]=@"اسطنبول|istanbul", ["AUH"]=@"ابو ?ظبي|abu dhabi",
        ["BAH"]=@"البحرين|bahrain", ["KWI"]=@"الكويت|kuwait", ["MCT"]=@"مسقط|muscat", ["NYC"]=@"نيو ?يورك|new york"
    };
    private static string? AirportAfter(string text,string markers)
    {
        foreach(var (code,pattern) in Airports)
            if(Match(text,@"(?:^|[^\p{L}])(?:"+markers+@")\s*(?:مطار\s*|airport\s*)?(?:"+pattern+"|"+code+@")(?=$|[^\p{L}\p{N}])"))return code;
        return null;
    }
    private static bool TravelRequest(string text)=>Match(text,@"طيران|تذكر[هة]|تذاكر|رحل[هة]|رحلات|سفر|اسافر|بسافر|flight|airline|airfare|plane ticket|travel");
    private static bool Match(string text,string pattern) => Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    public static bool IsForgetRequest(string input) => Match(NameConversation.Normalize(input), @"^(?:(?:انس|انسى|امسح|احذف|لا تحفظ)\s+(?:كل\s+)?(?:محادثتي|محادثاتنا|ذاكرتك|تفضيلاتي|اللي تعرفه عني|كل شي عني)|forget (?:everything|my preferences|our chat|what you know about me)|clear (?:my )?(?:chat|memory|preferences))$");
    public static bool IsSensitive(string input)
    {
        var text=ConversationLifecycle.EnglishDigits(input);
        return Match(text, @"(?:رمز\s*(?:التحقق|الدخول|الأمان|الامان)|كلم[هة]\s*(?:المرور|السر)|الرقم\s*السري|رقم\s*(?:هويتي|الهوي[هة]|الجواز|البطاق[هة]|الحساب)|\botp\b|\bcvv\b|password|passcode|verification code|national id|passport number|card number|api.?key|access.?token)\s*(?:هو|هي|is|[:=])?\s*[\p{L}\d_-]*\d{2,}")
            || Match(text,@"(?:password|كلمة السر|كلمة المرور|api.?key|access.?token)\s*(?:is|هو|هي|[:=])\s*\S+")
            || Match(text,@"(?:عنواني|عنوان منزلي|my home address|my address|رقم الجواز|passport number)\s*(?:هو|هي|is|[:=])\s*\S+");
    }
    public static string Redact(string value)
    {
        var text=ConversationLifecycle.EnglishDigits(value ?? "").Trim();
        if(IsSensitive(text))return Hidden;
        if(Match(text,@"^\d{3,8}$"))return "[رقم محجوب]";
        text=Regex.Replace(text,@"(?<!\d)\+?\d[\d ()-]{7,}\d(?!\d)",m=>DateOnly.TryParseExact(m.Value,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _)?m.Value:"[رقم محجوب]");
        text=Regex.Replace(text,@"\bSA\d{22}\b","[حساب محجوب]",RegexOptions.IgnoreCase);
        text=Regex.Replace(text,@"[\w.+-]+@[\w.-]+\.[a-z]{2,}","[بريد محجوب]",RegexOptions.IgnoreCase);
        text=Regex.Replace(text,@"https?://[^\s]+[?#][^\s]*","[رابط خاص محجوب]",RegexOptions.IgnoreCase);
        return text.Length>2400?text[..2400]:text;
    }
    public static void Sanitize(ConversationState state)
    {
        state.Turns=(state.Turns??[]).Where(t=>t.Role is "assistant" or "user")
            .Select(t=>new ChatTurn(t.Role,Redact(t.Text))).Where(t=>!string.IsNullOrWhiteSpace(t.Text)).TakeLast(MaxTurns).ToList();
        state.Preferences=(state.Preferences??[]).Where(PreferencePatterns.ContainsKey).Distinct().Take(20).ToList();
        if(state.PreferredReplyLanguage is not ("ar" or "en"))state.PreferredReplyLanguage=null;
        if(state.PreferredDepartureAirport is { } airport&&!Airports.ContainsKey(airport))state.PreferredDepartureAirport=null;
        if(state.LastTravelDestination is { } destination&&!Airports.ContainsKey(destination))state.LastTravelDestination=null;
        ServiceTaskMemory.Sanitize(state,DateTimeOffset.UtcNow);
        state.LastReferences=StudioAgentClient.SafeSources(state.LastReferences).Select(o=>o with {Image=null,Card=null}).ToList();
    }
    public static void Observe(ConversationState state,string input)
    {
        if(IsSensitive(input))return;
        var text=NameConversation.Normalize(input);
        var departure=AirportAfter(text,@"انا من|انا ساكن في|اسكن في|مطار انطلاقي|مطار الانطلاق|افضل مطار|i live in|i am from|i.m from|my home airport is|my departure airport is");
        if(departure is null&&(Match(text,@"بطلع|اطلع|اغادر|انطلق|بسافر|اسافر|رحلتي|انطلاقي|leave|depart|fly|flying")||Match(state.Turns.LastOrDefault(t=>t.Role=="assistant")?.Text??"", @"مطار الانطلاق|من وين|مدينة الانطلاق|departure|where are you flying from"))) 
            departure=AirportAfter(text,@"من|from");
        if(departure is not null)state.PreferredDepartureAirport=departure;
        var previousQuestion=state.Turns.LastOrDefault(t=>t.Role=="assistant")?.Text??"";
        if(TravelRequest(text)||Match(previousQuestion,@"وجهة|وين تبي تسافر|وين بتسافر|مكان ثاني|where would you like to fly|destination|somewhere else"))
        {
            var destination=AirportAfter(text,@"الى|الي|لـ?|على|to|destination")??AirportAfter("to "+text,@"to");
            if(destination is not null)state.LastTravelDestination=destination;
        }
        if(Match(text,@"(?:رد|جاوب|تكلم|اكتب)\s*(?:علي|لي)?\s*(?:بالعربي|عربي|بالعربية)|(?:reply|answer|respond|speak)\s+(?:in\s+)?arabic")) state.PreferredReplyLanguage="ar";
        else if(Match(text,@"(?:رد|جاوب|تكلم|اكتب)\s*(?:علي|لي)?\s*(?:بالانجليزي|انجليزي|بالانجليزية)|(?:reply|answer|respond|speak)\s+(?:in\s+)?english")) state.PreferredReplyLanguage="en";
        else if(Match(text,@"(?:رد|جاوب)\s+(?:بنفس لغتي|بلغة كلامي)|reply in my language"))state.PreferredReplyLanguage=null;
        if(!Match(text,@"^(?:(?:تذكر|احفظ)\s+(?:اني\s+)?)?(?:احب|افضل|يعجبني|ما احب|ما افضل|i like|i prefer|i love|i don't like|i do not like|remember that i like|remember that i prefer)\s+"))return;
        var dislike=Match(text,@"(?:ما احب|ما افضل|don't like|do not like)");
        foreach(var (key,pattern) in PreferencePatterns)
        {
            if(!Match(text,pattern))continue;
            if(dislike)state.Preferences.Remove(key);
            else if(!state.Preferences.Contains(key))state.Preferences.Add(key);
        }
        Sanitize(state);
    }
    // Retrieve only older user-authored facts with a meaningful lexical match.
    // Never replay old assistant claims as facts or as current instructions.
    public static List<string> Relevant(ConversationState state,string input)
    {
        if(IsSensitive(input))return [];
        static HashSet<string> Keys(string text)=>Regex.Matches(NameConversation.Normalize(text).ToLowerInvariant(),@"[\p{L}]{3,}")
            .Select(m=>m.Value).Where(t=>t is not ("ابي" or "ابغى" or "وش" or "كيف" or "ممكن" or "انا" or "تبي" or "the" or "and" or "what" or "you" or "please" or "want")).ToHashSet();
        var query=Keys(input);
        if(query.Count==0)return [];
        return state.Turns.Take(Math.Max(0,state.Turns.Count-8)).Where(t=>t.Role=="user"&&!IsSensitive(t.Text)&&
                Match(t.Text,@"^(?:انا |أنا |اسكن |أسكن |احب |أحب |افضل |أفضل |i live |i prefer |i like |my favorite |my home airport )"))
            .Select(t=>new {Text=Redact(t.Text),Score=Keys(t.Text).Count(query.Contains)})
            .Where(t=>t.Score>0&&!t.Text.Contains("محجوب")&&!t.Text.Contains("https://")).OrderByDescending(t=>t.Score)
            .Select(t=>t.Text.Length>300?t.Text[..300]:t.Text).Distinct().Take(2).ToList();
    }
    public static void Forget(ConversationState state)
    {
        state.ServiceTask=null;
        state.PausedServiceTasks.Clear();
        state.ReminderDraft=null;
        state.Turns.Clear();
        state.Preferences.Clear();
        state.PreferredReplyLanguage=null;
        state.PreferredDepartureAirport=null;
        state.LastTravelDestination=null;
        state.LastReferences.Clear();
    }
}
