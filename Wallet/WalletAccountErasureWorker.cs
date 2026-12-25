namespace RePay.WhatsAppPoc.Services;

// No default implementation: whole-account readiness means all linked chat,
// OS, provider/vault, review/webhook payloads, backup/restore and financial
// retention paths have been inventoried, and live ingress honours the
// deletion marker. A future connector must explicitly register this service.
// A positive result is an assertion of completed erasure (not acceptance of
// a vendor request); retries MUST be idempotent on requestId.
public interface IWalletAccountErasureCoordinator
{
    bool IsReady { get; }
    Task<bool> EraseAssociatedDataAsync(string userId,string requestId,CancellationToken ct);
}

public sealed class WalletAccountErasureWorker(IServiceProvider services,ConversationStore store,ILogger<WalletAccountErasureWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        while(await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope=services.CreateScope();
                var coordinator=scope.ServiceProvider.GetService<IWalletAccountErasureCoordinator>();
                if(coordinator is not {IsReady:true})continue; // no pending processing in the current deployment
                var claim=await store.ClaimWalletErasureAsync(DateTimeOffset.UtcNow,stoppingToken);
                if(claim is null)continue;
                // Deadline/lease are durable. A crash or timeout leaves the
                // request pending for retry after lease expiry, never success.
                if(await coordinator.EraseAssociatedDataAsync(claim.UserId,claim.RequestId,stoppingToken))
                    await store.CompleteWalletErasureAsync(claim,DateTimeOffset.UtcNow,stoppingToken);
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception)
            {
                // Do not log user IDs, personal data, or provider exceptions.
                logger.LogWarning("Account erasure remains pending; retry after durable lease expiry.");
            }
        }
    }
}
