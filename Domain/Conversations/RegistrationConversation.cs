using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// Profile collection precedes assistant routing. The authenticated WhatsApp
// sender is already the account key; never ask for or infer a second number.
public static class RegistrationConversation
{
    private static readonly Regex ExplicitName = new(
        @"^\s*(?:اسمي|أنا اسمي|انا اسمي|my name is|i am|i'm)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NotName = new(
        @"[؟?!]|\b(?:مساعد|ري باي|السلام|صباح|مساء|ما ابي|ما ابغى|شكرا|سؤال|ممكن|good morning|good evening|good afternoon|good night|nice to meet you|thank you|who are you|not now|later|repay|help me)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Only answer unambiguous questions about the sender's own profile. Do not
    // turn general identity questions or third-party lookups into account reads.
    private static readonly Regex IdentityQuestion = new(
        @"^(?:(?:طيب|بس|يعني)\s+)?(?:(?:انا\s+(?:مين|منو|من|من اكون)|(?:مين|منو|من)\s+انا|من اكون|(?:هل\s+)?(?:تعرف|تذكر|تتذكر)\s*(?:ني|اسمي|مين انا|من انا|انا مين|انا من)|(?:وش|ايش|شنو|شسم|ما هو|ماهو|ما|كم)\s+اسمي|اسمي ايش|اسمي وش|اسمي)(?:\s+(?:عندك|المسجل|في ري باي|الحين))?|(?:(?:please|hey)\s+)?(?:who am i|do you (?:know|remember) me|do you (?:know|remember) (?:who i am|my name)|what(?:'s| is) my (?:registered |saved )?name))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A complete, valid existing name is a legacy registration, even if it
    // predates the RegisteredAt field. The same account is used by the OS.
    public static bool HasProfile(ConversationState state) =>
        NameConversation.TryFullName(state.Name ?? "", out _);

    public static bool IsIdentityQuestion(string input) =>
        IdentityQuestion.IsMatch(NameConversation.Normalize(input).Replace('’','\''));

    public static bool IsUserIdQuestion(string input) =>
        Regex.IsMatch(NameConversation.Normalize(input).Replace('’','\''), @"^(?:وش|ايش|شنو|كم|ما هو|ماهو|عطني|اعطني|ابي|ابغى)\s+(?:معرفي|معرف حسابي|معرف المستخدم الخاص بي|معرفي في ري باي|ID حقي)$|^(?:معرفي|معرف حسابي|ID حقي|my (?:repay |user |account )?id|what(?:'s| is) my (?:repay |user |account )?id)$", RegexOptions.IgnoreCase);

    public static bool TryReply(ConversationState state, string input, DateTimeOffset now, out string reply)
    {
        reply = "";
        // Existing complete profiles should never be asked again.
        if (HasProfile(state)) return false;

        TransferConversation.DetectLanguage(state, input);
        var explicitName = ExplicitName.IsMatch(input);
        var candidate = ExplicitName.Replace(input.Trim(), "").Trim();
        if ((state.ProfileNameRequested || explicitName)
            && !IsIdentityQuestion(candidate)
            && !IsUserIdQuestion(candidate)
            && !NotName.IsMatch(candidate)
            && NameConversation.TryFullName(candidate, out var name))
        {
            state.Name = name;
            state.RegisteredAt ??= now;
            state.ProfileNameRequested = false;
            state.Welcomed = true;
            state.AwaitingNameChange = false;
            // Never reuse an old payment draft created before registration.
            state.Transfer = null;
            state.PendingReviewButton = null;
            state.Focus = null;
            state.Demo = null;
            var firstName = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            reply = state.Language == "en"
                ? $"Nice to meet you, {firstName} 👋 I’ve saved your name with your WhatsApp number in RePay. How can I help?"
                : $"يا هلا {firstName} 👋 حفظت اسمك مع رقم واتساب في ري باي، وش أقدر أساعدك فيه؟";
            return true;
        }

        var alreadyRequested = state.ProfileNameRequested;
        state.ProfileNameRequested = true;
        reply = state.Language == "en"
            ? (alreadyRequested
                ? "Please enter your first and last name so we can complete your RePay profile."
                : "Hi 👋 I’m your personal assistant from RePay. Before we start, what’s your first and last name? We’ll save it with your WhatsApp number in your RePay profile.")
            : (alreadyRequested
                ? "ممكن تكتب اسمك الثنائي، الاسم الأول واسم العائلة، عشان نكمل تسجيلك في ري باي؟"
                : "يا هلا 👋 أنا مساعدك الشخصي من ري باي. قبل نبدأ، وش اسمك الثنائي (الاسم الأول واسم العائلة)؟ بنحفظه مع رقم واتساب في ملفك في ري باي");
        return true;
    }

    // Account lookups use the same stored profile used by the OS user directory.
    // Do not send the full phone number or the name to the model to look it up.
    public static bool TryProfileLookup(ConversationState state, string phone, string input, out string reply)
    {
        reply = "";
        if (!HasProfile(state)) return false;
        var text = NameConversation.Normalize(input);
        var english = state.PreferredReplyLanguage == "en" || (state.PreferredReplyLanguage is null && Regex.IsMatch(text, @"[A-Za-z]") && !Regex.IsMatch(text, @"[ء-ي]"));
        if (IsUserIdQuestion(input))
        {
            reply = state.PublicId is { } id
                ? (english ? $"Your RePay ID: {id}" : $"معرّفك في ري باي: {id}")
                : (english ? "Your account ID is being prepared. Please ask again." : "جاري تجهيز معرّف حسابك، اسألني مرة ثانية.");
            return true;
        }
        if (IsIdentityQuestion(input))
        {
            reply = english ? $"Of course! You’re {state.Name}, registered with RePay 👋" : $"أكيد أعرفك، أنت {state.Name}، ومسجّل معنا في ري باي 👋";
            return true;
        }
        if (Regex.IsMatch(text, @"^(?:وش|ايش|كم|ما هو|ماهو)\s+(?:رقم جوالي|رقم هاتفي|رقم الواتساب المسجل|رقمي المسجل)$|^(?:what(?:'s| is) my (?:registered phone(?: number)?|phone number|mobile number))$", RegexOptions.IgnoreCase))
        {
            var masked = ConversationLifecycle.MaskPhone(phone);
            reply = english ? $"Your registered mobile is {masked}." : $"رقم جوالك المسجل: {masked}";
            return true;
        }
        return false;
    }

    // Personalize simple greetings locally. No name or phone has to be sent
    // to an external model, and a greeting remains a greeting even mid-task.
    public static bool TryGreeting(ConversationState state, string input, out string reply)
    {
        reply = "";
        if (!HasProfile(state)) return false;
        var text = NameConversation.Normalize(input).Trim();
        // Accept bare greetings only, not a greeting followed by a request.
        var greeting = Regex.Match(text,
            @"^(?<salutation>السلام عليكم(?: ورحمة الله(?: وبركاته)?)?|سلام عليكم|هلا(?: والله| وغلا| فيك)?|اهلا(?: وسهلا| فيك)?|مرحبا(?: فيك)?|صباح الخير|مساء الخير|صباح النور|مساء النور|hi|hello|hey|good morning|good afternoon|good evening|كيفك|شلونك|شخبارك|كيف حالك|وش اخبارك|how are you|how's it going)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!greeting.Success) return false;
        TransferConversation.DetectLanguage(state,input);
        var first = state.Name!.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries)[0];
        var english = state.PreferredReplyLanguage == "en" || (state.PreferredReplyLanguage is null && state.Language=="en");
        var smallTalk=Regex.IsMatch(text,@"^(?:كيفك|شلونك|شخبارك|كيف حالك|وش اخبارك|how are you|how's it going)$",RegexOptions.IgnoreCase);
        if (english)
            reply=smallTalk?$"I’m good, thanks {first}! How are you?":$"Hey {first} 👋 How can I help?";
        else if (smallTalk)
            reply=$"تمام الحمد لله يا {first}، أنت شخبارك؟";
        else if (text.StartsWith("السلام")||text.StartsWith("سلام عليكم"))
            reply=$"وعليكم السلام يا {first} 👋 وش تبي أساعدك فيه؟";
        else if (text.StartsWith("صباح"))
            reply=$"صباح النور يا {first} ☀️";
        else if (text.StartsWith("مساء"))
            reply=$"مساء النور يا {first} 👋";
        else
            reply=$"يا هلا {first} 👋 وش أقدر أساعدك فيه؟";
        return true;
    }

}
