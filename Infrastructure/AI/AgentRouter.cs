namespace RePay.WhatsAppPoc.Services;

public sealed class AgentRouter(IEnumerable<IAgentProvider> providers, ILogger<AgentRouter> logger)
{
    public IReadOnlyList<SourceOption> LastSources {get;private set;}=[];
    public IReadOnlyList<SourceOption> LastReferences {get;private set;}=[];
    public string? LastFollowUp {get;private set;}
    public ServiceStatus? LastService {get;private set;}
    public void ResetSources(){LastSources=[];LastReferences=[];LastFollowUp=null;LastService=null;}
    public async Task<IntentDecision> InterpretAsync(string context, CancellationToken ct)
    {
        foreach (var provider in providers.Where(p => p.IsConfigured))
        {
            try
            {
                var decision = ConversationIntent.Parse(await provider.InterpretAsync(context, ct));
                if (decision is not null) return decision;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning(ex, "Intent provider {Provider} failed; trying fallback", provider.Name); }
        }
        return new("clarify", null);
    }

    public async Task<string> ReplyAsync(string userText, CancellationToken ct)
    {
        ResetSources();
        var configured = providers.Where(provider => provider.IsConfigured).ToList();
        if (configured.Count == 0)
            throw new InvalidOperationException("No agent provider is configured.");

        Exception? lastError = null;
        foreach (var provider in configured)
        {
            try
            {
                if(provider is StudioAgentClient core)
                {
                    var result=await core.ReplyDetailedAsync(userText,ct);
                    LastSources=StudioAgentClient.SafeSources(result.Results);
                    LastReferences=StudioAgentClient.SafeSources(result.References??result.Results);
                    LastFollowUp=StudioAgentClient.SafeFollowUp(result.FollowUp);LastService=result.Service;
                    return StudioAgentClient.Format(result);
                }
                return await provider.ReplyAsync(userText,ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastError = ex;
                logger.LogWarning(ex, "Agent provider {Provider} failed; trying the next provider.", provider.Name);
            }
        }

        throw new InvalidOperationException("All configured agent providers failed.", lastError);
    }
}
