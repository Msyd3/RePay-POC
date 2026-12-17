namespace RePay.WhatsAppPoc.Services;

public static class ReminderDispatcher
{
    public static async Task<bool> DeliverOneDueAsync(ConversationStore store,IOutboundMessageChannel channel,DateTimeOffset now,CancellationToken ct,ILogger? logger=null)
    {
        var item=await store.ClaimDueReminderAsync(now,ct);
        if(item is null)return false;
        string? providerId=null;
        bool rejected=false;
        try
        {
            var text=item.Language=="en"?$"⏰ Your reminder: {item.Body}":$"⏰ تذكيرك: {item.Body}";
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(20));
            providerId=await channel.SendReminderAsync(item.Phone,text,timeout.Token);
        }
        catch(HttpRequestException ex) when(ex.StatusCode is not null)
        {
            rejected=true;logger?.LogWarning("Reminder rejected by provider (HTTP {Status})",(int)ex.StatusCode.Value);
        }
        catch { logger?.LogWarning("Reminder delivery uncertain; not automatically re-sending"); }
        if(!string.IsNullOrWhiteSpace(providerId))logger?.LogInformation("Reminder accepted by messaging provider");
        using var finishTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.FinishReminderAsync(item.Id,providerId,finishTimeout.Token,rejected);
        return true;
    }
}

public sealed class ReminderWorker(ConversationStore store,IServiceScopeFactory scopeFactory,ILogger<ReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope=scopeFactory.CreateScope();
                var channel=scope.ServiceProvider.GetRequiredService<IOutboundMessageChannel>();
                if(await ReminderDispatcher.DeliverOneDueAsync(store,channel,DateTimeOffset.UtcNow,stoppingToken,logger))continue;
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception){logger.LogWarning("Reminder worker could not process a scheduled item");}
            try{await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);}
            catch(OperationCanceledException){break;}
        }
    }
}
