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
        services.AddHttpClient<GroqAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<GeminiAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<StudioAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(25));
        services.AddScoped<IOutboundMessageChannel>(sp => sp.GetRequiredService<MetaWhatsAppClient>());
        // Keep this first: when configured it is the single source of truth for
        // style, skills, model choice and trusted search sources.
        services.AddScoped<IAgentProvider>(sp => sp.GetRequiredService<StudioAgentClient>());
        services.AddScoped<IAgentProvider>(sp => sp.GetRequiredService<GroqAgentClient>());
        services.AddScoped<IAgentProvider>(sp => sp.GetRequiredService<GeminiAgentClient>());
        services.AddScoped<AgentRouter>();
        services.AddSingleton<ConversationStore>();
        // Current temporary profile directory uses Tarout conversation data.
        // Replace only this registration when the customer database moves to Google Cloud.
        services.AddSingleton<IUserProfileDirectory>(sp => sp.GetRequiredService<ConversationStore>());
        services.AddScoped<WhatsAppOrchestrator>();
        services.AddSingleton<WebhookInboxQueue>();
        services.AddHostedService<WebhookInboxWorker>();
        return services;
    }
}
