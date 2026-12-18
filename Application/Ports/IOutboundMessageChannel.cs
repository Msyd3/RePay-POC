namespace RePay.WhatsAppPoc.Services;

// Application code depends on this port, never on Meta's HTTP implementation.
public interface IOutboundMessageChannel
{
    string PhoneNumberId { get; }
    Task SendSourceAsync(string to,SourceOption option,int number,string language,CancellationToken ct);
    Task ShowTypingAsync(string messageId,CancellationToken ct);
    Task SendReactionAsync(string to,string messageId,string emoji,CancellationToken ct);
    Task SendImageAsync(string to,string imageUrl,string caption,CancellationToken ct);
    Task SendTextAsync(string to, string text, CancellationToken ct);
    Task<string?> SendReminderAsync(string to, string text, CancellationToken ct);
    Task SendServiceReviewAsync(string to,string text,string token,string language,CancellationToken ct);
    Task SendReviewAsync(string to, string text, string reviewId, string language, CancellationToken ct);
}
