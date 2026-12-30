namespace RePay.WhatsAppPoc.Services;

public sealed record WalletAgentIdentity(bool Verified, string? AgentKey, string DisplayName, string RegisteredName);

public static class WalletKnownAgents
{
    private static readonly (string Key, string DisplayName, string[] Hosts)[] Agents =
    [
        ("chatgpt", "ChatGPT", ["chatgpt.com", "chat.openai.com"]),
        ("claude", "Claude", ["claude.ai", "claude.com"]),
        ("grok", "Grok", ["grok.com", "x.ai"]),
        ("gemini", "Gemini", ["gemini.google.com", "oauth-redirect.googleusercontent.com", "oauth-redirect-sandbox.googleusercontent.com", "oauth-redirect-test.googleusercontent.com"]),
        ("cursor", "Cursor", ["cursor.com"])
    ];

    public static WalletAgentIdentity Identify(string registeredName, IEnumerable<string> redirectUris)
    {
        var hosts = redirectUris.Select(Host).Where(host => host is not null).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (hosts.Length == 0) return Unverified(registeredName);
        string? key = null;
        string? display = null;
        foreach (var host in hosts)
        {
            var match = Match(host);
            if (match is null) return Unverified(registeredName);
            if (key is null)
            {
                key = match.Value.Key;
                display = match.Value.DisplayName;
            }
            else if (!string.Equals(key, match.Value.Key, StringComparison.Ordinal))
                return Unverified(registeredName);
        }
        return new WalletAgentIdentity(true, key, display!, registeredName);
    }

    public static string UnverifiedName(string registeredName) => "Unverified: " + registeredName;

    private static WalletAgentIdentity Unverified(string registeredName) =>
        new(false, null, UnverifiedName(registeredName), registeredName);

    private static (string Key, string DisplayName)? Match(string host)
    {
        foreach (var agent in Agents)
        {
            foreach (var allowed in agent.Hosts)
            {
                if (host.Equals(allowed, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
                    return (agent.Key, agent.DisplayName);
            }
        }
        return null;
    }

    private static string? Host(string redirect)
    {
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps) return null;
        return uri.IdnHost;
    }
}
