using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class ServiceRegistration
{
    public static IServiceCollection AddRePayPlatform(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RePayOptions>()
            .Bind(configuration.GetSection(RePayOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RePayOptions>, RePayOptionsValidator>();
        services.AddHttpClient<MetaWhatsAppClient>();
        services.AddHttpClient<BevatelOtpClient>(client => client.Timeout=TimeSpan.FromSeconds(10))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        services.AddHttpClient<ResendOtpClient>(client => client.Timeout=TimeSpan.FromSeconds(10))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        services.AddHttpClient<WalletSubscriptionSearchClient>(client =>
        {
            client.Timeout=TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize=131072;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(()=>
            new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        services.AddHttpClient<VaultSandboxClient>(client =>
        {
            client.Timeout=TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize=8192;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        services.AddHttpClient<MetaMediaClient>(client=>client.Timeout=TimeSpan.FromSeconds(30))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler { AllowAutoRedirect=false });
        services.AddHttpClient<AgentMediaClient>(client=>client.Timeout=TimeSpan.FromSeconds(110))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler { AllowAutoRedirect=false });
        services.AddScoped<MediaConversation>();
        services.AddScoped<ServiceTaskConversation>();
        services.AddHttpClient<GroqAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<GeminiAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        // The core can research live sources, and upstream reasoning sometimes exceeds 25 seconds.
        services.AddHttpClient<StudioAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(85));
        services.AddScoped<IOutboundMessageChannel>(sp => sp.GetRequiredService<MetaWhatsAppClient>());
        // Keep this first: when configured it is the single source of truth for
        // style, skills, model choice and trusted search sources.
        services.AddScoped<IAgentProvider>(sp => sp.GetRequiredService<StudioAgentClient>());
        services.AddScoped<AgentRouter>();
        services.AddSingleton<ConversationStore>();
        services.AddHttpClient();
        services.AddSingleton<WalletProductSearch>();
        services.AddSingleton<ICheckoutFiller, CompositeCheckoutFiller>();
        services.AddSingleton<WalletVaultPaymentService>();
        services.AddSingleton<WalletPasskeyService>();
        services.AddHostedService<ChromeLaunchSelfCheck>();
        // Current temporary profile directory uses Tarout conversation data.
        // Replace only this registration when the customer database moves to Google Cloud.
        services.AddSingleton<IUserProfileDirectory>(sp => sp.GetRequiredService<ConversationStore>());
        services.AddScoped<WhatsAppOrchestrator>();
        services.AddSingleton<WebhookInboxQueue>();
        services.AddHostedService<WebhookInboxWorker>();
        services.AddHostedService<ReminderWorker>();
        services.AddHostedService<WalletAccountErasureWorker>();
        return services;
    }
}

