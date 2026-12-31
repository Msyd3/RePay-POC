using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using RePay.WhatsAppPoc.Services;

void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
if (args.Contains("--checkout-sandbox-only"))
{
    await WalletProductCheckoutChecks.RunSandboxRoutesAsync(Check);
    return;
}
CardBrandChecks.Run(Check);
await AnalyticsUserListChecks.RunAsync(Check);
// Exercise registration through real orchestrator/store code, with only Meta
// delivery and the model mocked. Use a disposable database and synthetic users.
var registrationDir = Path.Combine(Path.GetTempPath(), "repay-registration-checks-" + Guid.NewGuid());
var registrationOptions = Options.Create(new RePayOptions { DataDirectory = registrationDir, MetaAccessToken = "fake", MetaPhoneNumberId = "test", AnalyticsPassword = "test-only", AnalyticsAvatarKey = "legacy-avatar-key" });
var registrationEnv = new TestEnvironment { ContentRootPath = registrationDir };
var registrationStore = new ConversationStore(registrationOptions, registrationEnv);
await registrationStore.InitializeAsync();
var registrationTransport = new RecordingHandler();
var profileProvider = new TestProvider();
var registrationRouter = new AgentRouter([profileProvider], NullLogger<AgentRouter>.Instance);
var registrationApp = new WhatsAppOrchestrator(new MetaWhatsAppClient(new HttpClient(registrationTransport), registrationOptions), registrationRouter, registrationStore, registrationStore);
const string registrationPhone = "966500000055";
string RegistrationPayload(string id,string text,string phone=registrationPhone) => JsonSerializer.Serialize(new { entry = new[] { new { changes = new[] { new { value = new { metadata = new { phone_number_id = "test" }, messages = new[] { new { id, from = phone, timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), text = new { body = text } } } } } } } } });
async Task<string> RegistrationMessage(string id, string text, string phone=registrationPhone) {
    await registrationApp.HandleAsync(RegistrationPayload(id,text,phone), default);
    using var output = JsonDocument.Parse(registrationTransport.Bodies.Last());
    return output.RootElement.GetProperty("text").GetProperty("body").GetString()!;
}
Check((await RegistrationMessage("r1","السلام عليكم")).Contains("اسمك الثنائي"),"New WhatsApp number gets registration prompt before assistant");
Check((await RegistrationMessage("r2","ابي اشتري جوال")).Contains("اسمك الثنائي"),"Other requests cannot bypass registration");
Check((await RegistrationMessage("r3","محمد")).Contains("اسمك الثنائي"),"First name alone is insufficient");
Check((await RegistrationMessage("r4","Good morning")).Contains("first and last name"),"English greeting is not misclassified as a name");
string? pendingUserId=null;
await using (var pending = await registrationStore.OpenSessionAsync(registrationPhone, default)) {
    pendingUserId=pending.State.UserId;
    Check(Guid.TryParseExact(pending.State.UserId, "D", out _), "First authenticated contact has a durable opaque account ID");
    Check(pending.State.Name is null && pending.State.ProfileNameRequested && pending.State.Turns.Count == 0,"Incomplete registration is not model conversation history");
    pending.State.LastMessageAt = DateTimeOffset.UtcNow.AddHours(-1);
    await pending.SaveAsync(default);
}
Check((await RegistrationMessage("r-unknown-identity","انا مين؟")).Contains("اسمك الثنائي"),"Unregistered identity question must request a name, not register the question");
Check((await RegistrationMessage("r-unknown-identity-en","Who am I")).Contains("first and last name"),"English identity question cannot become a profile name");
Check((await RegistrationMessage("r-unknown-id","my user id")).Contains("first and last name"),"An ID question cannot become a profile name");
Check(profileProvider.ReplyCalls==0,"New sender never reaches the model during registration");
Check((await RegistrationMessage("r5","محمد السالم")).Contains("حفظت اسمك"),"Registration accepts two-part name after a pause");
Check((await registrationStore.FindByMobileAsync(registrationPhone, default))?.DisplayName == "محمد السالم","Name persisted under authenticated phone in existing user directory");
await using (var savedRegistration = await new ConversationStore(registrationOptions, registrationEnv).OpenSessionAsync(registrationPhone, default)) {
    Check(savedRegistration.State.UserId is not null && !JsonSerializer.Serialize(savedRegistration.State).Contains(savedRegistration.State.UserId),"Directory ID is not mutable conversation JSON");
    Check(savedRegistration.State.Name == "محمد السالم" && savedRegistration.State.RegisteredAt is not null && !savedRegistration.State.ProfileNameRequested && savedRegistration.State.Turns.Count==0,"Completed registration persists without leaking name into chat memory");
}
var registeredId = (await registrationStore.FindByMobileAsync(registrationPhone,default))!.UserId;
Check(Guid.TryParseExact(registeredId,"D",out _) && registeredId==pendingUserId && !registeredId.Contains(registrationPhone),"Registered user ID is an opaque UUID, not the mobile number");
var shortId=(await registrationStore.FindByMobileAsync(registrationPhone,default))!.PublicId!;
Check(System.Text.RegularExpressions.Regex.IsMatch(shortId,"^[0-9A-F]{10}$"),"Public ID is a distinct 10-character code");
Check((await RegistrationMessage("r-id","وش معرفي؟")).Contains(shortId),"User can retrieve only their own RePay ID");
Check((await RegistrationMessage("r-id-en","What is my user ID?")).Contains(shortId),"English profile ID retrieval works without model or search");
Check((await RegistrationMessage("r6","وش اسمي؟")).Contains("محمد السالم"),"Conversation reads name from the same account record");
foreach (var (id,question) in new[]{("r-who","انا مين"),("r-who2","من أنا؟"),("r-remember","تتذكرني؟"),("r-know","هل تعرفني؟"),("r-who-en","Who am I?"),("r-name-en","What’s my name?")})
    Check((await RegistrationMessage(id,question)).Contains("محمد السالم"),"Identity question resolves sender account: "+id);
Check((await RegistrationMessage("r-hello","هلا")).Contains("يا هلا محمد"),"Known user receives personalized greeting");
Check((await RegistrationMessage("r-how","شخبارك")).Contains("يا محمد"),"Known user receives personalized small talk");
Check(profileProvider.ReplyCalls==0,"Profile questions and personalized greetings never reach model or search");
await using (var profileMemory=await registrationStore.OpenSessionAsync(registrationPhone,default))
    Check(profileMemory.State.Turns.Count==0,"Local profile answers never copy names into model memory");
Check((await RegistrationMessage("r7","وش رقم جوالي؟")).Contains("XXXX"),"Conversation returns masked registered phone");
Check((await RegistrationMessage("r8","What is the capital of Japan?"))=="Question answered","Registered user can chat freely without another prompt");
Check(registrationTransport.Typing.Any(b=>b.Contains("\"message_id\":\"r8\"")&&b.Contains("\"status\":\"read\"")&&b.Contains("\"typing_indicator\":{\"type\":\"text\"}")),"Registered user receives native typing indicator tied to inbound message");
registrationTransport.FailTyping=true;
Check((await RegistrationMessage("typing-fails","What is the capital of France?"))=="Question answered","Typing failure never prevents the assistant reply");
registrationTransport.FailTyping=false;
// A real contact webhook must take priority over an earlier search, and the
// colloquial answer "خمس" must create a five-riyal review, never a web search.
var transferPhone = "966500000058";
await using (var profile = await registrationStore.OpenSessionAsync(transferPhone, default))
{
    profile.State.Name = "علي الاختبار";
    profile.State.Turns = [new("user", "متى مباراة الهلال الجايه"), new("assistant", "موعد مباراة الهلال اليوم")];
    await profile.SaveAsync(default);
}
var transferContact = new { id = "sports-then-contact", from = transferPhone, timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), type = "contacts", contacts = new[] { new { name = new { formatted_name = "Ahmed Test" }, phones = new[] { new { phone = "0500000059" } } } } };
var transferContactPayload = JsonSerializer.Serialize(new { entry = new[] { new { changes = new[] { new { value = new { metadata = new { phone_number_id = "test" }, messages = new[] { transferContact } } } } } } });
await registrationApp.HandleAsync(transferContactPayload, default);
Check(registrationTransport.Bodies.Last().Contains("text"), "Contact webhook asks for transfer amount after sports chat");
var amountStart = registrationTransport.Bodies.Count;
await registrationApp.HandleAsync(RegistrationPayload("sports-then-five", "خمس", transferPhone), default);
Check(registrationTransport.Bodies.Count == amountStart + 1 && registrationTransport.Bodies.Last().Contains("cta_url") && registrationTransport.Bodies.Last().Contains("5.00"), "Contact plus colloquial five sends one review CTA, no search cards or reaction");
await using (var transferSession = await registrationStore.OpenSessionAsync(transferPhone, default))
{
    Check(transferSession.State.Transfer is { Amount: 5, RequestedField: "review", RecipientPhone: "966500000059" } && transferSession.State.Transfer.ReviewId is not null, "Five-riyal review persists with original recipient");
    var transferReview = await registrationStore.GetTransferReviewAsync(transferSession.State.Transfer!.ReviewId!, default);
    Check(transferReview?.Sender.UserId == transferSession.State.UserId && transferReview?.Recipient.UserId is null, "Transfer summary links registered sender by ID without creating an account for unregistered recipient");
    var publicReview=await TransferReviewEndpoints.GetAsync(transferSession.State.Transfer!.ReviewId!,registrationStore,new Microsoft.AspNetCore.Http.DefaultHttpContext(), default);
    Check(publicReview is Microsoft.AspNetCore.Http.IValueHttpResult { Value: TransferReview publicData } && publicData.Sender.UserId is null && publicData.Recipient.UserId is null,"Public transfer review does not expose stable account IDs");
}
foreach(var amountText in new[] { "خمس", "خمسة", "خمس ريالات", "٥", "5 SAR", "five", "خمس بس" })
    Check(SendAmount.TryParseReply(amountText,out var parsed)&&parsed == 5, "Amount reply understood: " + amountText);
Check(!SendAmount.TryParseReply("خمس دقائق",out _) && !SendAmount.TryParseReply("خمسة منتجات",out _) && !SendAmount.TryParseReply("كم سعر خمس ريالات؟",out _), "Duration, quantity and questions are not transfer amount replies");
var slotState = new ConversationState { Name = "محمد السالم", Transfer = new TransferDraft { RecipientPhone = "966500000059", RequestedField = "amount" } };
var slotModel = new AgentRouter([new TestProvider()], NullLogger<AgentRouter>.Instance);
var slotReply = await TransferConversation.ReplyAsync(slotState,"خمس ولا عشر",slotModel,default);
Check(slotState.Transfer?.Amount is null && slotReply.Contains("بالضبط"),"Ambiguous amount asks for clarification without search or review");
slotReply = await TransferConversation.ReplyAsync(slotState,"صفر",slotModel,default);
Check(slotState.Transfer?.Amount is null && slotReply.Contains("1 ريال"),"Invalid written amount is rejected and the transfer stays active");
slotReply = await TransferConversation.ReplyAsync(slotState,"خمس",slotModel,default);
Check(slotState.Transfer?.Amount == 5 && slotState.PendingReviewButton is not null,"Valid reply after invalid one resumes original transfer");

// Media uses authenticated Meta download -> independent private RePay core.
var mediaOptions=Options.Create(new RePayOptions { MetaAccessToken="fake",MetaPhoneNumberId="test",AgentCoreBaseUrl="https://core.example",AgentChannelToken="test" });
var mediaHttp=new MediaTestHandler();
var metaMedia=new MetaMediaClient(new HttpClient(mediaHttp),mediaOptions);
var mediaCore=new AgentMediaClient(new HttpClient(mediaHttp),mediaOptions);
var mediaConversation=new MediaConversation(metaMedia,mediaCore);
Check(MetaMediaClient.SafeDownloadUrl("https://lookaside.fbsbx.com/whatsapp_business/attachments/x")&&!MetaMediaClient.SafeDownloadUrl("https://lookaside.fbsbx.com.evil.example/x"),"Media download host is strictly scoped");
var interpreted=await mediaConversation.InterpretAsync("image","123","image/png","دور لي مثله","ar",default);
Check(interpreted.Description=="حذاء أبيض"&&interpreted.Results?.Count==1,"Image reaches private agent core and returns grounded options");
var commerce=new ConversationState{ServiceTask=new ServiceTaskState("order","حذاء",interpreted.Results!,DateTimeOffset.UtcNow.AddMinutes(5))};
Check(ServiceTaskConversation.TrySelection(commerce,"الخيار ١",DateTimeOffset.UtcNow,out var selected)&&selected.Contains("https://shop.example/shoe")&&selected.Contains("ما تم حجز"),"Choosing a media or commerce option returns only provider handoff");
Check(!ServiceTaskConversation.TrySelection(commerce,"حجز مؤكد",DateTimeOffset.UtcNow,out _),"No implicit confirmation from free-text approval");
// A RePay-generated flight image is uploaded privately to Meta, not linked
// to an arbitrary source image. Selection must preserve the displayed number.
var samplePng="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jQXYAAAAASUVORK5CYII=";
var flightLink="https://www.google.com/travel/flights?hl=en";
var firstFlight=new SourceOption("Saudia · RUH–LHR · 1750 SAR",flightLink,Card:new("flight","1750 SAR | RUH 2027-01-05 03:10 → LHR 2027-01-05 07:30",samplePng));
var secondFlight=new SourceOption("Saudia · RUH–LHR · 1950 SAR",flightLink,Card:new("flight","1950 SAR | RUH 2027-01-05 08:00 → LHR 2027-01-05 12:20",samplePng));
var cards=StudioAgentClient.SafeSources([firstFlight,secondFlight]);
Check(cards.Count==2&&cards[0].Card?.Data==samplePng,"Trusted flight card retains validated PNG and structured caption");
Check(StudioAgentClient.SafeCard(new("flight","Fallback","not-a-png"))?.Data is null,"Malformed generated card falls back to readable text");
var flightTransport=new GeneratedCardHandler();
var flightChannel=new MetaWhatsAppClient(new HttpClient(flightTransport),registrationOptions);
await flightChannel.SendSourceAsync(registrationPhone,cards[0],1,"ar",default);
Check(flightTransport.Uploads==1&&flightTransport.Bodies.Count==1&&flightTransport.Bodies[0].Contains("\"id\":\"999\"")&&!flightTransport.Bodies[0].Contains("https://"),"Flight card sends private PNG media ID with no source link");
flightTransport.FailUpload=true;
await flightChannel.SendSourceAsync(registrationPhone,cards[1],2,"ar",default);
Check(flightTransport.Bodies.Last().Contains("\"type\":\"text\"")&&flightTransport.Bodies.Last().Contains("1950 SAR"),"Rejected image upload falls back to complete fare text");
var flightTask=new ConversationState{ServiceTask=new("booking","flight",cards.Select(StudioAgentClient.PersistedOption).ToList(),DateTimeOffset.UtcNow.AddMinutes(5))};
Check(flightTask.ServiceTask.Options.All(o=>o.Card?.Data is null)&&ServiceTaskConversation.TrySelection(flightTask,"الخيار ٢",DateTimeOffset.UtcNow,out var flightSelection)&&flightSelection.Contains("1950 SAR")&&!flightSelection.Contains("1750 SAR")&&flightSelection.Contains("ما تم حجز"),"Number selects correct flight even when both share a provider URL; no booking");
Check(ConversationMemory.Redact("Flight 2027-01-05 return 2027-01-10").Contains("2027-01-05")&&ConversationMemory.Redact("اتصل 0501234567").Contains("محجوب"),"Travel dates survive privacy filter but personal numbers remain redacted");
// Task shelf: an intentional pause is not deletion, and an explicit resume
// cannot revive stale fare approval or option indices.
var taskNow=DateTimeOffset.UtcNow;
var taskShelf=new ConversationState{Name="محمد الاختبار"};
ServiceTaskMemory.Set(taskShelf,"booking","رحلة إلى لندن",cards,taskNow);
ServiceTaskMemory.Set(taskShelf,"booking","يوم 7 يناير",cards,taskNow,true);
Check(taskShelf.ServiceTask?.Request=="رحلة إلى لندن"&&taskShelf.ServiceTask.Details!.Contains("يوم 7 يناير"),"Task clarifications retain original request");
ServiceTaskMemory.Pause(taskShelf,taskNow);
Check(taskShelf.ServiceTask is null&&taskShelf.PausedServiceTasks.Count==1&&!ServiceTaskConversation.TrySelection(taskShelf,"الخيار الثاني",taskNow,out _),"Topic switch suspends booking; old option cannot be selected");
ServiceTaskMemory.Set(taskShelf,"order","حذاء أبيض",interpreted.Results!,taskNow);
ServiceTaskMemory.Pause(taskShelf,taskNow);
Check(taskShelf.PausedServiceTasks.Count==2&&ServiceTaskMemory.TryControl(taskShelf,"مهامي",taskNow)!.Contains("حذاء أبيض"),"Independent service tasks remain available");
var resumed=ServiceTaskMemory.TryControl(taskShelf,"كمل الحجز",taskNow);
Check(resumed!.Contains("لندن")&&resumed.Contains("7 يناير")&&taskShelf.ServiceTask?.Options.Count==0&&!ServiceTaskConversation.TrySelection(taskShelf,"الخيار الثاني",taskNow,out _),"Explicit resume restores details but invalidates every old quote");
Check(taskShelf.PausedServiceTasks.Single().Kind=="order","Resuming booking does not cancel other task");
var reloadedTaskShelf=JsonSerializer.Deserialize<ConversationState>(JsonSerializer.Serialize(taskShelf))!;
Check(reloadedTaskShelf.ServiceTask?.Details?.Contains("يوم 7 يناير")==true&&reloadedTaskShelf.PausedServiceTasks.Count==1,"Task shelf survives persisted JSON restart");
ServiceTaskMemory.TryControl(reloadedTaskShelf,"كنسل الطلب",taskNow);
Check(reloadedTaskShelf.PausedServiceTasks.Count==0&&reloadedTaskShelf.ServiceTask is not null,"Specific cancellation affects only named service task");
ServiceTaskMemory.Pause(reloadedTaskShelf,taskNow);
ServiceTaskMemory.Sanitize(reloadedTaskShelf,taskNow.AddDays(8));
Check(reloadedTaskShelf.PausedServiceTasks.Count==0,"Task retention expires after seven days");
ServiceTaskMemory.Set(taskShelf,"order","رقم بطاقتي 4111111111111111",interpreted.Results!,taskNow);
Check(taskShelf.ServiceTask is null,"Sensitive task text is not persisted");
ConversationMemory.Forget(taskShelf);
Check(taskShelf.ServiceTask is null&&taskShelf.PausedServiceTasks.Count==0,"Forget clears active and paused service memory");
var relevantProfile=new ConversationState{Turns=[new("user","أنا أحب القهوة المختصة"),new("assistant","تمام") ]};
for(var i=0;i<5;i++){relevantProfile.Turns.Add(new("user","Other topic"));relevantProfile.Turns.Add(new("assistant","Old answer"));}
Check(ConversationMemory.Relevant(relevantProfile,"وش أفضل القهوة المختصة؟").SequenceEqual(new[]{"أنا أحب القهوة المختصة"})&&ConversationMemory.Relevant(relevantProfile,"متى مباراة الهلال؟").Count==0,"Older relevant user fact is recalled without unrelated assistant turns");
foreach(var conversion in new[]{"حول النص للانجليزي","حول 10 دولار الى ريال","حول الملف الى PDF"})
    Check(!TransferConversation.IsTransferRequest(conversion),"Non-financial conversion does not trigger transfer: "+conversion);
var taskFlow=new ServiceTaskConversation(new StudioAgentClient(new HttpClient(mediaHttp),mediaOptions));
var taskFlowState=new ConversationState{Name="محمد الاختبار"};
ServiceTaskMemory.Set(taskFlowState,"booking","رحلة من الرياض إلى لندن",cards,taskNow);
Check(await taskFlow.TryReplyAsync(taskFlowState,"وش أخبارك؟",default) is null&&taskFlowState.ServiceTask is null&&taskFlowState.PausedServiceTasks.Count==1,"Actual task router yields unrelated chat to general agent and saves booking");
Check((await taskFlow.TryReplyAsync(taskFlowState,"كمل الحجز",default))!.Contains("لندن"),"Actual task router resumes only explicit booking");
Check((await taskFlow.TryReplyAsync(taskFlowState,"الخيار الثاني",default))!.Contains("ما فيه خيارات"),"Actual task router refuses stale option after resume");
await using(var taskSession=await registrationStore.OpenSessionAsync("966500000081",default)){
    taskSession.State.Name="عميل الاختبار";
    ServiceTaskMemory.Set(taskSession.State,"booking","رحلة إلى دبي",cards,taskNow);
    ServiceTaskMemory.Pause(taskSession.State,taskNow);
    await taskSession.SaveAsync(default);
}
await using(var resumedSession=await new ConversationStore(registrationOptions,registrationEnv).OpenSessionAsync("966500000081",default))
    Check(resumedSession.State.PausedServiceTasks.Single().Request=="رحلة إلى دبي","Paused task survives database reopen under original account");
await using(var differentSession=await registrationStore.OpenSessionAsync("966500000082",default))
    Check(differentSession.State.PausedServiceTasks.Count==0&&differentSession.State.ServiceTask is null,"Task memory is isolated by authenticated user");
// Chosen service options produce a short-lived read-only review. The bearer
// capability contains no customer data and cannot approve or execute anything.
var reviewTaskNow=DateTimeOffset.UtcNow;
var serviceReviewState=new ConversationState{Name="محمد الاختبار"};
ServiceTaskMemory.Set(serviceReviewState,"booking","رحلة لندن",cards,reviewTaskNow);
var reviewReply=await taskFlow.TryReplyAsync(serviceReviewState,"الخيار الثاني",default);
var serviceDraft=taskFlow.LastReview!;
Check(serviceDraft is not null&&ServiceReviewDraft.ValidToken(serviceDraft.Token)&&serviceDraft.Review.Status=="review_only"&&!serviceDraft.Review.ExecutionAllowed&&reviewReply!.Contains("ما تم حجز"),"Service selection prepares read-only review, not a booking or payment");
Check(serviceDraft.Review.DisplayedFare=="1950 SAR"&&serviceDraft.Review.Details!.Contains("2027-01-05 08:00"),"Selected rather than sibling flight fare and itinerary preserved");
Check(!JsonSerializer.Serialize(serviceDraft.Review).Contains("محمد الاختبار")&&!JsonSerializer.Serialize(serviceDraft.Review).Contains(samplePng),"Public service snapshot has no customer identity or raw card image");
Check(ServiceReviewDraft.Prepare(serviceReviewState.ServiceTask!,new SourceOption("Unrelated","https://example.com/unrelated"),"ar",reviewTaskNow) is null,"Cannot create review from unselected result");
Check(ServiceReviewDraft.Prepare(serviceReviewState.ServiceTask! with {ExpiresAt=reviewTaskNow.AddSeconds(-1)},cards[1],"ar",reviewTaskNow) is null,"Expired offer cannot create a review");
const string reviewOwner="966500000083";
await registrationStore.PublishServiceReviewAsync(reviewOwner,serviceDraft,default);
await registrationStore.PublishServiceReviewAsync(reviewOwner,serviceDraft,default);
Check((await registrationStore.GetServiceReviewAsync(serviceDraft.Token,default))?.DisplayedFare=="1950 SAR","Persisted review is readable and publication retry is idempotent");
Check(await registrationStore.GetServiceReviewAsync("invalid",default) is null&&await registrationStore.GetServiceReviewAsync(new string('0',64),default) is null,"Malformed or guessed capability rejected");
try {await registrationStore.PublishServiceReviewAsync(reviewOwner,serviceDraft with {Review=serviceDraft.Review with {Title="Modified"}},default);throw new Exception("Modified review accepted");}
catch(InvalidOperationException){Console.WriteLine("PASS Immutable snapshot rejects modified publication");}
var nextServiceReview=ServiceReviewDraft.Prepare(serviceReviewState.ServiceTask!,cards[0],"ar",reviewTaskNow)!;
await registrationStore.PublishServiceReviewAsync(reviewOwner,nextServiceReview,default);
Check(await registrationStore.GetServiceReviewAsync(serviceDraft.Token,default) is null&&await registrationStore.GetServiceReviewAsync(nextServiceReview.Token,default) is not null,"New selection revokes previous service review");
var anotherOwnerReview=ServiceReviewDraft.Prepare(serviceReviewState.ServiceTask!,cards[1],"en",reviewTaskNow)!;
await registrationStore.PublishServiceReviewAsync("966500000084",anotherOwnerReview,default);
await registrationStore.ClearServiceReviewsAsync(reviewOwner,default);
Check(await registrationStore.GetServiceReviewAsync(nextServiceReview.Token,default) is null&&await registrationStore.GetServiceReviewAsync(anotherOwnerReview.Token,default) is not null,"Clear review only affects that account");
var productTask=new ServiceTaskState("order","حذاء",interpreted.Results!,reviewTaskNow.AddMinutes(30));
var productReview=ServiceReviewDraft.Prepare(productTask,productTask.Options[0],"ar",reviewTaskNow)!;
Check(productReview.Review.DisplayedFare is null&&!productReview.Review.ExecutionAllowed,"Product without confirmed fare never invents payable amount");
var selectionPhone="966500000085";
await using(var selectionSession=await registrationStore.OpenSessionAsync(selectionPhone,default)){
    selectionSession.State.Name="عميل الاختبار";
    ServiceTaskMemory.Set(selectionSession.State,"booking","رحلة لندن",cards,reviewTaskNow);
    await selectionSession.SaveAsync(default);
}
var selectionApp=new WhatsAppOrchestrator(new MetaWhatsAppClient(new HttpClient(registrationTransport),registrationOptions),registrationRouter,registrationStore,registrationStore,mediaConversation,taskFlow);
await selectionApp.HandleAsync(RegistrationPayload("service-review-selection","الخيار الثاني",selectionPhone),default);
using(var selectedMessage=JsonDocument.Parse(registrationTransport.Bodies.Last())){
    var parameters=selectedMessage.RootElement.GetProperty("interactive").GetProperty("action").GetProperty("parameters");
    var url=new Uri(parameters.GetProperty("url").GetString()!);
    var selectedReview=await registrationStore.GetServiceReviewAsync(url.Fragment.TrimStart('#'),default);
    Check(url.Host==new Uri(registrationOptions.Value.ServiceReviewBaseUrl).Host&&url.AbsolutePath=="/order-review"&&url.Query==""&&selectedReview?.DisplayedFare=="1950 SAR","Actual WhatsApp choice delivers one RePay review button with capability in fragment");
}
var mediaApp=new WhatsAppOrchestrator(new MetaWhatsAppClient(new HttpClient(registrationTransport),registrationOptions),registrationRouter,registrationStore,registrationStore,mediaConversation);
string MediaPayload(string id,string kind,string mime,string phone=registrationPhone)
{
    var message=new Dictionary<string,object> { ["id"]=id,["from"]=phone,["timestamp"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),["type"]=kind,[kind]=new {id="123",mime_type=mime} };
    return JsonSerializer.Serialize(new { entry=new[]{new { changes=new[]{new { value=new { metadata=new { phone_number_id="test" }, messages=new[]{message} } } } } } });
}
var photoStart=registrationTransport.Bodies.Count;
await mediaApp.HandleAsync(MediaPayload("media-image","image","image/png"),default);
Check(registrationTransport.Bodies.Count==photoStart+4,"Image reply sends reaction, concise written reply, card and follow-up");
using(var reaction=JsonDocument.Parse(registrationTransport.Bodies[photoStart]))
 Check(reaction.RootElement.GetProperty("reaction").GetProperty("message_id").GetString()=="media-image"&&reaction.RootElement.GetProperty("reaction").GetProperty("emoji").GetString()=="🔎","Search reaction is attached to the actual incoming message");
using(var photo=JsonDocument.Parse(registrationTransport.Bodies[photoStart+2]))
{
    var card=photo.RootElement.GetProperty("interactive");
    Check(card.GetProperty("header").GetProperty("image").GetProperty("link").GetString()=="https://cdn.example.com/shoe.jpg"&&card.GetProperty("action").GetProperty("parameters").GetProperty("url").GetString()=="https://shop.example/shoe"&&!card.GetProperty("body").GetProperty("text").GetString()!.Contains("https://"),"Photo card contains native source button without raw URL in caption");
}
Check(registrationTransport.Bodies.Last().Contains("text"),"Short follow-up comes after the photo card");
await mediaApp.HandleAsync(MediaPayload("media-image","image","image/png"),default);
Check(registrationTransport.Bodies.Count==photoStart+4,"Replayed image webhook does not duplicate cards or reactions");
var sourceRouter=new AgentRouter([new StudioAgentClient(new HttpClient(new ImageSearchTestHandler()),mediaOptions)],NullLogger<AgentRouter>.Instance);
var sourceApp=new WhatsAppOrchestrator(new MetaWhatsAppClient(new HttpClient(registrationTransport),registrationOptions),sourceRouter,registrationStore,registrationStore);
var sourceStart=registrationTransport.Bodies.Count;
await sourceApp.HandleAsync(RegistrationPayload("photo-search-1","Find a blue mug"),default);
Check(registrationTransport.Bodies.Count==sourceStart+5&&registrationTransport.Bodies[sourceStart+1].Contains("Source-backed results")&&!registrationTransport.Bodies[sourceStart+1].Contains("shop.example.com")&&registrationTransport.Bodies[sourceStart+2].Contains("cdn.example.com/mug.jpg")&&!registrationTransport.Bodies[sourceStart+3].Contains("127.0.0.1"),"Text search delivers concise reply and clickable cards, rejects private image");
registrationTransport.FailImage=true;
sourceStart=registrationTransport.Bodies.Count;
await sourceApp.HandleAsync(RegistrationPayload("photo-search-2","Find another blue mug"),default);
Check(registrationTransport.Bodies.Skip(sourceStart).Any(b=>b.Contains("shop.example.com/mug")&&b.Contains("\"type\":\"text\"")),"Rejected image header and image fall back to text with source link");
var fallbackCount=registrationTransport.Bodies.Count;
await sourceApp.HandleAsync(RegistrationPayload("photo-search-2","Find another blue mug"),default);
Check(registrationTransport.Bodies.Count==fallbackCount,"Image failure does not duplicate the text on replay");
registrationTransport.FailImage=false;
Check(WhatsAppOrchestrator.ContextReaction("السلام عليكم",false,"هلا")=="👋"&&WhatsAppOrchestrator.ContextReaction("شكرا",false,"عفوا")=="🙌"&&WhatsAppOrchestrator.ContextReaction("حول 50 ريال لمحمد",false,"ملخص") is null,"Reactions fit greeting and gratitude, never transfer approval");
mediaHttp.LastMime="audio/ogg";
await mediaApp.HandleAsync(MediaPayload("media-audio","audio","audio/ogg"),default);
using(var voiceText=JsonDocument.Parse(registrationTransport.Bodies.Last()))Check(voiceText.RootElement.GetProperty("text").GetProperty("body").GetString()=="Question answered","Transcribed audio follows the ordinary conversation path");
await mediaConversation.SendVoiceAsync(registrationPhone,"هلا","ar",default);
Check(mediaHttp.SentAudio,"Synthesized MP3 uploaded and sent using the media ID");
// Colloquial reminder requests and follow-up replies use the durable scheduler,
 // not the general model. Test with synthetic registered account, never live Meta.
var naturalReminderPhone="966500000060";
await using(var named=await registrationStore.OpenSessionAsync(naturalReminderPhone,default)){named.State.Name="علي التذكير";await named.SaveAsync(default);}
var naturalResponse=await RegistrationMessage("natural-reminder","ابيك تذكرني بعد دقيقتين اشرب موية",naturalReminderPhone);
Check(naturalResponse.Contains("بذكّرك")&&naturalResponse.Contains("اشرب موية"),"Saudi colloquial reminder reaches durable scheduler");
var incompleteResponse=await RegistrationMessage("reminder-body-first","ابغى تذكرني اراجع الاجتماع",naturalReminderPhone);
Check(incompleteResponse.Contains("متى"),"Reminder missing time asks a focused question");
var completeResponse=await RegistrationMessage("reminder-time-second","بعد خمس دقايق",naturalReminderPhone);
Check(completeResponse.Contains("بذكّرك")&&completeResponse.Contains("اراجع الاجتماع"),"Relative time follow-up preserves pending reminder body");
Check((await RegistrationMessage("reminder-time-first","ذكرني بعد دقيقتين",naturalReminderPhone)).Contains("وش تبي"),"Reminder missing body asks for action");
Check((await RegistrationMessage("reminder-body-second","اشرب موية",naturalReminderPhone)).Contains("بذكّرك"),"Action follow-up uses already requested time");
var offerState=new ConversationState{Name="علي التذكير"};
var offerNow=new DateTimeOffset(2026,12,17,15,0,0,TimeSpan.FromHours(3));
Check(ReminderConversation.TryOfferMatch(offerState,"الهلال يلعب ضد أبها الخميس 17 ديسمبر في المملكة أرينا. الساعة 7 مساءً بتوقيت الرياض.","تبي أذكّرك قبل المباراة؟",offerNow,out var offerQuestion)&&offerQuestion!.Contains("نص ساعة")&&offerState.ReminderDraft?.DueAt==offerNow.AddHours(3.5),"Verified match offers 30-minute reminder in Riyadh");
var sportsConfirmation=await ReminderConversation.TryReplyAsync(registrationStore,offerState,naturalReminderPhone,"synthetic-match-reminder","ايه",offerNow,offerNow,default);
Check(sportsConfirmation!.Contains("18:30")&&offerState.ReminderDraft is null,"Affirmative reply durably schedules confirmed match reminder at 18:30");
Check(!ReminderConversation.TryOfferMatch(offerState,"الهلال يلعب ضد أبها الخميس 17 ديسمبر. الساعة 7 مساءً.","تبي أذكّرك قبل المباراة؟",offerNow,out _),"Timezone-ambiguous match cannot create a reminder offer");
await registrationStore.CancelRemindersAsync(naturalReminderPhone,default);
// Exercise a real durable reminder through the authenticated conversation,
 // restart the store, advance a test clock by two minutes, and mock Meta only.
var reminderCreated=DateTimeOffset.UtcNow;
Check((await RegistrationMessage("reminder-1","ذكرني بعد دقيقتين اختبر التذكير")).Contains("بذكّرك"),"Reminder acknowledged only after persistence");
var reminderCount=registrationTransport.Bodies.Count;
var resumedStore=new ConversationStore(registrationOptions,registrationEnv);
var reminderChannel=new MetaWhatsAppClient(new HttpClient(registrationTransport),registrationOptions);
Check(!await ReminderDispatcher.DeliverOneDueAsync(resumedStore,reminderChannel,reminderCreated,default),"Reminder does not send before due time");
Check(await ReminderDispatcher.DeliverOneDueAsync(resumedStore,reminderChannel,reminderCreated.AddMinutes(2).AddSeconds(5),default),"Durable reminder dispatches after two minutes even with restarted store");
Check(registrationTransport.Bodies.Count==reminderCount+1 && JsonDocument.Parse(registrationTransport.Bodies.Last()).RootElement.GetProperty("text").GetProperty("body").GetString()!.Contains("اختبر التذكير"),"Scheduled message contains actual reminder");
Check(!await ReminderDispatcher.DeliverOneDueAsync(resumedStore,reminderChannel,reminderCreated.AddMinutes(3),default),"Reminder cannot be sent twice");
var receiptPayload=JsonSerializer.Serialize(new { entry=new[] { new { changes=new[] {new {value=new {metadata=new {phone_number_id="test"},statuses=new[] {new {id="wamid.synthetic",status="delivered"}}}}}}}});
await registrationApp.HandleAsync(receiptPayload,default);
var receipt=await resumedStore.ScheduleReminderAsync(registrationPhone,"reminder-1","اختبر التذكير",reminderCreated.AddMinutes(2),reminderCreated.AddHours(24),"ar",reminderCreated,default);
Check(receipt?.Status=="delivered" && receipt.Body=="","Authenticated delivery receipt recorded and reminder body removed");
Check((await RegistrationMessage("reminder-2","ذكرني بعد 25 ساعة اختبر التذكير")).Contains("تطبيق ري باي"),"Long-window reminders are app-only and not sent through WhatsApp");
Check((await RegistrationMessage("reminder-week","ذكرني بعد اسبوع اراجع الموعد")).Contains("تطبيق ري باي"),"Week-long reminder directs users to the future app reminder feature");
Check((await RegistrationMessage("reminder-3","ذكرني بعد دقيقتين اشرب موية")).Contains("بذكّرك"),"Second reminder scheduled");
Check((await RegistrationMessage("reminder-4","الغ كل تذكيراتي")).Contains("إلغاء 1"),"Explicit cancellation affects only pending reminders for this user");
Check(!await ReminderDispatcher.DeliverOneDueAsync(resumedStore,reminderChannel,reminderCreated.AddMinutes(4),default),"Cancelled reminder is not sent");
Check((await RegistrationMessage("r9","Hello","966500000056")).Contains("first and last name"),"English onboarding follows user language");
Check((await RegistrationMessage("r10","My name is John Smith","966500000056")).Contains("John"),"English name saved");
await using (var legacyProfile=await registrationStore.OpenSessionAsync("966500000057",default)) {
    legacyProfile.State.Name="خالد السالم"; await legacyProfile.SaveAsync(default);
}
Check((await RegistrationMessage("r11","Hello","966500000057")).Contains("خالد"),"Preexisting named users bypass registration and receive personalized greeting");
Check((await RegistrationMessage("r11-identity","انا مين","966500000057")).Contains("خالد السالم"),"Legacy profile answers using its own name, not previous sender");
await using (var invalidProfile=await registrationStore.OpenSessionAsync("966500000093",default)) {
    invalidProfile.State.Name="Who am I"; invalidProfile.State.Welcomed=true; await invalidProfile.SaveAsync(default);
}
Check((await RegistrationMessage("r-invalid-profile","السلام عليكم","966500000093")).Contains("اسمك الثنائي"),"Legacy invalid pseudo-name requires registration");
Check(await registrationStore.FindByMobileAsync("966500000093",default) is null,"Invalid legacy pseudo-name is not a registered identity");
Check((await RegistrationMessage("r-new-user","انا مين","966500000094")).Contains("اسمك الثنائي"),"Fresh sender cannot inherit another account name");
Check((await RegistrationMessage("r-identity-third-party","Who is John Smith?"))=="Question answered","Third-party question remains ordinary conversation");
using (var analytics=JsonDocument.Parse(JsonSerializer.Serialize(await registrationStore.AnalyticsAsync(default)))) {
    var accountRows=analytics.RootElement.GetProperty("userList").EnumerateArray().ToArray();
    var userIds=accountRows.Select(x=>x.GetProperty("userId").GetString()).ToArray();
    var publicIds=accountRows.Select(x=>x.GetProperty("publicId").GetString()).ToArray();
    Check(publicIds.All(id=>id!=null&&System.Text.RegularExpressions.Regex.IsMatch(id,"^[0-9A-F]{10}$"))&&publicIds.Distinct().Count()==accountRows.Length,"Every OS account has a distinct public short ID");
    Check(userIds.All(id=>Guid.TryParseExact(id,"D",out _)) && userIds.Distinct().Count()==accountRows.Length,"OS user rows all have distinct durable IDs including incomplete profiles");
    var registeredRows=analytics.RootElement.GetProperty("userList").EnumerateArray().Where(x=>x.GetProperty("name").GetString()=="محمد السالم").ToArray();
    var avatarKey=Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes("legacy-avatar-key"),System.Text.Encoding.UTF8.GetBytes("repay-avatar-phone:"+registrationPhone))).ToLowerInvariant();
    Check(registeredRows[0].GetProperty("phoneAvatarKey").GetString()==avatarKey,"Rotating analytics authentication does not change historical avatar lookup keys");
    Check(registeredRows.Length==1 && registeredRows[0].GetProperty("userId").GetString()==registeredId && registeredRows[0].GetProperty("mobile").GetString()==ConversationLifecycle.MaskPhone(registrationPhone) && registeredRows[0].GetProperty("registeredAt").ValueKind==JsonValueKind.String,"OS analytics exposes one registered row with name and masked phone");
}

// Exercise actual database migration against a pre-ID conversation, with no
// changes to its saved JSON, and repeat initialization to simulate deployment.
const string oldUserPhone="966500000097";
const string oldUserName="سارة السالم";
var legacyJson=JsonSerializer.Serialize(new ConversationState{Name=oldUserName,WaitlistNumber=777,MessageCount=4,Preferences=["coffee"]});
await using (var legacyDb = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(registrationDir,"repay.db")}"))
{
    await legacyDb.OpenAsync();
    await using var insert=legacyDb.CreateCommand();
    insert.CommandText="INSERT INTO repay_conversations(phone,state) VALUES ($phone,$state)";
    insert.Parameters.AddWithValue("$phone",oldUserPhone);
    insert.Parameters.AddWithValue("$state",legacyJson);
    await insert.ExecuteNonQueryAsync();
}
var identityRestart = new ConversationStore(registrationOptions,registrationEnv);
await identityRestart.InitializeAsync();
var oldId = (await identityRestart.FindByMobileAsync(oldUserPhone,default))!.UserId;
Check(Guid.TryParseExact(oldId,"D",out _) && oldId!=registeredId,"Preexisting user automatically backfilled with a unique ID");
await identityRestart.InitializeAsync();
Check((await identityRestart.FindByMobileAsync(oldUserPhone,default))?.UserId==oldId,"Repeated backfill does not change account identity");
await using (var existing=await identityRestart.OpenSessionAsync(oldUserPhone,default))
{
    Check(existing.State.Name==oldUserName&&existing.State.WaitlistNumber==777&&existing.State.MessageCount==4,"Backfill preserves existing profile and queue history");
    existing.State.Name="سارة العلي"; ConversationMemory.Forget(existing.State); await existing.SaveAsync(default);
}
Check((await identityRestart.FindByMobileAsync(oldUserPhone,default))?.UserId==oldId,"Rename and forgetting chat preserve immutable account ID");
Check((await identityRestart.FindByMobileAsync(registrationPhone,default))?.UserId==registeredId,"Existing new-release ID survives store restart and backfill");
// General chat survives the operational transfer idle timeout. Preferences are
// closed values, while private details never enter this memory.
var memory = new ConversationState { LastMessageAt=DateTimeOffset.UtcNow.AddHours(-2), Transfer=new TransferDraft { Amount=20 }, Turns=[new("user","أبي أزور الرياض"),new("assistant","وش تفضل؟")] };
ConversationMemory.Observe(memory,"أحب القهوة");
ConversationMemory.Observe(memory,"رد علي بالعربي");
Check(memory.Preferences.Contains("coffee") && memory.PreferredReplyLanguage=="ar","Explicit non-sensitive preference and reply language remembered");
Check(ConversationLifecycle.Expire(memory,DateTimeOffset.UtcNow)&&memory.Transfer is null&&memory.Turns.Count==2,"Payment expires after idle but regular conversation survives");
var privateInput="رقم هويتي 1234567890";
Check(ConversationMemory.IsSensitive(privateInput)&&!ConversationMemory.Redact(privateInput).Contains("1234567890"),"Identity data never enters memory");
Check(!ConversationMemory.Redact("رقم جوالي 0500000000").Contains("0500000000"),"Phone is redacted from chat history");
memory.Turns.Add(new("user","my password is MyPass123"));
ConversationMemory.Sanitize(memory);
Check(!JsonSerializer.Serialize(memory.Turns).Contains("MyPass123"),"Old sensitive chat turns sanitized");
var envelope=ContextConversation.Context(memory,"كمل");
Check(envelope.Contains("coffee")&&!envelope.Contains("MyPass123"),"Channel-independent context has safe preference IDs and filtered history");
memory.Preferences.Add("untrusted secret");
ConversationMemory.Sanitize(memory);
Check(!memory.Preferences.Contains("untrusted secret"),"Unknown preference values rejected");
ConversationMemory.Observe(memory,"بطلع من مطار الرياض");
Check(memory.PreferredDepartureAirport=="RUH","Explicit preferred airport saved");
ConversationMemory.Observe(memory,"ابي تذكرة الى لندن");
Check(memory.PreferredDepartureAirport=="RUH"&&memory.LastTravelDestination=="LON","Destination is separate from reusable departure preference");
ConversationMemory.Observe(memory,"بطلع من مطار جدة");
Check(memory.PreferredDepartureAirport=="JED"&&memory.LastTravelDestination=="LON","Explicit new origin updates preference without changing destination");
memory.LastReferences=[new("Official source","https://example.com/fixture"),new("Private","https://example.com/page?token=secret")];
ConversationMemory.Sanitize(memory);
Check(memory.LastReferences.Count==1,"Only safe public references stored for explicit follow-up");
var serialized=JsonSerializer.Serialize(memory);
var restored=JsonSerializer.Deserialize<ConversationState>(serialized)!;
Check(restored.Preferences.Contains("coffee") && restored.Turns.Count>0,"Preferences and context survive database serialization");
Check(restored.PreferredDepartureAirport=="JED"&&restored.LastTravelDestination=="LON"&&restored.LastReferences.Count==1,"Travel preference and references persist with the same user");
var otherUser=new ConversationState();
Check(otherUser.PreferredDepartureAirport is null&&otherUser.LastTravelDestination is null&&otherUser.LastReferences.Count==0,"Other accounts do not inherit travel preferences or references");
ConversationMemory.Forget(restored);
Check(restored.PreferredDepartureAirport is null&&restored.LastTravelDestination is null&&restored.LastReferences.Count==0,"Forget clears travel preferences and references");
Check(restored.Preferences.Count==0 && restored.Turns.Count==0 && restored.PreferredReplyLanguage is null,"Forget resets only assistant memory");
Check(WhatsAppOrchestrator.IsWaitlistQuestion("كم رقمي؟") && !WhatsAppOrchestrator.IsWaitlistQuestion("هل تقدر تشوف رقم بطاقتي؟") && !WhatsAppOrchestrator.IsWaitlistQuestion("كيف اضيف بطاقة؟"), "Waitlist answers only actual queue questions");
var pgUri = PostgresConnectionStrings.Parse("postgresql://test:p%40ss@localhost:5433/chat?sslmode=require");
Check(pgUri.Host == "localhost" && pgUri.Port == 5433 && pgUri.Username == "test"
    && pgUri.Password == "p@ss" && pgUri.Database == "chat" && pgUri.SslMode == Npgsql.SslMode.Require,
    "Hosted PostgreSQL URI is normalized");
var pgNative = PostgresConnectionStrings.Parse("Host=localhost;Database=chat;Username=test;Password=test");
Check(pgNative.Database == "chat", "Native PostgreSQL connection string remains supported");
var provider = new TestProvider();
var router = new AgentRouter([provider], NullLogger<AgentRouter>.Instance);
Task<string> Reply(ConversationState s, string text) => TransferConversation.ReplyAsync(s, text, router, default);
var s = new ConversationState();
var reply = await Reply(s, "حول لمحمد ٢٠ ريال");
Check(s.Transfer?.RecipientName == "محمد" && s.Transfer.Amount == 20 && reply.Contains("الثنائي"), "One Arabic request preserves recipient and amount, asks sender name first");
reply = await Reply(s, "٠٥٠٠٠٠٠٠٠٠");
Check(s.Transfer?.RecipientPhone == "966500000000" && reply.Contains("الثنائي"), "Arabic mobile normalized, sender name required before review");
reply = await Reply(s, "محمد السالم");
Check(s.Name == "محمد السالم" && s.PendingReviewButton is not null && reply.Contains("20.00"), "Sender full name completes review");
var oldButton = s.PendingReviewButton;
reply = await Reply(s, "غير اسمي إلى خالد العلي");
Check(s.Name == "خالد العلي" && s.Transfer?.Amount == 20 && s.PendingReviewButton != oldButton, "Rename preserves draft and invalidates old review");
reply = await Reply(s, "review:" + oldButton);
Check(reply.Contains("تغيّرت") && s.PendingReviewButton is null, "Old button cannot review changed details");
reply = await Reply(s, "كمل");
var currentButton = s.PendingReviewButton;
reply = await Reply(s, "review:" + currentButton);
Check(reply.Contains("لاحقًا") && s.Transfer is not null, "Review button explicitly waits for future page, no execution");
s.Transfer!.ReviewExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
Check((await Reply(s, "review:" + currentButton)).Contains("انتهى"), "Review expires after three minutes");
reply = await Reply(s, "غير المبلغ إلى ٣٠ ريال");
Check(s.Transfer?.Amount == 30 && s.PendingReviewButton is not null, "Amount edit produces fresh review");
reply = await Reply(s, "حول لعلي 50 ريال");
Check(s.Transfer?.RecipientName == "علي" && s.Transfer.RecipientPhone is null && s.Transfer.Amount == 50, "Different named recipient cannot inherit previous phone");
await Reply(s, "لا تحول");
Check(s.Transfer is null, "Negated transfer cancels");
var en = new ConversationState { Name = "John Smith" };
reply = await Reply(en, "send 20 SAR to Mohammed");
Check(en.Transfer?.RecipientName == "Mohammed" && en.Transfer.Amount == 20 && reply.Contains("mobile"), "English amount-first transfer");
reply = await Reply(en, "0500000000");
Check(en.Language == "en" && reply.Contains("Operation summary") && !reply.Contains("المبلغ"), "Numeric continuation retains English");
reply = await Reply(en, "change my name to Jane Doe");
Check(en.Name == "Jane Doe" && en.Transfer?.Amount == 20, "English account rename preserves transfer");
reply = await Reply(en, "ابي اشتري جوال");
Check(reply == "Question answered" && en.Language == "ar", "General requests reach the assistant in the current language");
var contact = new ConversationState { Name = "محمد السالم" };
reply = await Reply(contact, "contact:Ahmed Saleh +966 50 000 0000");
Check(contact.Transfer?.RecipientName == "Ahmed Saleh" && contact.Transfer.RecipientPhone == "966500000000" && contact.Language == "ar", "Contact card preserves names and mobile without changing chat language");
reply = await Reply(contact, "حوله ٢٠");
Check(contact.Transfer?.Amount == 20 && contact.Transfer.RecipientName == "Ahmed Saleh" && contact.PendingReviewButton is not null, "Shared contact followed by pronoun and amount");
provider.Action = "rename";
reply = await Reply(contact, "قصدي على اسمي");
Check(contact.AwaitingNameChange && contact.Transfer?.Amount == 20 && contact.Transfer.ReviewId is null, "Contextual account edit never asks amount");
await Reply(contact, "ناصر العلي");
Check(contact.Name == "ناصر العلي" && contact.PendingReviewButton is not null, "Contextual rename resumes retained draft");
provider.Action = "question";
var before = contact.Transfer!.Amount;
await Reply(contact, "كم رسوم التحويل؟");
Check(contact.Transfer.Amount == before, "Question cannot mutate transfer");
Check(!NameConversation.TryFullName("hello friend", out _) && !NameConversation.TryFullName("محمد", out _), "Greeting and first-only sender names rejected");
var noteState = new ConversationState { Name = "John Smith" };
await Reply(noteState, "transfer 20 SAR to Mohammed note: dinner");
Check(noteState.Transfer?.Note == "dinner" && noteState.Transfer.RecipientName == "Mohammed", "Optional note extracted without corrupting recipient");
var dir = Path.Combine(Path.GetTempPath(), "repay-checks-" + Guid.NewGuid());
var options = Options.Create(new RePayOptions { DataDirectory = dir, MetaAccessToken = "fake", MetaPhoneNumberId = "test" });
var env = new TestEnvironment { ContentRootPath = dir };
var handler = new RecordingHandler();
var store = new ConversationStore(options, env); await store.InitializeAsync();
var app = new WhatsAppOrchestrator(new MetaWhatsAppClient(new HttpClient(handler), options), router, store, store);
string Payload(string id, object body, DateTimeOffset? sentAt = null) => JsonSerializer.Serialize(new { entry = new[] { new { changes = new[] { new { value = new { metadata = new { phone_number_id = "test" }, messages = new[] { new { id, from = "966500000001", timestamp = (sentAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString(), text = body } } } } } } } });
await app.HandleAsync(Payload("a", new { body = "My name is John Smith" }), default);
await app.HandleAsync(Payload("b", new { body = "send Mohammed 20 SAR" }), default);
await app.HandleAsync(Payload("c", new { body = "0500000000" }), default);
using (var json = JsonDocument.Parse(handler.Bodies.Last()))
{
 var root = json.RootElement;
 Check(root.GetProperty("type").GetString() == "interactive" && root.GetProperty("interactive").GetProperty("action").GetProperty("parameters").GetProperty("display_text").GetString() == "Confirm operation", "Outbound Meta CTA has confirmation label");
}
var count = handler.Bodies.Count;
await app.HandleAsync(Payload("wrong-sender", new { body = "hello" }).Replace("\"phone_number_id\":\"test\"", "\"phone_number_id\":\"other-number\""), default);
Check(handler.Bodies.Count == count, "Other business/test number cannot trigger replies from configured sender");
await app.HandleAsync(Payload("c", new { body = "0500000000" }), default);
await app.HandleAsync(Payload("stale", new { body = "hello" }, DateTimeOffset.UtcNow.AddMinutes(-10)), default);
Check(handler.Bodies.Count == count, "Duplicate and stale webhooks never reply");
await using (var saved = await new ConversationStore(options, env).OpenSessionAsync("966500000001", default))
 Check(saved.State.Name == "John Smith" && saved.State.Transfer?.Amount == 20 && saved.State.Language == "en", "Name, transfer, language survive restart");
var cardPayload = JsonSerializer.Serialize(new { entry = new[] { new { changes = new[] { new { value = new { metadata = new { phone_number_id = "test" }, messages = new[] { new { id = "card", from = "966500000002", timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), contacts = new[] { new { name = new { formatted_name = "خالد" }, phones = new[] { new { phone = "0500000000" } } } } } } } } } } } });
await using (var registeredCard = await store.OpenSessionAsync("966500000002", default)) { registeredCard.State.Name = "خالد السالم"; await registeredCard.SaveAsync(default); }
await app.HandleAsync(cardPayload, default);
await using (var saved = await store.OpenSessionAsync("966500000002", default)) Check(saved.State.Transfer?.RecipientName == "خالد" && saved.State.Transfer.RecipientPhone == "966500000000", "Actual contact webhook creates recipient draft");
var failing = new ConversationState { Name = "John Smith" };
await using (var saved = await store.OpenSessionAsync("966500000003", default)) { saved.State.Name = failing.Name; await saved.SaveAsync(default); }
string retryPayload = Payload("retry", new { body = "send Mohammed 20 SAR 0500000000" }).Replace("966500000001", "966500000003");
handler.FailNext = true;
try { await app.HandleAsync(retryPayload, default); } catch (HttpRequestException) { }
await app.HandleAsync(retryPayload, default);
Check(handler.Bodies[^1] == handler.Bodies[^2], "Failed button send retries identical persisted payload");
var phoneFirst = new ConversationState { Name = "John Smith" };
await Reply(phoneFirst, "0500000000");
Check(phoneFirst.Transfer?.RecipientPhone == "966500000000", "Mobile-only message starts transfer draft");
await Reply(phoneFirst, "20");
phoneFirst.Transfer!.RecipientName = "محمد"; // Existing recipient is not a new name slot.
phoneFirst.Name = null;
phoneFirst.Transfer!.RequestedField = "sender";
await Reply(phoneFirst, "خالد");
Check(phoneFirst.Name is null && phoneFirst.Transfer?.RecipientName == "محمد", "First-only sender answer cannot overwrite recipient");
var reviewNode = System.Text.Json.Nodes.JsonNode.Parse(Payload("button", new { body = "unused" }))!;
var reviewMessage = reviewNode["entry"]![0]!["changes"]![0]!["value"]!["messages"]![0]!.AsObject();
reviewMessage.Remove("text");
reviewMessage["interactive"] = System.Text.Json.Nodes.JsonNode.Parse("""{"button_reply":{"id":"review:expired","title":"Review transfer"}}""");
var reviewPayload = reviewNode.ToJsonString();
await app.HandleAsync(reviewPayload, default);
Check(handler.Bodies.Last().Contains("expired"), "Actual interactive reply webhook reaches review validation");
var invalid = new ConversationState { Name = "John Smith" };
await Reply(invalid, "send Mohammed -20 SAR");
Check(invalid.Transfer is null, "Negative amount cannot become positive transfer");
await Reply(invalid, "send Mohammed 0 SAR");
Check(invalid.Transfer is null, "Zero amount rejected before creating review");
await Reply(invalid, "رقم جوال 0500000000");
Check(invalid.Transfer is { RecipientName: null } && invalid.Transfer.RecipientPhone == "966500000000", "Phone label cannot become recipient name");
var welcome = new ConversationState();
reply = await Reply(welcome, "مرحبا");
Check(reply == "Question answered", "Greeting reaches the assistant without forcing registration");
reply = await Reply(welcome, "اسمي محمد السالم");
Check(welcome.Name == "محمد السالم", "Explicit name is preserved");
reply = await Reply(welcome, "hello");
Check(reply == "Question answered" && welcome.Language == "en", "Greeting uses current language");
reply = await Reply(welcome, "وش هي ري باي؟");
Check(reply == "Question answered" && welcome.Language == "ar", "Arabic company questions reach the assistant");
reply = await Reply(welcome, "what is RePay?");
Check(reply == "Question answered" && welcome.Language == "en", "English company questions reach the assistant");
await Reply(welcome, "contact:محمد العلي ٠٥١٢٣٤٥٦٧٨");
await Reply(welcome, "الغاء");
reply = await Reply(welcome, "حول لمحمد ٢٠ ريال");
Check(welcome.Transfer?.RecipientPhone == "966512345678" && welcome.Transfer.Amount == 20 && reply.Contains("ملخص العملية"), "Name resolves a previously shared contact and Arabic amount");
Check(reply.Contains("\u20660512345678\u2069"), "Full mobile is isolated left to right with English digits");
await Reply(welcome, "الغاء");
await Reply(welcome, "محمد");
Check(welcome.Transfer?.RecipientPhone == "966512345678", "Standalone recipient name resolves shared contact");
await Reply(welcome, "الغاء");
await Reply(welcome, "contact:محمد الثاني 0500000001");
await Reply(welcome, "الغاء");
reply = await Reply(welcome, "حول لمحمد 20 ريال");
Check(welcome.Transfer?.RecipientPhone is null && reply.Contains("رقم جوال"), "Ambiguous contact names never select someone silently");
var bilingual = new ConversationState { Name = "John Smith" };
reply = await Reply(bilingual, "حول John Smith ٢٠ ريال");
Check(bilingual.Language == "ar" && reply.Contains("رقم"), "Arabic request with English name stays Arabic");
var fresh = new ConversationState { Name = "محمد السالم" };
await Reply(fresh, "contact:محمد العلي 0500000000");
await Reply(fresh, "20");
var previousReview = fresh.Transfer!.ReviewId;
reply = await Reply(fresh, "0500000000");
Check(fresh.Transfer is { Amount: null } && fresh.Transfer.RecipientName == "محمد العلي" && fresh.Transfer.ReviewId is null && reply.Contains("كم"), "Same phone starts new send without reusing old amount");
await Reply(fresh, "35");
reply = await Reply(fresh, "عدل المبلغ");
Check(fresh.Transfer is { Amount: null } && fresh.Transfer.RequestedField == "amount" && reply.Contains("كم") && !reply.Contains("تقصد"), "Arabic edit amount directly asks new amount without model");
await Reply(fresh, "50");
reply = await Reply(fresh, "change the amount");
Check(fresh.Transfer?.Amount is null && reply.Contains("How much") && !reply.Contains("Do you mean"), "English edit amount directly asks new amount");
await Reply(fresh, "60");
reply = await Reply(fresh, "حول لمحمد");
Check(fresh.Transfer?.Amount is null && reply.Contains("كم"), "Fresh named send never inherits completed amount");
await Reply(fresh, "حوله ٢٠");
Check(fresh.Transfer?.Amount == 20 && fresh.Transfer.RecipientPhone == "966500000000", "Pronoun while waiting for amount retains recipient");
reply = await Reply(fresh, "عدل المبلغ إلى ٧٠ ريال");
Check(fresh.Transfer?.Amount == 70 && fresh.PendingReviewButton is not null, "Explicit Arabic amount edit rebuilds summary");
var mobileOnly = new ConversationState { Name = "محمد السالم" };
reply = await Reply(mobileOnly, "٠٥١٢٣٤٥٦٧٨");
Check(mobileOnly.Transfer?.RequestedField == "amount" && reply.Contains("كم") && !reply.Contains("اسم"), "Mobile recipient skips optional recipient name");
reply = await Reply(mobileOnly, "عشرين ريال");
Check(mobileOnly.Transfer?.Amount == 20 && mobileOnly.PendingReviewButton is not null, "Arabic written amount completes mobile-only summary");
reply = await Reply(mobileOnly, "عدل المبلغ إلى واحد وعشرين ريال");
Check(mobileOnly.Transfer?.Amount == 21, "Compound Arabic written amount edits summary");
reply = await Reply(mobileOnly, "عدل المبلغ إلى عشرين ونص ريال");
Check(mobileOnly.Transfer?.Amount == 20.5m, "Written half amount understood");
reply = await Reply(mobileOnly, "عدل المبلغ إلى نص ريال");
Check(reply.Contains("1 ريال") && mobileOnly.Transfer?.Amount == 20.5m && mobileOnly.PendingReviewButton is null, "Below-one written amount rejected without changing existing amount");
reply = await Reply(mobileOnly, "عدل المبلغ إلى ٠٫٥ ريال");
Check(reply.Contains("1 ريال") && mobileOnly.PendingReviewButton is null, "Below-one Arabic numeric amount rejected");
reply = await Reply(mobileOnly, "عدل المبلغ إلى ريال واحد");
Check(mobileOnly.Transfer?.Amount == 1, "Minimum one riyal written amount accepted");
var writtenEnglish = new ConversationState { Name = "John Smith" };
reply = await Reply(writtenEnglish, "send 0512345678 twenty-one SAR");
Check(writtenEnglish.Transfer?.Amount == 21 && writtenEnglish.PendingReviewButton is not null, "English written amount and phone in one message");
reply = await Reply(writtenEnglish, "change amount to one hundred and twenty SAR");
Check(writtenEnglish.Transfer?.Amount == 120, "English compound hundred amount accepted");
var missingPhone = new ConversationState { Name = "محمد السالم" };
reply = await Reply(missingPhone, "٠٥١٢٣٤٥٦٧");
Check(reply.Contains("ناقص 1") && missingPhone.Transfer is null, "Nine-digit phone reports missing digit");
reply = await Reply(missingPhone, "051234567890");
Check(reply.Contains("10") && missingPhone.Transfer is null, "Too-long phone rejected");
reply = await Reply(missingPhone, "0512345678");
await Reply(missingPhone, "واحد");
Check(missingPhone.Transfer?.Amount == 1 && missingPhone.PendingReviewButton is not null, "Bare written amount accepted when requested");
var statsDir = Path.Combine(Path.GetTempPath(), "repay-stats-" + Guid.NewGuid());
var statsOptions = Options.Create(new RePayOptions { DataDirectory = statsDir });
var statsStore = new ConversationStore(statsOptions, new TestEnvironment { ContentRootPath = statsDir });
await statsStore.InitializeAsync();
await using (var session = await statsStore.OpenSessionAsync("966500000010", default))
{
 var state = session.State; state.Name = "محمد السالم"; state.ConversationCount = 3;
 await Reply(state, "send 0500000000 20 SAR");
 await Reply(state, "continue");
 Check(state.RecordedTransferAmounts == 1 && state.TransferAmountTotal == 20, "Repeated summary does not duplicate amount analytics");
 await Reply(state, "change amount to 30 SAR");
 Check(state.RecordedTransferAmounts == 1 && state.TransferAmountTotal == 30, "Editing amount replaces previous contribution");
 await Reply(state, "send 0500000000 50 SAR");
 Check(state.RecordedTransferAmounts == 2 && state.TransferAmountTotal == 80, "Fresh send adds distinct amount contribution");
 await Reply(state, "cancel");
 Check(state.TransferAmountTotal == 80, "Prepared amount history survives cancellation of active draft");
 await session.SaveAsync(default);
}
await using (var session = await statsStore.OpenSessionAsync("966500000011", default))
{
 session.State.Name = "علي السالم"; session.State.ConversationCount = 1; session.State.TransferExamples = 4;
 session.State.Transfer = new TransferDraft { RequestedField = "review", Amount = 40, RecipientPhone = "966500000000" };
 await session.SaveAsync(default);
}
using (var stats = JsonDocument.Parse(JsonSerializer.Serialize(await statsStore.AnalyticsAsync(default))))
{
 var root = stats.RootElement;
 Check(root.GetProperty("totalAmounts").GetDecimal() == 120 && root.GetProperty("averageAmounts").GetDecimal() == 40, "Analytics averages only recorded amounts, preserves available legacy summary");
 Check(root.GetProperty("averageOperations").GetDecimal() == 1.5m && root.GetProperty("conversations").GetInt64() == 4, "Average operations counts completed summaries per user");
 Check(root.GetProperty("transfers").GetInt64() == 3 && root.GetProperty("recordedAmounts").GetInt64() == 3, "Operations count completed recorded summaries only");
 var row = root.GetProperty("userList")[0];
 Check(row.TryGetProperty("operations", out _) && row.TryGetProperty("averageOperations", out _) && row.TryGetProperty("conversations", out _) && !row.GetProperty("mobile").GetString()!.Contains("500000010"), "Dashboard rows include requested counters and mask mobile");
}
await using (var session = await new ConversationStore(statsOptions, new TestEnvironment { ContentRootPath = statsDir }).OpenSessionAsync("966500000010", default))
 Check(session.State.TransferAmountTotal == 80 && session.State.RecordedTransferAmounts == 2, "Aggregate amount history survives restart without active draft");
var arabicIdentity = new ConversationState { Language = "ar", Name = "محمد السيد" };
await Reply(arabicIdentity, "حول عشرين ريال");
reply = await Reply(arabicIdentity, "Mohammed AlSayyed");
Check(arabicIdentity.Language == "ar" && reply.Contains("رقم جوال"), "English recipient name preserves Arabic conversation");
reply = await Reply(arabicIdentity, "0541009449");
Check(reply.Contains("ملخص العملية") && reply.EndsWith("راجع البيانات أو اطلب تعديلها") && !reply.Contains("Operation summary"), "Exact Arabic summary copy and footer");
await Reply(arabicIdentity, "عدل المبلغ");
reply = await Reply(arabicIdentity, "30 SAR");
Check(arabicIdentity.Language == "ar" && reply.Contains("ملخص العملية"), "Currency abbreviation cannot switch numeric reply language");
reply = await Reply(arabicIdentity, "هل الشركة مرخصة؟");
Check(reply == "Question answered" && arabicIdentity.Transfer?.Amount == 30, "Company question reaches assistant without mutating send");
using(var cta = JsonDocument.Parse(handler.Bodies.First(body=>body.Contains("cta_url"))))
 Check(System.Text.RegularExpressions.Regex.IsMatch(cta.RootElement.GetProperty("interactive").GetProperty("action").GetProperty("parameters").GetProperty("url").GetString() ?? "", @"^https://wallet\.repay\.sa/summary\?id=[a-f0-9]{32}$"), "CTA opens wallet summary using only an opaque review ID");
// Security regressions: identifiers cannot authenticate, blank tokens fail closed.
var verifyRequest = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
verifyRequest.QueryString = new Microsoft.AspNetCore.Http.QueryString("?hub.mode=subscribe&hub.verify_token=&hub.challenge=test");
Check(WebhookEndpoints.VerifyAsync(verifyRequest, Options.Create(new RePayOptions())) is Microsoft.AspNetCore.Http.HttpResults.StatusCodeHttpResult { StatusCode: 403 }, "Blank webhook verify token is rejected");
verifyRequest.QueryString = new Microsoft.AspNetCore.Http.QueryString("?hub.mode=subscribe&hub.verify_token=unit-secret&hub.challenge=test");
Check(WebhookEndpoints.VerifyAsync(verifyRequest, Options.Create(new RePayOptions { WhatsAppVerifyToken = "unit-secret" })) is Microsoft.AspNetCore.Http.HttpResults.ContentHttpResult, "Matching configured verify token accepts handshake");
var signatureMethod = typeof(WebhookEndpoints).GetMethod("IsValidSignature", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
var signatureBody = "{\"text\":\"مرحبا\"}";
var signature = "sha256=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes("unit-secret"), System.Text.Encoding.UTF8.GetBytes(signatureBody)));
bool Signed(string? header, string body) => (bool)signatureMethod.Invoke(null, new object?[] { header, body, "unit-secret" })!;
Check(Signed(signature, signatureBody) && !Signed(signature, signatureBody + " ") && !Signed(signature[7..], signatureBody) && !Signed(null, signatureBody), "Webhook HMAC rejects tampering, missing prefix and missing signature");
var authContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
authContext.Request.Headers.Authorization = "Bearer 0500000000";
Check(await AnalyticsEndpoints.GetAsync(authContext, Options.Create(new RePayOptions { AnalyticsPhone = "0500000000" }), store) is Microsoft.AspNetCore.Http.HttpResults.UnauthorizedHttpResult, "Phone alone cannot authenticate to dashboard");
authContext.Request.Headers.Authorization = "Bearer unit-dashboard-secret";
Check(await AnalyticsEndpoints.GetAsync(authContext, Options.Create(new RePayOptions { AnalyticsPassword = "unit-dashboard-secret" }), store) is not Microsoft.AspNetCore.Http.HttpResults.UnauthorizedHttpResult, "Configured dashboard password permits access");
// Provider failures must retain safe support diagnostics without leaking arbitrary text.
foreach (var sample in new[]
{
    ("{\"error\":{\"code\":1,\"is_transient\":true,\"fbtrace_id\":\"UnitTrace_123\",\"message\":\"secret-token customer-message\"}}", "trace UnitTrace_123", "transient true"),
    ("{\"error\":{\"code\":\"bad\",\"error_subcode\":{},\"fbtrace_id\":\"injected\\nsecret-token\"}}", "trace unknown", "code unknown"),
    ("{\"error\":[]}", "trace unknown", "code unknown"),
    ("[]", "trace unknown", "code unknown"),
    ("not-json secret-token", "trace unknown", "code unknown")
})
{
    using var failureHttp = new HttpClient(new MetaFailureHandler(sample.Item1));
    var failureClient = new MetaWhatsAppClient(failureHttp, Options.Create(new RePayOptions { MetaPhoneNumberId = "test", MetaAccessToken = "unit-token" }));
    try { await failureClient.SendTextAsync("966500000000", "private-message", default); throw new Exception("Expected Meta failure"); }
    catch (HttpRequestException ex)
    {
        Check(ex.StatusCode == HttpStatusCode.InternalServerError && ex.Message.Contains(sample.Item2) && ex.Message.Contains(sample.Item3), "Meta failure retains status and safe diagnostics");
        Check(!ex.Message.Contains("secret-token") && !ex.Message.Contains("customer-message") && !ex.Message.Contains("private-message"), "Meta diagnostics exclude untrusted response text");
    }
}


// Wallet auth store: isolated test identity and shared canonical user ID, no network.
await registrationStore.InitializeWalletAsync();
var browserA=ConversationStore.NewWalletToken();
var browserB=ConversationStore.NewWalletToken();
var walletChallenge=ConversationStore.NewWalletToken();
var walletSession=ConversationStore.NewWalletToken();
var walletNow=DateTimeOffset.UtcNow;
Check(await registrationStore.CreateWalletChallengeAsync(walletChallenge,registrationPhone,browserA,"123456",walletNow,default),"Wallet creates a short-lived account-bound challenge");
Check(!await registrationStore.CreateWalletChallengeAsync(ConversationStore.NewWalletToken(),registrationPhone,browserB,"543210",walletNow.AddSeconds(1),default),"OTP rate limits phone across browsers");
Check(!await registrationStore.VerifyWalletChallengeAsync(walletChallenge,browserB,"123456",walletSession,walletNow,default),"Copied OTP and challenge cannot be used by a different browser");
Check(await registrationStore.VerifyWalletChallengeAsync(walletChallenge,browserA,"123456",walletSession,walletNow,default),"OTP mints one authenticated wallet session");
Check(!await registrationStore.VerifyWalletChallengeAsync(walletChallenge,browserA,"123456",ConversationStore.NewWalletToken(),walletNow,default),"OTP cannot be replayed");
var walletOwner=await registrationStore.ReadWalletSessionAsync(walletSession,walletNow,default);
Check(walletOwner?.UserId==registeredId && walletOwner.Phone==registrationPhone,"Wallet resolves the same canonical account and WhatsApp phone");
Check(await registrationStore.ReadWalletSessionAsync(browserA,walletNow,default) is null,"Pre-auth cookie is not a session credential");
var walletProfile=await registrationStore.ReadWalletProfileAsync(walletOwner!,default);
Check(walletProfile?.UserId==registeredId && walletProfile.Phone==ConversationLifecycle.MaskPhone(registrationPhone),"Wallet profile exposes only its own masked phone");
Check(!await registrationStore.UpdateWalletProfileAsync(walletOwner!,"محمد",null,default),"Reject incomplete wallet profile names");
Check(!await registrationStore.UpdateWalletProfileAsync(walletOwner!,null,"https://external.example",default),"Avatar ID allowlist rejects external URLs");
Check(await registrationStore.UpdateWalletProfileAsync(walletOwner!,"محمد أحمد","remoji-01",default),"Persist wallet profile edits");
Check((await registrationStore.FindByMobileAsync(registrationPhone,default))?.DisplayName=="محمد أحمد","WhatsApp/OS read the same edited name");
Check((await registrationStore.ReadWalletProfileAsync(walletOwner!,default))?.Avatar?.Id=="remoji-01","Avatar is keyed by canonical user ID");
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow.AddMinutes(20),default) is not null,"Recent activity extends idle window");
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow.AddMinutes(40),default) is not null,"Idle activity remains renewable within absolute expiry");
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow.AddMinutes(71),default) is not null,"No idle logout before one month");
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow.AddDays(29),default) is not null,"Wallet session still valid after 29 days");
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow.AddDays(31),default) is null,"Wallet session expires after 30 days");
await registrationStore.DeleteWalletSessionAsync(walletSession,default);
Check(await registrationStore.ReadWalletSessionAsync(walletSession,walletNow,default) is null,"Logout revokes wallet session server-side");
var limitedChallenge=ConversationStore.NewWalletToken();
Check(await registrationStore.CreateWalletChallengeAsync(limitedChallenge,registrationPhone,browserA,"123456",walletNow.AddMinutes(1),default),"New code after cooldown");
Check(await registrationStore.VerifyWalletChallengeDetailedAsync(limitedChallenge,browserA,"000000",walletSession,walletNow.AddMinutes(1),default)=="invalid_code","Wrong code reason is invalid_code exactly");
for(var i=0;i<3;i++)Check(!await registrationStore.VerifyWalletChallengeAsync(limitedChallenge,browserA,"000000",walletSession,walletNow.AddMinutes(1),default),"Invalid code rejected");
Check(await registrationStore.VerifyWalletChallengeDetailedAsync(limitedChallenge,browserA,"000000",walletSession,walletNow.AddMinutes(1),default)=="too_many_attempts","Fifth wrong code reason is too_many_attempts exactly");
Check(await registrationStore.VerifyWalletChallengeDetailedAsync(limitedChallenge,browserA,"123456",walletSession,walletNow.AddMinutes(1),default)=="too_many_attempts","Attempt limit blocks correct code after guessing limit");
var expiredChallenge=ConversationStore.NewWalletToken();
Check(await registrationStore.CreateWalletChallengeAsync(expiredChallenge,registrationPhone,browserA,"654321",walletNow.AddMinutes(2),default),"Create replacement challenge");
Check(await registrationStore.VerifyWalletChallengeDetailedAsync(expiredChallenge,browserA,"654321",walletSession,walletNow.AddMinutes(8),default)=="expired","Expired OTP reason is expired exactly");
Check(await registrationStore.VerifyWalletChallengeDetailedAsync(ConversationStore.NewWalletToken(),browserA,"654321",walletSession,walletNow.AddMinutes(2),default)=="invalid_challenge","Unknown challenge reason is invalid_challenge exactly");

await WalletSecurityChecks.RunAsync(registrationStore,registeredId,registrationPhone,Check);

// Session touch throttle, concurrent same-email registration, and duplicate
// legacy contact-email migration. Direct SQLite reads/writes are synthetic
// test fixtures only.
{
    var sqlitePath=Path.Combine(registrationDir,"repay.db");
    async Task<string?> SqlScalar(string sql,params (string Name,string Value)[] parameters)
    {
        await using var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={sqlitePath}");
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();command.CommandText=sql;
        foreach(var parameter in parameters)command.Parameters.AddWithValue(parameter.Name,parameter.Value);
        return await command.ExecuteScalarAsync() as string;
    }
    async Task SqlExec(string sql,params (string Name,string Value)[] parameters)
    {
        await using var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={sqlitePath}");
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();command.CommandText=sql;
        foreach(var parameter in parameters)command.Parameters.AddWithValue(parameter.Name,parameter.Value);
        await command.ExecuteNonQueryAsync();
    }
    var touchPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
    var touchBase=DateTimeOffset.UtcNow.AddDays(90);
    var touchBrowser=ConversationStore.NewWalletToken();
    var touchSession=ConversationStore.NewWalletToken();
    var touchChallenge=ConversationStore.NewWalletToken();
    Check(await registrationStore.CreateWalletChallengeAsync(touchChallenge,touchPhone,touchBrowser,"123456",touchBase,default),"Touch-throttle challenge created");
    Check(await registrationStore.VerifyWalletChallengeAsync(touchChallenge,touchBrowser,"123456",touchSession,touchBase,default),"Touch-throttle session minted");
    var lastSeenSql="SELECT last_seen FROM repay_wallet_session_activity WHERE token_hash=@token";
    var initialSeen=await SqlScalar(lastSeenSql,("@token",ConversationStore.WalletHash(touchSession)));
    Check(await registrationStore.ReadWalletSessionAsync(touchSession,touchBase.AddMinutes(5),default) is not null,"Session valid inside touch interval");
    Check(await SqlScalar(lastSeenSql,("@token",ConversationStore.WalletHash(touchSession)))==initialSeen,"last_seen not rewritten inside touch interval");
    Check(await registrationStore.ReadWalletSessionAsync(touchSession,touchBase.AddMinutes(11),default) is not null,"Session valid after touch interval");
    var touchedSeen=await SqlScalar(lastSeenSql,("@token",ConversationStore.WalletHash(touchSession)));
    Check(touchedSeen is not null&&DateTimeOffset.Parse(touchedSeen)==touchBase.AddMinutes(11),"last_seen updated once touch interval passes");
    Check(WalletSecurity.SessionTouchInterval==TimeSpan.FromMinutes(10),"Session touch interval is ten minutes");

    async Task<(WalletPrincipal Owner,string Session)> PhoneAccount(string phone,DateTimeOffset at)
    {
        var browser=ConversationStore.NewWalletToken();
        var session=ConversationStore.NewWalletToken();
        var challenge=ConversationStore.NewWalletToken();
        Check(await registrationStore.CreateWalletChallengeAsync(challenge,phone,browser,"123456",at,default),"Race account challenge created");
        Check(await registrationStore.VerifyWalletChallengeAsync(challenge,browser,"123456",session,at,default),"Race account session minted");
        return ((await registrationStore.ReadWalletSessionAsync(session,at,default))!,session);
    }
    var raceAt=DateTimeOffset.UtcNow.AddDays(91);
    var raceA=await PhoneAccount("9665"+Random.Shared.Next(10000000,99999999).ToString(),raceAt);
    var raceB=await PhoneAccount("9665"+Random.Shared.Next(10000000,99999999).ToString(),raceAt);
    var raceEmail="race-"+Guid.NewGuid().ToString("N")+"@example.com";
    foreach(var race in new[]{raceA,raceB})
        await SqlExec("INSERT INTO repay_wallet_pending_registrations(token_hash,email,created_at) VALUES(@token,@email,@at)",
            ("@token",ConversationStore.WalletHash(race.Session)),("@email",raceEmail),("@at",raceAt.ToString("O")));
    var raceResults=await Task.WhenAll(
        registrationStore.CompleteWalletRegistrationDetailedAsync(raceA.Owner,raceA.Session,"سالم أحمد",raceEmail,"test-doc-v1",default),
        registrationStore.CompleteWalletRegistrationDetailedAsync(raceB.Owner,raceB.Session,"علي محمد",raceEmail,"test-doc-v1",default));
    Check(raceResults.Count(result=>result=="ok")==1&&raceResults.Count(result=>result=="already_registered")==1,"Concurrent same-email registration succeeds exactly once");
    var raceWinner=raceResults[0]=="ok"?raceA.Owner:raceB.Owner;
    Check((await registrationStore.FindWalletAccountByEmailAsync(raceEmail,default))?.UserId==raceWinner.UserId,"Verified email belongs to the registration winner");

    // Simulate a legitimate email-first account created before proof_kind
    // existed. It owns the original sentinel, not a selected legacy phone.
    var sentinelAddress="sentinel-"+Guid.NewGuid().ToString("N")+"@example.com";
    var sentinelAt=raceAt.AddDays(1);
    var sentinelBrowser=ConversationStore.NewWalletToken();var sentinelChallenge=ConversationStore.NewWalletToken();var sentinelSession=ConversationStore.NewWalletToken();
    Check(await registrationStore.CreateWalletChallengeAsync(sentinelChallenge,ConversationStore.EmailChallengeKey(sentinelAddress),sentinelBrowser,"123456",sentinelAt,default,limitPaidEmail:true),"Original email-sentinel account receives synthetic OTP");
    Check(await registrationStore.MarkWalletEmailAcceptedAsync(sentinelChallenge,sentinelBrowser,sentinelAddress,default),"Original sentinel accepted email OTP");
    Check(await registrationStore.VerifyWalletChallengeAsync(sentinelChallenge,sentinelBrowser,"123456",sentinelSession,sentinelAt,default,requireSmsAcceptance:true),"Legitimate original sentinel signs in");
    var sentinelOwner=(await registrationStore.ReadWalletSessionAsync(sentinelSession,sentinelAt,default))!;
    await SqlExec("UPDATE repay_wallet_verified_emails SET proof_kind=NULL WHERE user_id=@user",("@user",sentinelOwner.UserId));
    await SqlExec("UPDATE repay_wallet_sessions SET auth_channel=NULL WHERE token_hash=@token",("@token",ConversationStore.WalletHash(sentinelSession)));
    await registrationStore.InitializeWalletAsync();await registrationStore.InitializeWalletAsync();
    Check(await SqlScalar("SELECT proof_kind FROM repay_wallet_verified_emails WHERE user_id=@user",("@user",sentinelOwner.UserId))=="email_identity","Existing verified email identity sentinel establishes compatibility proof");
    Check((await registrationStore.ReadWalletSessionAsync(sentinelSession,sentinelAt.AddMinutes(1),default))?.UserId==sentinelOwner.UserId,"Legitimate original email-sentinel session is not quarantined");
    Check((await registrationStore.FindWalletAccountByEmailAsync(sentinelAddress,default))?.UserId==sentinelOwner.UserId,"Verified email-sentinel owner remains email-loginable after migration");
    var sentinelAgain=ConversationStore.NewWalletToken();var sentinelAgainId=ConversationStore.NewWalletToken();
    Check(await registrationStore.CreateWalletChallengeAsync(sentinelAgainId,ConversationStore.EmailChallengeKey(sentinelAddress),sentinelBrowser,"123456",sentinelAt.AddMinutes(2),default,limitPaidEmail:true),"Original sentinel can receive new OTP after migration");
    Check(await registrationStore.MarkWalletEmailAcceptedAsync(sentinelAgainId,sentinelBrowser,sentinelAddress,default),"New sentinel OTP accepted");
    Check(await registrationStore.VerifyWalletChallengeAsync(sentinelAgainId,sentinelBrowser,"123456",sentinelAgain,sentinelAt.AddMinutes(2),default,requireSmsAcceptance:true),"Existing sentinel email login still verifies");
    Check((await registrationStore.ReadWalletSessionAsync(sentinelAgain,sentinelAt.AddMinutes(2),default))?.UserId==sentinelOwner.UserId,"Existing email login retains the canonical identity");

    var duplicateEmail="dup-"+Guid.NewGuid().ToString("N")+"@example.com";
    var duplicateA=Guid.NewGuid().ToString("D");
    var duplicateB=Guid.NewGuid().ToString("D");
    await SqlExec("INSERT INTO repay_user_identities(user_id,phone,created_at) VALUES(@id,@phone,@at)",
        ("@id",duplicateA),("@phone","9665"+Random.Shared.Next(10000000,99999999).ToString()),("@at","2030-01-01T00:00:00.0000000+00:00"));
    await SqlExec("INSERT INTO repay_user_identities(user_id,phone,created_at) VALUES(@id,@phone,@at)",
        ("@id",duplicateB),("@phone","9665"+Random.Shared.Next(10000000,99999999).ToString()),("@at","2030-01-02T00:00:00.0000000+00:00"));
    await SqlExec("INSERT INTO repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@id,@email,@at,NULL)",
        ("@id",duplicateA),("@email",duplicateEmail.ToUpperInvariant()),("@at","2030-01-01T00:00:00.0000000+00:00"));
    await SqlExec("INSERT INTO repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@id,@email,@at,NULL)",
        ("@id",duplicateB),("@email",duplicateEmail),("@at","2030-01-02T00:00:00.0000000+00:00"));
    await registrationStore.InitializeWalletAsync();
    await using(var countConnection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={sqlitePath}"))
    {
        await countConnection.OpenAsync();
        await using var countCommand=countConnection.CreateCommand();
        countCommand.CommandText="SELECT COUNT(*) FROM repay_wallet_contact_emails WHERE lower(trim(email))=@email";
        countCommand.Parameters.AddWithValue("@email",duplicateEmail);
        Check(Convert.ToInt64(await countCommand.ExecuteScalarAsync())==2,"Duplicate contact emails are preserved, never deleted at startup");
    }
    Check(await registrationStore.FindWalletAccountByEmailAsync(duplicateEmail,default) is null,"Duplicate historical contacts do not create a login credential");
    Check(await registrationStore.WalletEmailReservedAsync(duplicateEmail,null,default),"Duplicate historical contacts reserve the email from new signups");
    // Also simulate a previously deployed unsafe backfill; a refreshed
    // timestamp is not evidence of independent verification.
    await SqlExec("INSERT INTO repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@id,@email,@at,NULL)",
        ("@id",duplicateA),("@email",duplicateEmail),("@at",raceAt.ToString("O")));
    await registrationStore.InitializeWalletAsync();await registrationStore.InitializeWalletAsync();
    Check(await registrationStore.FindWalletAccountByEmailAsync(duplicateEmail,default) is null,"Already auto-promoted historical credential is still untrusted after restarts");
    Check(await SqlScalar("SELECT email FROM repay_wallet_verified_emails WHERE user_id=@id",("@id",duplicateA))==duplicateEmail,"Quarantine preserves prior credential row without trusting it");
    var dupBrowser=ConversationStore.NewWalletToken();var dupChallenge=ConversationStore.NewWalletToken();var dupSession=ConversationStore.NewWalletToken();
    var recoverAt=raceAt.AddDays(2);
    Check(await registrationStore.CreateWalletChallengeAsync(dupChallenge,ConversationStore.EmailChallengeKey(duplicateEmail),dupBrowser,"123456",recoverAt,default,limitPaidEmail:true),"Fixture simulates an in-flight legacy email challenge");
    Check(await registrationStore.MarkWalletEmailAcceptedAsync(dupChallenge,dupBrowser,duplicateEmail,default),"Existing legacy challenge marked accepted");
    Check(await registrationStore.VerifyWalletChallengeDetailedAsync(dupChallenge,dupBrowser,"123456",dupSession,recoverAt,default,requireSmsAcceptance:true)=="email_reverification_required","Valid email OTP alone cannot select arbitrary duplicate historical account");
    Check(await registrationStore.ReadWalletSessionAsync(dupSession,recoverAt,default) is null,"Legacy email OTP minted no session");
    var legacyPhone="9665"+Random.Shared.Next(10000000,99999999).ToString();
    var legacy=await PhoneAccount(legacyPhone,recoverAt);
    var legacyAddress="legacy-"+Guid.NewGuid().ToString("N")+"@example.com";
    await SqlExec("INSERT INTO repay_wallet_contact_emails(user_id,email,created_at,email_normalized) VALUES(@id,@email,@at,@email)",
        ("@id",legacy.Owner.UserId),("@email",legacyAddress),("@at",recoverAt.ToString("O")));
    await SqlExec("INSERT INTO repay_wallet_verified_emails(user_id,email,verified_at,proof_kind) VALUES(@id,@email,@at,NULL)",
        ("@id",legacy.Owner.UserId),("@email",legacyAddress),("@at",recoverAt.AddMinutes(1).ToString("O")));
    await SqlExec("UPDATE repay_wallet_sessions SET auth_channel=NULL WHERE token_hash=@token",("@token",ConversationStore.WalletHash(legacy.Session)));
    await registrationStore.InitializeWalletAsync();
    Check(await registrationStore.ReadWalletSessionAsync(legacy.Session,recoverAt.AddMinutes(2),default) is null,"Only affected historical sessions lacking channel proof are rejected");
    var recovered=await PhoneAccount(legacyPhone,recoverAt.AddMinutes(2));
    Check(recovered.Owner.UserId==legacy.Owner.UserId,"Independent phone OTP keeps the canonical historical identity");
    Check((await registrationStore.ReadWalletProfileAsync(recovered.Owner,default)) is {EmailVerified:false},"Historical contact is displayed but not marked verified");
    var restoreEmailChallenge=ConversationStore.NewWalletToken();
    Check(await registrationStore.CreateWalletChallengeAsync(restoreEmailChallenge,ConversationStore.EmailChallengeKey(legacyAddress),recovered.Session,"123456",recoverAt.AddMinutes(3),default,limitPaidEmail:true),"Recovered phone session requests verification of email");
    Check(await registrationStore.MarkWalletEmailAcceptedAsync(restoreEmailChallenge,recovered.Session,legacyAddress,default),"Recovery email challenge accepted");
    Check(await registrationStore.VerifyWalletEmailChangeAsync(recovered.Owner,restoreEmailChallenge,recovered.Session,"123456",recoverAt.AddMinutes(3),default)=="ok","Independent phone OTP and new email OTP establish a credential");
    Check((await registrationStore.FindWalletAccountByEmailAsync(legacyAddress,default))?.UserId==legacy.Owner.UserId,"Recovered email resolves original canonical user");
    Check(await registrationStore.ReadWalletSessionAsync(legacy.Session,recoverAt.AddMinutes(4),default) is null,"Unsafe old session cannot revive after recovery");
    await registrationStore.InitializeWalletAsync();
    Check((await registrationStore.ReadWalletProfileAsync(recovered.Owner,default)) is {EmailVerified:true},"Explicitly reverified credential survives restart");
    foreach(var duplicateId in new[]{duplicateA,duplicateB})
    {
        await SqlExec("DELETE FROM repay_wallet_email_recovery WHERE user_id=@id",("@id",duplicateId));
        await SqlExec("DELETE FROM repay_wallet_verified_emails WHERE user_id=@id",("@id",duplicateId));
        await SqlExec("DELETE FROM repay_wallet_contact_emails WHERE user_id=@id",("@id",duplicateId));
        await SqlExec("DELETE FROM repay_wallet_linked_phones WHERE user_id=@id",("@id",duplicateId));
        await SqlExec("DELETE FROM repay_user_identities WHERE user_id=@id",("@id",duplicateId));
    }
    await registrationStore.InitializeWalletAsync();
}
await WalletDeletionChecks.RunAsync(registrationStore,Check);
if (Environment.GetEnvironmentVariable("REPAY_CHECKOUT_SANDBOX") == "1")
    await WalletProductCheckoutChecks.RunSandboxRoutesAsync(Check);
var pgEnvironment=Environment.GetEnvironmentVariable("REPAY_TEST_POSTGRES");
if(!string.IsNullOrWhiteSpace(pgEnvironment))
{
    // CI uses a disposable PostgreSQL service and synthetic users only.
    var pgStore=new ConversationStore(Options.Create(new RePayOptions{DatabaseConnectionString=pgEnvironment}),registrationEnv);
    await pgStore.InitializeAsync();await pgStore.InitializeWalletAsync();await pgStore.InitializeWalletAsync();
    const string pgPhone="966500000076";
    await using(var account=await pgStore.OpenSessionAsync(pgPhone,default))
    {account.State.Name="محمد السالم";await account.SaveAsync(default);}
    var pgUser=await pgStore.FindByMobileAsync(pgPhone,default);
    Check(pgUser is not null,"PostgreSQL synthetic account persisted in canonical user directory");
    Check(pgUser?.PublicId is {Length:10},"PostgreSQL stores short public ID");
    await pgStore.InitializeAsync();
    Check((await pgStore.FindByMobileAsync(pgPhone,default))?.PublicId==pgUser?.PublicId,"Public ID survives repeat migration");
    await WalletSplitHttpChecks.RunAsync(pgStore,pgEnvironment,pgPhone,Check);
    await WalletCardVaultChecks.RunAsync(pgStore,pgEnvironment,Check);
    await WalletProductCheckoutChecks.RunAsync(pgStore,pgEnvironment,Check);
    await WalletOAuthChecks.RunAsync(pgStore,pgEnvironment,Check);
    await WalletSecurityChecks.RunAsync(pgStore,pgUser!.UserId,pgPhone,Check);
    await WalletDeletionChecks.RunAsync(pgStore,Check);
    Console.WriteLine("PASS PostgreSQL wallet security and atomic approval checks");
}
Console.WriteLine("All conversation, analytics and wallet identity checks passed");

sealed class TestProvider : IAgentProvider
{
 public int ReplyCalls; public string Action = "clarify"; public string Name => "Test"; public bool IsConfigured => true;
 public Task<string> InterpretAsync(string text, CancellationToken ct) => Task.FromResult(JsonSerializer.Serialize(new { action = Action, value = (string?)null }));
 public Task<string> ReplyAsync(string text, CancellationToken ct) { ReplyCalls++; return Task.FromResult("Question answered"); }
}
sealed class RecordingHandler : HttpMessageHandler
{
 public List<string> Bodies = []; public List<string> Typing = []; public bool FailNext; public bool FailImage; public bool FailTyping;
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
 {
   var declaredLength = request.Content!.Headers.ContentLength;
   var body = await request.Content.ReadAsStringAsync(ct);
   if (declaredLength is null || declaredLength != System.Text.Encoding.UTF8.GetByteCount(body))
       throw new Exception("Meta payload must have a known UTF-8 Content-Length before sending");
   if(body.Contains("\"typing_indicator\"")) { Typing.Add(body); return new(FailTyping?HttpStatusCode.ServiceUnavailable:HttpStatusCode.OK){Content=new StringContent("{\"success\":true}")}; }
   Bodies.Add(body); if (FailImage && body.Contains("\"type\":\"image\"")) return new(HttpStatusCode.ServiceUnavailable); if (FailNext) { FailNext = false; return new(HttpStatusCode.ServiceUnavailable); } return new(HttpStatusCode.OK) { Content = new StringContent("{\"messages\":[{\"id\":\"wamid.synthetic\"}]}") }; }
}
sealed class TestEnvironment : IHostEnvironment
{
 public string EnvironmentName { get; set; } = "Testing"; public string ApplicationName { get; set; } = "Tests";
 public string ContentRootPath { get; set; } = ""; public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

sealed class MetaFailureHandler(string body) : HttpMessageHandler
{
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
     Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(body) });
}


sealed class MediaTestHandler : HttpMessageHandler
{
    public bool SentAudio {get;private set;}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(request.Headers.Authorization?.Scheme!="Bearer")throw new Exception("Unauthenticated media request");
        var path=request.RequestUri!.AbsolutePath;
        HttpResponseMessage Json(object body)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(body),System.Text.Encoding.UTF8,"application/json")};
        if(request.Method==HttpMethod.Get&&request.RequestUri.Host=="graph.facebook.com")
            return Json(new {url="https://lookaside.fbsbx.com/test",mime_type=LastMime,file_size=20});
        if(request.Method==HttpMethod.Get&&request.RequestUri.Host=="lookaside.fbsbx.com")
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(new byte[20])};
        if(path.EndsWith("/interpret"))
        {
            using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return json.RootElement.GetProperty("kind").GetString()=="image"
                ? Json(new { kind="image",description="حذاء أبيض",reply="حذاء رياضي",followUp="أي خيار تبي أجهز لك تفاصيله؟",results=new[]{new {title="حذاء",url="https://shop.example/shoe",image="https://cdn.example.com/shoe.jpg"}} })
                : Json(new {kind="audio",transcript="What is the capital of Japan?"});
        }
        if(path.EndsWith("/speak"))return Json(new {mime="audio/mpeg",data=Convert.ToBase64String(new byte[20])});
        if(path.EndsWith("/media"))return Json(new {id="456"});
        if(path.EndsWith("/messages")){SentAudio=true;return Json(new {messages=new[]{new {id="sent"}}});}
        throw new Exception("Unexpected media request");
    }
    public string LastMime {get;set;}="image/png";
}


sealed class ImageSearchTestHandler : HttpMessageHandler
{
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
 {
    var response=new {reply="Source-backed results",followUp="Which option should I help you prepare?",results=new[]{
      new {title="Blue mug",url="https://shop.example.com/mug",image="https://cdn.example.com/mug.jpg"},
      new {title="Other mug",url="https://shop.example.com/other",image="https://127.0.0.1/private.jpg"}
    }};
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(response),System.Text.Encoding.UTF8,"application/json")});
 }
}

sealed class GeneratedCardHandler : HttpMessageHandler
{
    public int Uploads;public bool FailUpload;public List<string> Bodies=[];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(request.RequestUri!.AbsolutePath.EndsWith("/media"))
        {
            Uploads++;
            if(request.Content is not MultipartFormDataContent form||!form.Any(x=>x.Headers.ContentType?.MediaType=="image/png"))throw new Exception("Missing PNG multipart upload");
            return new(FailUpload?HttpStatusCode.ServiceUnavailable:HttpStatusCode.OK){Content=new StringContent("{\"id\":\"999\"}")};
        }
        Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
        return new(HttpStatusCode.OK){Content=new StringContent("{\"messages\":[{\"id\":\"wamid.card\"}]}")};
    }
}
