using System.Text.Json;
using System.Text.RegularExpressions;
namespace RePay.WhatsAppPoc.Services;
public static class ContextConversation
{
    public static Task<string> ReplyAsync(ConversationState state, string input, AgentRouter agent, CancellationToken ct) => TransferConversation.ReplyAsync(state, input, agent, ct);
    public static string Context(ConversationState state, string input) => JsonSerializer.Serialize(new
    {
        name = state.Name,
        conversationState = new { language = state.Language, focus = state.Focus, awaitingName = state.AwaitingNameChange,
            task = state.Transfer is null ? null : new { kind = "transfer", recipient = state.Transfer.RecipientName,
                hasPhone = state.Transfer.RecipientPhone is not null, amount = state.Transfer.Amount, requestedField = state.Transfer.RequestedField } },
        preferences = state.Preferences,
        preferredDepartureAirport = state.PreferredDepartureAirport,
        lastTravelDestination = state.LastTravelDestination,
        lastReferences = state.LastReferences.Select(o=>new { title=o.Title,url=o.Url,domain=o.Domain }),
        preferredLanguage = state.PreferredReplyLanguage,
        activeServiceTask = state.ServiceTask is { } task ? new { kind=task.Kind, request=task.Request, details=task.Details??[], requiresFreshOptions=true } : null,
        recalledMemory = ConversationMemory.Relevant(state,input),
        recentConversation = state.Turns.TakeLast(ConversationMemory.MaxTurns).Select(t => new ChatTurn(t.Role, ConversationMemory.Redact(t.Text))),
        currentMessage = ConversationMemory.Redact(input)
    });
}
