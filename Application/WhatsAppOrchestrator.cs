using System.Text.Json;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

public sealed class WhatsAppOrchestrator(IOutboundMessageChannel whatsapp, AgentRouter agent, ConversationStore store, IUserProfileDirectory userProfiles, MediaConversation? media = null, ServiceTaskConversation? services = null)
{
    private static readonly TimeSpan MaxIncomingAge = TimeSpan.FromMinutes(5);

    public async Task HandleAsync(string rawPayload, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(rawPayload);
        await RecordReminderStatusesAsync(json.RootElement, ct);
        foreach (var incoming in ExtractTextMessages(json.RootElement))
        {
            var message=incoming;
            // Meta may redeliver old messages long after the user stopped chatting.
            // Acknowledge those webhooks without replying or changing conversation state.
            var receivedAt = DateTimeOffset.UtcNow;
            if (receivedAt - message.SentAt > MaxIncomingAge || message.SentAt - receivedAt > TimeSpan.FromMinutes(1)) continue;
            if (!Regex.IsMatch(message.Phone, @"^9665[0-9]{8}$"))
            {
                await whatsapp.SendTextAsync(message.Phone, Regex.IsMatch(message.Text, @"[\u0621-\u064A]") ? "خدمة ري باي متاحة حاليًا للأرقام السعودية فقط" : "RePay is currently available for Saudi mobile numbers only", ct);
                continue;
            }
            await using var session = await store.OpenSessionAsync(message.Phone, ct);
            var state = session.State;
            if (state.ProcessedMessages.Contains(message.Id)) continue;
            // Older releases automatically requested a full name from existing users.
            // Release that automatic prompt without cancelling an explicit rename request.
            if (state.Name is not null && state.AwaitingNameChange
                && state.Turns.LastOrDefault(t => t.Role == "assistant")?.Text
                    == "عشان نحدّث بياناتك، ممكن اسمك الثنائي؟ الاسم الأول واسم العائلة")
                state.AwaitingNameChange = false;
            string reply;
            var retry = state.PendingMessageId == message.Id && state.PendingReply is not null;
            if (!retry) { ConversationLifecycle.Expire(state, DateTimeOffset.UtcNow); state.PendingFollowUp = null; state.PendingReplyIndex = 0; state.PendingRegistrationReply = false; state.PendingVoiceReply=false; state.PendingImages=[]; state.PendingSources=[]; state.PendingSourceNumber=1;state.PendingSourceFollowUp=null;state.PendingReaction=null;state.PendingServiceReview=null; agent.ResetSources(); services?.ResetSources(); }
            // Start the native typing indicator before any model or search
            // work. Refresh while a slow request is in flight, stop before
            // the first actual reply. An indicator failure never blocks chat.
            using var typingLifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var typingTask=retry||!RegistrationConversation.HasProfile(state)||ConversationMemory.IsSensitive(message.Text)
                ?Task.CompletedTask:KeepTypingAsync(message.Id,typingLifetime.Token);
            try
            {
            string? mediaReply=null;
            if (!retry && message.Kind is ("audio" or "image"))
            {
                // An authenticated sender must finish registration before any
                // attachment is sent to the media-understanding provider.
                if(!RegistrationConversation.HasProfile(state))
                {
                    RegistrationConversation.TryReply(state,"",receivedAt,out mediaReply);
                    state.PendingRegistrationReply=true;
                }
                else if(media is null)
                {
                    mediaReply=state.Language=="en"?"Media is not available yet. Please send text.":"الوسائط غير متاحة الآن، أرسل طلبك نصيًا.";
                    state.PendingRegistrationReply=true;
                }
                else
                {
                    try
                    {
                        if(ConversationMemory.IsSensitive(message.Text))throw new InvalidOperationException("Sensitive attachment caption");
                        var interpreted=await media.InterpretAsync(message.Kind,message.MediaId!,message.Mime??"",message.Text,state.PreferredReplyLanguage,ct);
                        if(interpreted.Kind!=message.Kind)throw new InvalidOperationException("Invalid interpretation");
                        if(message.Kind=="audio")
                        {
                            if(string.IsNullOrWhiteSpace(interpreted.Transcript))throw new InvalidOperationException("Empty transcription");
                            message.Text=interpreted.Transcript;
                            // The usual sensitive-input, reminder, service and
                            // transfer review paths handle the transcription.
                        }
                        else
                        {
                            state.Transfer=null;state.PendingReviewButton=null;ServiceTaskMemory.Pause(state,receivedAt);
                            var description=ConversationMemory.Redact(interpreted.Description??"");
                            var options=StudioAgentClient.SafeSources(interpreted.Results);
                            state.PendingSources=options;state.LastReferences=options.Select(o=>o with {Image=null,Card=null}).ToList();state.PendingSourceFollowUp=StudioAgentClient.SafeFollowUp(interpreted.FollowUp);
                            message.Text=string.IsNullOrWhiteSpace(description)?"[image]":"Image / صورة: "+description;
                            state.PendingRegistrationReply=string.IsNullOrWhiteSpace(description);
                            mediaReply=StudioAgentClient.Format(new AgentChannelReply(interpreted.Reply??"ما قدرت أفهم الصورة، جرّب صورة أوضح.",options,null));
                            if(options.Count>0&&!state.PendingRegistrationReply)
                                ServiceTaskMemory.Set(state,"order",description,options,receivedAt);
                        }
                    }
                    catch when(!ct.IsCancellationRequested)
                    {
                        state.PendingRegistrationReply=true;
                        mediaReply=state.Language=="en"?"I couldn't process that photo or voice note. Please retry with a clear image or a shorter recording; don't share sensitive information.":"ما قدرت أعالج الصورة أو المقطع الصوتي. جرب صورة أوضح أو مقطع أقصر، ولا ترسل بيانات حساسة.";
                    }
                }
            }
            if (retry)
                reply = state.PendingReply!;
            else if(mediaReply is not null)
                reply=mediaReply;
            else if (ConversationMemory.IsForgetRequest(message.Text))
            {
                ConversationMemory.Forget(state);
                await store.ClearServiceReviewsAsync(message.Phone,ct);
                reply = Regex.IsMatch(message.Text, @"[ء-ي]") ? "تم، مسحت ذاكرة المحادثة وتفضيلاتك المحفوظة. بيانات حسابك وعملياتك منفصلة عنها" : "Done. I cleared your chat memory and preferences. Account and transaction records are separate";
            }
            else if (ConversationMemory.IsSensitive(message.Text))
                reply = Regex.IsMatch(message.Text, @"[ء-ي]") ? "لا تشارك معلوماتك الحساسة أو رمز التحقق في المحادثة. أدخلها مباشرة في الصفحة الآمنة المخصصة لها" : "Please never share sensitive information or verification codes in chat. Use the dedicated secure page";
            else if (RegistrationConversation.TryReply(state, message.Text, receivedAt, out var profileReply))
            {
                state.PendingRegistrationReply = true;
                reply = profileReply;
            }
            else if (RegistrationConversation.TryProfileLookup(state, message.Phone, message.Text, out var profileLookup))
            {
                state.PendingRegistrationReply = true; // Keep account lookups out of model memory.
                reply = profileLookup;
            }
            else if (RegistrationConversation.TryGreeting(state, message.Text, out var greetingReply))
            {
                state.PendingRegistrationReply = true; // Personalized greeting is local; never add the account name to model history.
                reply = greetingReply;
            }
            else if ((await ReminderConversation.TryReplyAsync(store,state,message.Phone,message.Id,message.Text,message.SentAt,receivedAt,ct)) is { } reminderReply)
            {
                state.PendingRegistrationReply = true; // Reminder text is purpose-limited, not retained as assistant memory.
                ServiceTaskMemory.Pause(state,receivedAt);
                state.Transfer = null;
                state.PendingReviewButton = null;
                reply = reminderReply;
            }
            else if (IsStandaloneVoiceRequest(message.Text)&&state.Turns.LastOrDefault(t=>t.Role=="assistant") is { } prior)
            {
                reply=prior.Text;state.PendingVoiceReply=media is not null;
            }
            else if (IsWaitlistQuestion(message.Text))
            {
                var waitlistNumber = await store.EnsureWaitlistNumberAsync(message.Phone, ct);
                reply = $"رقمك في قائمة الانتظار {ToArabicDigits(waitlistNumber)} 👋🏼";
            }
            else
            {
                ConversationMemory.Observe(state, message.Text);
                if(ServiceTaskMemory.IsSpecificResume(message.Text)) {state.Transfer=null;state.PendingReviewButton=null;}
                // Contacts and financial requests still use their dedicated review
                // flow, never selecting a commerce result from another task.
                if(message.Text.StartsWith("contact:")||TransferConversation.IsTransferRequest(message.Text)||TransferConversation.IsPhoneReply(message.Text))ServiceTaskMemory.Pause(state,receivedAt);
                var service=state.Transfer is null&&services is not null&&!TransferConversation.IsTransferRequest(message.Text)&&!TransferConversation.IsPhoneReply(message.Text)&&!NameConversation.IsRequest(message.Text)&&!message.Text.StartsWith("contact:")?await services.TryReplyAsync(state,message.Text,ct):null;
                reply=service??await TransferConversation.ReplyAsync(state,message.Text,agent,ct);
                if(service is not null&&services?.LastReview is { } reviewDraft&&state.Transfer is null)state.PendingServiceReview=reviewDraft;
                if(ServiceTaskMemory.IsSpecificCancel(message.Text))await store.ClearServiceReviewsAsync(message.Phone,ct);
                if(state.Transfer is null&&!state.PendingRegistrationReply)
                {
                    state.PendingSources=StudioAgentClient.SafeSources(service is not null?services!.LastSources:agent.LastSources);
                    state.PendingSourceFollowUp=service is not null?services!.LastFollowUp:agent.LastFollowUp;
                    state.LastReferences=StudioAgentClient.SafeSources(service is not null?services!.LastReferences:agent.LastReferences)
                        .Select(o=>o with {Image=null,Card=null}).ToList();
                    // Only suggest a reminder if the verified event can actually be scheduled.
                    if(service is null&&state.LastReferences.Count>0&&state.PendingSourceFollowUp is { } hint
                        && Regex.IsMatch(hint,@"(?:اذكرك|أذكّرك|أذكرك|remind|reminder)",RegexOptions.IgnoreCase))
                    {
                        if(ReminderConversation.TryOfferMatch(state,reply,hint,receivedAt,out var reminderQuestion))
                            state.PendingSourceFollowUp=reminderQuestion;
                        else state.PendingSourceFollowUp=null;
                    }
                    if(service is null&&agent.LastService is {Kind: "booking" or "order", Status: "options_ready" or "clarifying"} task)
                        ServiceTaskMemory.Set(state,task.Kind,message.Text,state.PendingSources,receivedAt);
                }
                if(media is not null&&state.Transfer is null&&!state.PendingRegistrationReply&&IsVoiceRequest(message.Text))state.PendingVoiceReply=true;
            }
            if(!retry&&state.Transfer is null&&!state.PendingRegistrationReply&&!ConversationMemory.IsSensitive(message.Text))
                state.PendingReaction=ContextReaction(message.Text,state.PendingSources.Count>0,reply);
            else if(!retry&&state.PendingRegistrationReply&&(reply.StartsWith("تم، بذكّرك الساعة")||reply.StartsWith("Done, I’ll remind you at")))state.PendingReaction="⏰";
            reply = ConversationLifecycle.Format(reply);
            if (state.PendingFollowUp is not null) state.PendingFollowUp = ConversationLifecycle.Format(state.PendingFollowUp);
            // Persist the generated reply and demo transition, so retries do not advance the example twice.
            if (state.MessageCount == 0 && state.LastMessageAt is null &&
                (state.FirstMessageAt is null || message.SentAt < state.FirstMessageAt))
                state.FirstMessageAt = message.SentAt;
            state.PendingMessageId = message.Id;
            state.PendingReply = reply;
            await session.SaveAsync(ct);
            typingLifetime.Cancel();
            await typingTask;
            if(state.PendingReaction is { } emoji)
            {
                state.PendingReaction=null;await session.SaveAsync(ct);
                try{await whatsapp.SendReactionAsync(message.Phone,message.Id,emoji,ct);}catch when(!ct.IsCancellationRequested){}
            }
            if (state.PendingReplyIndex == 0)
            {
                if (state.PendingReviewButton is { } reviewId)
                {
                    var draft = state.Transfer;
                    if (draft is null || draft.ReviewId != reviewId || draft.Amount is null
                        || draft.RecipientPhone is null || draft.ReviewExpiresAt is null || state.Name is null)
                        throw new InvalidOperationException("Transfer review is missing required summary data.");
                    // Never trust a typed contact name for the wallet summary. Display it
                    // only when the recipient has a registered RePay profile in the durable store.
                    var recipientProfile = await userProfiles.FindByMobileAsync(draft.RecipientPhone, ct);
                    var review = new TransferReview(
                        reviewId,
                        "pending",
                        "RePay",
                        new TransferReviewPerson(message.Phone, null, state.Name, message.Phone, state.UserId),
                        new TransferReviewPerson(draft.RecipientPhone, null, recipientProfile?.DisplayName, draft.RecipientPhone, recipientProfile?.UserId),
                        checked((int)(draft.Amount.Value * 100m)),
                        "SAR",
                        draft.Note);
                    await store.PublishTransferReviewAsync(review, draft.ReviewExpiresAt.Value, ct);
                    await whatsapp.SendReviewAsync(message.Phone, reply, reviewId, state.Language, ct);
                }
                else if(state.PendingServiceReview is { } chosenReview)
                {
                    if(chosenReview.Review.ExpiresAt<=DateTimeOffset.UtcNow)
                        await whatsapp.SendTextAsync(message.Phone,chosenReview.Review.Language=="en"?"This review expired. Ask me to check the option again.":"انتهت صلاحية المراجعة. اطلب مني أتحقق من الخيار مرة ثانية.",ct);
                    else
                    {
                        await store.PublishServiceReviewAsync(message.Phone,chosenReview,ct);
                        await whatsapp.SendServiceReviewAsync(message.Phone,reply,chosenReview.Token,chosenReview.Review.Language,ct);
                    }
                }
                else await whatsapp.SendTextAsync(message.Phone, reply, ct);
                state.PendingReplyIndex = 1;
                await session.SaveAsync(ct);
            }
            if (state.PendingFollowUp is not null && state.PendingReplyIndex == 1)
            {
                await whatsapp.SendTextAsync(message.Phone, state.PendingFollowUp, ct);
                state.PendingReplyIndex = 2;
                await session.SaveAsync(ct);
            }
            // Consume before sending optional cards/reactions to prevent webhook
            // retries from duplicating them. A known rejection falls back to a link.
            while(state.PendingSources is {Count:>0})
            {
                var option=state.PendingSources[0];var number=state.PendingSourceNumber++;
                if(number==1&&state.PendingSources.Count==1&&state.ServiceTask is null)number=0;
                state.PendingSources.RemoveAt(0);await session.SaveAsync(ct);
                if(state.Transfer is not null)continue;
                try{await whatsapp.SendSourceAsync(message.Phone,option,number,state.PreferredReplyLanguage??state.Language,ct);}
                catch when(!ct.IsCancellationRequested){try{await whatsapp.SendTextAsync(message.Phone,(number>0?$"{number}. ":"")+(option.Card?.Caption??(option.Title+"\n"+option.Url)),ct);}catch when(!ct.IsCancellationRequested){}}
            }
            var completedFollowUp=state.PendingSourceFollowUp;
            if(state.PendingSourceFollowUp is { } followUp)
            {
                state.PendingSourceFollowUp=null;await session.SaveAsync(ct);
                if(state.Transfer is null)try{await whatsapp.SendTextAsync(message.Phone,followUp,ct);}catch when(!ct.IsCancellationRequested){if(state.ReminderDraft is {Offer:true})state.ReminderDraft=null;}
            }
            if(state.PendingImages is {Count:>0})
            {
                while(state.PendingImages.Count>0)
                {
                    var option=state.PendingImages[0];
                    state.PendingImages.RemoveAt(0);
                    await session.SaveAsync(ct);
                    if(state.Transfer is not null||!StudioAgentClient.SafeImageUrl(option.Image))continue;
                    var caption=option.Title+"\n"+option.Url;
                    if(caption.Length>1024)continue;
                    try { await whatsapp.SendImageAsync(message.Phone,option.Image!,caption,ct); }
                    catch when(!ct.IsCancellationRequested) { /* Original written source and link were already sent. */ }
                }
            }
            if(state.PendingVoiceReply)
            {
                // Text is already delivered; at-most-once best-effort audio.
                state.PendingVoiceReply=false;
                await session.SaveAsync(ct);
                if(media is not null && state.Transfer is null && !ConversationMemory.IsSensitive(reply))
                {
                    try { await media.SendVoiceAsync(message.Phone,reply,state.PreferredReplyLanguage??state.Language,ct); }
                    catch when(!ct.IsCancellationRequested) { /* The text reply remains available. */ }
                }
            }
            var now = DateTimeOffset.UtcNow;
            if (state.LastMessageAt is null || now - state.LastMessageAt >= ConversationLifecycle.IdleTimeout) state.ConversationCount++;
            state.LastMessageAt = now;
            state.MessageCount++;
            state.PendingMessageId = null;
            state.PendingReply = null;
            state.PendingReviewButton = null;
            state.PendingServiceReview=null;
            // Keep ordinary chat context only; never put sensitive values or transfer
            // review links in the general assistant's durable memory.
            if (!state.PendingRegistrationReply && state.Transfer is null && !(retry && message.Kind!="text") && !message.Text.StartsWith("contact:") && !NameConversation.IsRequest(message.Text) && !ConversationMemory.IsForgetRequest(message.Text) && !ConversationMemory.IsSensitive(message.Text))
            {
                state.Turns.Add(new ChatTurn("user", ConversationMemory.Redact(message.Text)));
                var flightContext=state.ServiceTask?.Options.Where(o=>o.Card is {Kind:"flight"}).Select((o,i)=>$"{i+1}. {o.Title}").ToArray();
                state.Turns.Add(new ChatTurn("assistant", ConversationMemory.Redact(reply+(flightContext is {Length:>0}?"\n"+string.Join("\n",flightContext):"")+(completedFollowUp is null?"":"\n"+completedFollowUp))));
            }
            state.PendingFollowUp = null;
            state.PendingImages=[];state.PendingSources=[];state.PendingSourceNumber=1;state.PendingSourceFollowUp=null;state.PendingReaction=null;
            state.PendingReplyIndex = 0;
            state.PendingRegistrationReply = false;
            ConversationMemory.Sanitize(state);
            state.ProcessedMessages.Add(message.Id);
            state.ProcessedMessages = state.ProcessedMessages.TakeLast(100).ToList();
            await session.SaveAsync(ct);
            }
            finally
            {
                typingLifetime.Cancel();
                await typingTask;
            }
        }
    }

    private async Task KeepTypingAsync(string messageId,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            using var attempt=CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try { await whatsapp.ShowTypingAsync(messageId,attempt.Token); }
            catch when(!ct.IsCancellationRequested) { return; }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { return; }
            catch when(ct.IsCancellationRequested) { return; }
            try { await Task.Delay(TimeSpan.FromSeconds(20),ct); }
            catch(OperationCanceledException) { return; }
        }
    }

    public static bool IsWaitlistQuestion(string text)
    {
        var normalized = text.Trim()
            .Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي')
            .Replace("ـ", string.Empty);
        return Regex.IsMatch(normalized, @"(?:قائم[هة]\s*الانتظار|\bwaitlist\b|\bqueue\b)", RegexOptions.IgnoreCase)
            || Regex.IsMatch(normalized, @"^(?:(?:كم|وش|ايش|وين|ما هو|what is|where is|what's)\s+)?(?:رقمي|دوري|ترتيبي|مركزي|my (?:rank|position|number))(?:\s+(?:الحين|الان|اليوم|now|today))?[؟?!.]?\s*$", RegexOptions.IgnoreCase);
    }

    public static string? ContextReaction(string text,bool hasSources,string reply)
    {
        // Only obvious, benign context. Don't react to every message.
        if(ConversationMemory.IsSensitive(text)||TransferConversation.IsTransferRequest(text)||Regex.IsMatch(text,@"(?:مات|وفاة|توفى|حزين|مرض|مريض|death|died|sad|suicid|hurt|emergency|medical|حريق|حادث)",RegexOptions.IgnoreCase))return null;
        if(hasSources)return "🔎";
        if(Regex.IsMatch(text.Trim(),@"^(?:هلا|هلا والله|مرحبا|السلام عليكم|صباح الخير|مساء الخير|hi|hello|hey|good morning)[!؟? .]*$",RegexOptions.IgnoreCase))return "👋";
        if(Regex.IsMatch(text.Trim(),@"^(?:شكرا|شكرًا|تسلم|يعطيك العافية|مشكور|thanks|thank you)[!؟? .]*$",RegexOptions.IgnoreCase))return "🙌";
        if(Regex.IsMatch(text.Trim(),@"^(?:نجحت|تخرجت|انقبلت|I graduated|I got the job)[!؟? .]*$",RegexOptions.IgnoreCase))return "🎉";
        return null;
    }
    private static bool IsStandaloneVoiceRequest(string text)=>text.Length<=45&&Regex.IsMatch(text.Trim(),@"^(?:ممكن\s+)?(?:(?:رد|جاوب|ارسل|أرسل)\s*(?:علي|لي)?\s*(?:بالصوت|صوتي|صوت)|voice reply|reply in voice|send a voice note)[؟?!.]?$",RegexOptions.IgnoreCase);
    private static bool IsVoiceRequest(string text)=>Regex.IsMatch(text,@"(?:رد|جاوب|ارسل|أرسل)\s*(?:علي|لي)?\s*(?:بالصوت|صوتي|صوت)|(?:voice reply|reply (?:in|with) (?:a )?voice|send (?:a )?voice (?:note|reply))",RegexOptions.IgnoreCase);
    private static string ToArabicDigits(long number) =>
        number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Replace('0', '٠').Replace('1', '١').Replace('2', '٢').Replace('3', '٣').Replace('4', '٤')
            .Replace('5', '٥').Replace('6', '٦').Replace('7', '٧').Replace('8', '٨').Replace('9', '٩');

    private static string RedactPhone(string text) => Regex.Replace(text, @"[+＋]?[0-9٠-٩][0-9٠-٩ ()-]{7,}[0-9٠-٩]", "[رقم جوال]");

    private async Task RecordReminderStatusesAsync(JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("entry",out var entries) || entries.ValueKind!=JsonValueKind.Array) return;
        foreach(var entry in entries.EnumerateArray())
        foreach(var change in entry.GetProperty("changes").EnumerateArray())
        {
            var value=change.GetProperty("value");
            if(!value.TryGetProperty("metadata",out var metadata)||!metadata.TryGetProperty("phone_number_id",out var number)
               ||string.IsNullOrWhiteSpace(whatsapp.PhoneNumberId)||number.GetString()!=whatsapp.PhoneNumberId)continue;
            if(!value.TryGetProperty("statuses",out var statuses)||statuses.ValueKind!=JsonValueKind.Array)continue;
            foreach(var status in statuses.EnumerateArray())
                if(status.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.String&&
                   status.TryGetProperty("status",out var st)&&st.ValueKind==JsonValueKind.String)
                    await store.RecordReminderStatusAsync(id.GetString()!,st.GetString()!,ct);
        }
    }

    private IEnumerable<(string Id, string Phone, string Text, DateTimeOffset SentAt, string Kind, string? MediaId, string? Mime)> ExtractTextMessages(JsonElement root)
    {
        if (!root.TryGetProperty("entry", out var entries)) yield break;
        foreach (var entry in entries.EnumerateArray())
        foreach (var change in entry.GetProperty("changes").EnumerateArray())
        {
            var value = change.GetProperty("value");
            // One application may subscribe to several numbers. Never cross-reply
            // between the test sender and the configured business sender.
            if (!value.TryGetProperty("metadata", out var metadata)
                || !metadata.TryGetProperty("phone_number_id", out var businessPhone)
                || string.IsNullOrWhiteSpace(whatsapp.PhoneNumberId)
                || businessPhone.GetString() != whatsapp.PhoneNumberId) continue;
            if (!value.TryGetProperty("messages", out var messages)) continue;
            foreach (var message in messages.EnumerateArray())
            {
                if (!message.TryGetProperty("id", out var id) || !message.TryGetProperty("from", out var from)) continue;
                if (!message.TryGetProperty("timestamp", out var timestamp) || timestamp.ValueKind != JsonValueKind.String
                    || !long.TryParse(timestamp.GetString(), out var seconds) || seconds < 0 || seconds > 253402300799) continue;
                if (string.IsNullOrWhiteSpace(id.GetString()) || string.IsNullOrWhiteSpace(from.GetString())) continue;
                var sentAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                if (message.TryGetProperty("text", out var text) && text.TryGetProperty("body", out var body))
                    yield return (id.GetString()!, from.GetString()!, body.GetString()!, sentAt,"text",null,null);
                else if (message.TryGetProperty("interactive", out var interactive) && interactive.TryGetProperty("button_reply", out var button) && button.TryGetProperty("id", out var buttonId))
                    yield return (id.GetString()!, from.GetString()!, buttonId.GetString()!, sentAt,"text",null,null);
                else if(message.TryGetProperty("type",out var mediaType)&&mediaType.ValueKind==JsonValueKind.String&&mediaType.GetString() is ("image" or "audio"))
                {
                    var kind=mediaType.GetString()!;
                    if(message.TryGetProperty(kind,out var attachment)&&attachment.TryGetProperty("id",out var mediaId)&&mediaId.ValueKind==JsonValueKind.String)
                    {
                        var caption=attachment.TryGetProperty("caption",out var c)&&c.ValueKind==JsonValueKind.String?c.GetString()??"":"";
                        var mime=attachment.TryGetProperty("mime_type",out var m)&&m.ValueKind==JsonValueKind.String?m.GetString():"";
                        yield return (id.GetString()!,from.GetString()!,caption,sentAt,kind,mediaId.GetString(),mime);
                    }
                }
                else if (message.TryGetProperty("contacts", out var contacts) && contacts.GetArrayLength() > 0)
                {
                    if (contacts.GetArrayLength() != 1) { yield return (id.GetString()!, from.GetString()!, "multiple_contacts", sentAt,"text",null,null); continue; }
                    var contact = contacts[0];
                    var name = contact.TryGetProperty("name", out var n) && n.TryGetProperty("formatted_name", out var full) ? full.GetString() : "جهة اتصال";
                    var phone = contact.TryGetProperty("phones", out var phones) && phones.GetArrayLength() == 1 && phones[0].TryGetProperty("phone", out var number) ? number.GetString() : "";
                    yield return (id.GetString()!, from.GetString()!, $"contact:{name} {phone}".Trim(), sentAt,"text",null,null);
                }
            }
        }
    }
}

