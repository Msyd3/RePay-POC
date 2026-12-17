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
    }
    public static void Observe(ConversationState state,string input)
    {
        if(IsSensitive(input))return;
        var text=NameConversation.Normalize(input);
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
    public static void Forget(ConversationState state)
    {
        state.ServiceTask=null;
        state.ReminderDraft=null;
        state.Turns.Clear();
        state.Preferences.Clear();
        state.PreferredReplyLanguage=null;
    }
}
