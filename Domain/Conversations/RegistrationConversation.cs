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

    public static bool TryReply(ConversationState state, string input, DateTimeOffset now, out string reply)
    {
        reply = "";
        // Existing complete profiles should never be asked again.
        if (NameConversation.TryFullName(state.Name ?? "", out _)) return false;

        TransferConversation.DetectLanguage(state, input);
        var explicitName = ExplicitName.IsMatch(input);
        var candidate = ExplicitName.Replace(input.Trim(), "").Trim();
        if ((state.ProfileNameRequested || explicitName)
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
        if (string.IsNullOrWhiteSpace(state.Name)) return false;
        var text = NameConversation.Normalize(input);
        var english = Regex.IsMatch(text, @"[A-Za-z]") && !Regex.IsMatch(text, @"[ء-ي]");
        if (Regex.IsMatch(text, @"^(?:وش|ايش|ما هو|ماهو|تعرف|تذكر)\s+اسمي$|^(?:what(?:'s| is) my name|do you (?:know|remember) my name)$", RegexOptions.IgnoreCase))
        {
            reply = english ? $"Your saved name is {state.Name}." : $"اسمك المسجل في ري باي: {state.Name}";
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
}
