using System.Text.Json;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

public sealed partial class ConversationStore
{
    public async Task PublishServiceReviewAsync(string owner,ServiceReviewDraft draft,CancellationToken ct)
    {
        if(!Regex.IsMatch(owner,@"^9665[0-9]{8}$")||!ServiceReviewDraft.ValidToken(draft.Token)||draft.Review.ExpiresAt<=DateTimeOffset.UtcNow||
           !StudioAgentClient.SafeSourceUrl(draft.Review.ProviderUrl)||draft.Review.Kind is not ("booking" or "order"))
            throw new InvalidOperationException("Invalid service review.");
        var hash=ServiceReviewDraft.TokenHash(draft.Token);
        var serialized=JsonSerializer.Serialize(draft.Review);
        await using var db=CreateConnection();
        await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_service_reviews WHERE expires_at <= @now";
        Add(cmd,"now",DateTimeOffset.UtcNow.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
        // The capability identifies an immutable snapshot. Retrying the same
        // inbound message never extends its expiry or modifies its contents.
        cmd.Parameters.Clear();
        cmd.CommandText=$"INSERT INTO {SchemaPrefix}repay_service_reviews(token_hash,owner,payload,expires_at) VALUES (@hash,@owner,@payload,@expires) ON CONFLICT(token_hash) DO NOTHING";
        Add(cmd,"hash",hash);Add(cmd,"owner",owner);Add(cmd,"payload",serialized);Add(cmd,"expires",draft.Review.ExpiresAt.ToUniversalTime().ToString("O"));
        if(await cmd.ExecuteNonQueryAsync(ct)==0)
        {
            cmd.Parameters.Clear();
            cmd.CommandText=$"SELECT payload FROM {SchemaPrefix}repay_service_reviews WHERE token_hash=@hash AND owner=@owner";
            Add(cmd,"hash",hash);Add(cmd,"owner",owner);
            if(await cmd.ExecuteScalarAsync(ct) is not string existing||existing!=serialized)throw new InvalidOperationException("Review snapshot mismatch.");
            await tx.CommitAsync(ct);
            return;
        }
        // Only the most recent selected option has a valid public review link.
        cmd.Parameters.Clear();
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_service_reviews WHERE owner=@owner AND token_hash<>@hash";
        Add(cmd,"owner",owner);Add(cmd,"hash",hash);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
    public async Task<ServiceReview?> GetServiceReviewAsync(string? token,CancellationToken ct)
    {
        if(!ServiceReviewDraft.ValidToken(token))return null;
        await using var db=CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"SELECT payload FROM {SchemaPrefix}repay_service_reviews WHERE token_hash=@hash";
        Add(cmd,"hash",ServiceReviewDraft.TokenHash(token!));
        if(await cmd.ExecuteScalarAsync(ct) is not string payload)return null;
        var review=JsonSerializer.Deserialize<ServiceReview>(payload);
        return review is not null&&review.ExpiresAt>DateTimeOffset.UtcNow&&StudioAgentClient.SafeSourceUrl(review.ProviderUrl)?review:null;
    }
    public async Task ClearServiceReviewsAsync(string owner,CancellationToken ct)
    {
        await using var db=CreateConnection();
        await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand();
        cmd.CommandText=$"DELETE FROM {SchemaPrefix}repay_service_reviews WHERE owner=@owner";
        Add(cmd,"owner",owner);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
