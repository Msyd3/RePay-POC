using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class ChromeLaunchSelfCheck(IOptions<RePayOptions> options, ILogger<ChromeLaunchSelfCheck> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.WalletCardVaultEnabled) return;
        var result = await ChromeCheckoutFiller.ProbeAsync();
        if (result.Launched)
            log.LogInformation("Headless Chrome self-check: launched ({Path})", result.Detail);
        else
            log.LogWarning("Headless Chrome self-check: failed: {Detail}", result.Detail);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
