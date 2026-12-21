namespace RePay.WhatsAppPoc.Services;

// This is deliberately separate from AI conversation memory. Today the
// temporary adapter reads the existing Tarout store; later the implementation
// will read the Google Cloud customer database without changing a workflow.
public sealed record RegisteredUserProfile(string DisplayName, string UserId, string? PublicId = null);

public interface IUserProfileDirectory
{
    Task<RegisteredUserProfile?> FindByMobileAsync(string mobile, CancellationToken ct);
}
