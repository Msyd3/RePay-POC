using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletOAuthEndpoints
{
    private const string Scope = "wallet.pay";

    public static void MapWalletOAuth(this WebApplication app)
    {
        app.MapGet("/.well-known/oauth-protected-resource", ProtectedResource).RequireCors("oauth-public");
        app.MapGet("/.well-known/oauth-protected-resource/mcp", ProtectedResource).RequireCors("oauth-public");
        app.MapGet("/.well-known/oauth-protected-resource/api/agent/payments", (IOptions<RePayOptions> options) =>
            options.Value.WalletDirectPaymentsEnabled ? Results.Json(new
            {
                resource = DirectResource(options.Value),
                authorization_servers = new[] { Issuer(options.Value) },
                scopes_supported = new[] { Scope }, bearer_methods_supported = new[] { "header" }
            }) : Results.NotFound()).RequireCors("oauth-public");
        app.MapGet("/.well-known/oauth-authorization-server", AuthorizationServer).RequireCors("oauth-public");
        app.MapMethods("/.well-known/oauth-protected-resource", ["OPTIONS"], () => Results.NoContent()).RequireCors("oauth-public");
        app.MapMethods("/.well-known/oauth-authorization-server", ["OPTIONS"], () => Results.NoContent()).RequireCors("oauth-public");

        app.MapPost("/oauth/register", RegisterAsync).RequireCors("oauth-public").RequireRateLimiting("oauth-register");
        app.MapGet("/oauth/authorize", AuthorizeAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
        app.MapPost("/oauth/token", TokenAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
        app.MapPost("/oauth/revoke", RevokeAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");

        app.MapGet("/api/wallet/oauth/requests/{requestId}", ReadConsentAsync).RequireCors("wallet-summary").RequireRateLimiting("wallet-auth");
        app.MapPost("/api/wallet/oauth/requests/{requestId}/decision", DecideConsentAsync).RequireCors("wallet-summary").RequireRateLimiting("wallet-auth");
        app.MapGet("/api/wallet/agents/connections", ListConnectionsAsync).RequireCors("wallet-summary").RequireRateLimiting("wallet-auth");
        app.MapDelete("/api/wallet/agents/connections/{id}", DeleteConnectionAsync).RequireCors("wallet-summary").RequireRateLimiting("wallet-auth");
    }

    private static IResult ProtectedResource(IOptions<RePayOptions> options)
    {
        var issuer = Issuer(options.Value);
        return Results.Json(new
        {
            resource = issuer + "/mcp",
            authorization_servers = new[] { issuer },
            scopes_supported = new[] { Scope },
            bearer_methods_supported = new[] { "header" }
        });
    }

    private static IResult AuthorizationServer(IOptions<RePayOptions> options)
    {
        var issuer = Issuer(options.Value);
        return Results.Json(new
        {
            issuer,
            authorization_endpoint = issuer + "/oauth/authorize",
            token_endpoint = issuer + "/oauth/token",
            registration_endpoint = issuer + "/oauth/register",
            revocation_endpoint = issuer + "/oauth/revoke",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none", "client_secret_post", "client_secret_basic" },
            scopes_supported = new[] { Scope }
        });
    }

    private static async Task<IResult> RegisterAsync(HttpContext ctx, ConversationStore db, CancellationToken ct)
    {
        JsonElement body;
        try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return Results.BadRequest(new { error = "invalid_client_metadata" }); }
        var name = body.TryGetProperty("client_name", out var nameEl) ? nameEl.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            return Results.BadRequest(new { error = "invalid_client_metadata" });
        if (!body.TryGetProperty("redirect_uris", out var redirectsEl) || redirectsEl.ValueKind != JsonValueKind.Array)
            return Results.BadRequest(new { error = "invalid_redirect_uri" });
        var redirects = redirectsEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (redirects.Length == 0 || redirects.Any(uri => !AllowedRedirect(uri)))
            return Results.BadRequest(new { error = "invalid_redirect_uri" });
        var method = body.TryGetProperty("token_endpoint_auth_method", out var methodEl) ? methodEl.GetString() : "none";
        if (method is not ("none" or "client_secret_post" or "client_secret_basic"))
            return Results.BadRequest(new { error = "invalid_client_metadata" });
        var clientId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string? secret = null;
        string? secretHash = null;
        if (method != "none")
        {
            secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            secretHash = ConversationStore.WalletHash(secret);
        }
        var clientUri = OptionalUri(body, "client_uri");
        var logoUri = OptionalUri(body, "logo_uri");
        var identity = WalletKnownAgents.Identify(name, redirects);
        await db.SaveWalletOAuthClientAsync(new WalletOAuthClient(clientId, secretHash, name, clientUri, logoUri, redirects, method!, identity.AgentKey), DateTimeOffset.UtcNow, ct);
        return Results.Json(new
        {
            client_id = clientId,
            client_secret = secret,
            client_name = name,
            redirect_uris = redirects,
            token_endpoint_auth_method = method,
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" }
        }, statusCode: 201);
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var query = ctx.Request.Query;
        var clientId = query["client_id"].ToString();
        var redirect = query["redirect_uri"].ToString();
        var client = string.IsNullOrWhiteSpace(clientId) ? null : await db.ReadWalletOAuthClientAsync(clientId, ct);
        if (client is null || !client.RedirectUris.Contains(redirect, StringComparer.Ordinal))
            return Results.BadRequest(new { error = "invalid_request" });
        var state = query["state"].ToString();
        if (query["response_type"].ToString() != "code" || query["code_challenge_method"].ToString() != "S256"
            || string.IsNullOrWhiteSpace(query["code_challenge"]) || string.IsNullOrWhiteSpace(state))
            return RedirectError(redirect, state, "invalid_request");
        var scope = query["scope"].ToString();
        if (!string.IsNullOrWhiteSpace(scope) && scope != Scope)
            return RedirectError(redirect, state, "invalid_scope");
        var resource = query["resource"].ToString();
        var expected = string.IsNullOrWhiteSpace(resource) ? Issuer(options.Value) + "/mcp" : resource.TrimEnd('/');
        if (!AllowedResource(options.Value, expected))
            return RedirectError(redirect, state, "invalid_target");
        var requestId = Guid.NewGuid().ToString("N");
        await db.SaveWalletOAuthAuthRequestAsync(new WalletOAuthAuthRequest(
            requestId, client.ClientId, redirect, state, query["code_challenge"].ToString(), Scope,
            expected, DateTimeOffset.UtcNow.AddMinutes(10), null, null), ct);
        var consent = options.Value.WalletBaseUrl.TrimEnd('/') + "/oauth/consent/?request=" + requestId;
        return Results.Redirect(consent);
    }

    private static async Task<IResult> ReadConsentAsync(string requestId, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: false);
        if (owner.Result is not null) return owner.Result;
        var request = await db.ReadWalletOAuthAuthRequestAsync(requestId, DateTimeOffset.UtcNow, ct);
        if (request is null || request.Decision is not null) return Results.NotFound();
        var client = await db.ReadWalletOAuthClientAsync(request.ClientId, ct);
        if (client is null) return Results.NotFound();
        var host = Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var uri) ? uri.Host : "";
        var identity = WalletKnownAgents.Identify(client.ClientName, client.RedirectUris);
        return Results.Ok(new
        {
            requestId = request.Id,
            clientName = identity.DisplayName,
            registeredName = identity.RegisteredName,
            verified = identity.Verified,
            agentKey = identity.AgentKey,
            clientUri = client.ClientUri,
            logoUri = client.LogoUri,
            redirectHost = host,
            scopes = new[] { Scope },
            expiresAt = request.ExpiresAt
        });
    }

    private static async Task<IResult> DecideConsentAsync(string requestId, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
        if (owner.Result is not null) return owner.Result;
        JsonElement body;
        try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return Results.BadRequest(new { error = "invalid_request" }); }
        var decision = body.TryGetProperty("decision", out var decisionEl) ? decisionEl.GetString() : null;
        if (decision is not ("allow" or "deny")) return Results.BadRequest(new { error = "invalid_request" });
        var request = await db.ReadWalletOAuthAuthRequestAsync(requestId, DateTimeOffset.UtcNow, ct);
        if (request is null || request.Decision is not null) return Results.NotFound();
        string? code = null;
        string? codeHash = null;
        if (decision == "allow")
        {
            code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            codeHash = ConversationStore.WalletHash(code);
        }
        if (!await db.DecideWalletOAuthAuthRequestAsync(requestId, owner.UserId!, decision, codeHash, DateTimeOffset.UtcNow.AddSeconds(60), DateTimeOffset.UtcNow, ct))
            return Results.Conflict();
        var redirect = decision == "allow"
            ? Append(request.RedirectUri, "code", code!, request.State)
            : Append(request.RedirectUri, "error", "access_denied", request.State);
        return Results.Ok(new { redirectUrl = redirect });
    }

    private static async Task<IResult> TokenAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var form = await ReadFormAsync(ctx, ct);
        var grant = form.GetValueOrDefault("grant_type");
        var client = await AuthenticateClientAsync(ctx, db, form, ct);
        if (client is null) return Results.Json(new { error = "invalid_client" }, statusCode: 401);
        var now = DateTimeOffset.UtcNow;
        if (grant == "authorization_code")
        {
            var code = form.GetValueOrDefault("code");
            var verifier = form.GetValueOrDefault("code_verifier");
            var redirect = form.GetValueOrDefault("redirect_uri");
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(verifier) || string.IsNullOrWhiteSpace(redirect))
                return Results.BadRequest(new { error = "invalid_request" });
            var request = await db.ConsumeWalletOAuthCodeAsync(ConversationStore.WalletHash(code), now, ct);
            if (request is null || request.ClientId != client.ClientId || request.RedirectUri != redirect || request.UserId is null
                || !PkceMatches(verifier, request.CodeChallenge))
                return Results.BadRequest(new { error = "invalid_grant" });
            var resource = form.GetValueOrDefault("resource");
            var expected = request.Resource?.TrimEnd('/') ?? Issuer(options.Value) + "/mcp";
            if (!AllowedResource(options.Value, expected) || (!string.IsNullOrWhiteSpace(resource) && resource.TrimEnd('/') != expected))
                return Results.BadRequest(new { error = "invalid_target" });
            return await IssueAsync(db, request.UserId, client, request.Scope, expected, now, ct);
        }
        if (grant == "refresh_token")
        {
            var refresh = form.GetValueOrDefault("refresh_token");
            if (string.IsNullOrWhiteSpace(refresh)) return Results.BadRequest(new { error = "invalid_request" });
            var consumed = await db.ConsumeWalletRefreshTokenAsync(refresh, client.ClientId, now, ct);
            if (consumed is null) return Results.BadRequest(new { error = "invalid_grant" });
            var resource = consumed.Value.Resource?.TrimEnd('/') ?? Issuer(options.Value) + "/mcp";
            var requestedResource = form.GetValueOrDefault("resource");
            if (!AllowedResource(options.Value, resource) || (!string.IsNullOrWhiteSpace(requestedResource) && requestedResource.TrimEnd('/') != resource))
                return Results.BadRequest(new { error = "invalid_target" });
            return await IssueAsync(db, consumed.Value.Connection.UserId, client, consumed.Value.Scope, resource, now, ct, consumed.Value.Connection);
        }
        return Results.BadRequest(new { error = "unsupported_grant_type" });
    }

    private static async Task<IResult> RevokeAsync(HttpContext ctx, ConversationStore db, CancellationToken ct)
    {
        var form = await ReadFormAsync(ctx, ct);
        var token = form.GetValueOrDefault("token");
        if (!string.IsNullOrWhiteSpace(token)) await db.RevokeWalletOAuthTokenAsync(token, ct);
        return Results.Ok();
    }

    private static async Task<IResult> ListConnectionsAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: false);
        if (owner.Result is not null) return owner.Result;
        var rows = await db.ListWalletAgentConnectionsAsync(owner.UserId!, ct);
        var view = new List<object>();
        foreach (var row in rows)
        {
            var client = await db.ReadWalletOAuthClientAsync(row.ClientId, ct);
            var identity = WalletKnownAgents.Identify(client?.ClientName ?? row.ClientName, client?.RedirectUris ?? []);
            view.Add(new { id = row.Id, clientName = identity.DisplayName, registeredName = identity.RegisteredName, verified = identity.Verified, agentKey = identity.AgentKey, createdAt = row.CreatedAt, lastUsedAt = row.LastUsedAt });
        }
        return Results.Ok(view);
    }

    private static async Task<IResult> DeleteConnectionAsync(string id, HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        var owner = await OwnerAsync(ctx, options.Value, db, ct, csrf: true);
        if (owner.Result is not null) return owner.Result;
        return await db.RevokeWalletAgentConnectionAsync(owner.UserId!, id, DateTimeOffset.UtcNow, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> IssueAsync(ConversationStore db, string userId, WalletOAuthClient client, string scope, string? resource, DateTimeOffset now, CancellationToken ct, WalletAgentConnection? existing = null)
    {
        var identity = WalletKnownAgents.Identify(client.ClientName, client.RedirectUris);
        var connection = existing ?? await db.EnsureWalletAgentConnectionAsync(userId, client.ClientId, identity.DisplayName, now, ct);
        var access = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var refresh = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await db.SaveWalletOAuthTokenAsync(access, "access", connection, scope, resource, now.AddHours(1), ct);
        await db.SaveWalletOAuthTokenAsync(refresh, "refresh", connection, scope, resource, now.AddDays(30), ct);
        return Results.Json(new { access_token = access, token_type = "Bearer", expires_in = 3600, refresh_token = refresh, scope });
    }

    private static async Task<WalletOAuthClient?> AuthenticateClientAsync(HttpContext ctx, ConversationStore db, Dictionary<string, string> form, CancellationToken ct)
    {
        string? clientId = form.GetValueOrDefault("client_id");
        string? secret = form.GetValueOrDefault("client_secret");
        var header = ctx.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Basic ", StringComparison.Ordinal))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
                var split = decoded.IndexOf(':');
                if (split > 0) { clientId = decoded[..split]; secret = decoded[(split + 1)..]; }
            }
            catch (FormatException) { return null; }
        }
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var client = await db.ReadWalletOAuthClientAsync(clientId, ct);
        if (client is null) return null;
        if (client.AuthMethod == "none") return client;
        if (string.IsNullOrWhiteSpace(secret) || client.SecretHash is null) return null;
        return ConversationStore.WalletEqual(ConversationStore.WalletHash(secret), client.SecretHash) ? client : null;
    }

    private static async Task<Dictionary<string, string>> ReadFormAsync(HttpContext ctx, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ctx.Request.HasFormContentType)
        {
            var form = await ctx.Request.ReadFormAsync(ct);
            foreach (var pair in form) values[pair.Key] = pair.Value.ToString();
            return values;
        }
        try
        {
            var json = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
            if (json.ValueKind == JsonValueKind.Object)
                foreach (var prop in json.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.String) values[prop.Name] = prop.Value.GetString() ?? "";
        }
        catch (JsonException) { }
        return values;
    }

    private static async Task<(string? UserId, IResult? Result)> OwnerAsync(HttpContext ctx, RePayOptions options, ConversationStore db, CancellationToken ct, bool csrf)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!WalletCardVaultEndpoints.WalletReady(ctx, options, db)) return (null, Results.NotFound());
        var token = WalletSecurity.ReadWalletToken(ctx, options);
        if (csrf && !(token is not null
            && string.Equals(ctx.Request.Headers.Origin.ToString(), options.WalletBaseUrl.TrimEnd('/'), StringComparison.Ordinal)
            && ConversationStore.WalletEqual(ctx.Request.Headers["X-CSRF-Token"].ToString(), ConversationStore.WalletMac(token, "wallet-csrf"))))
            return (null, Results.StatusCode(403));
        if (token is null) return (null, Results.Unauthorized());
        var owner = await db.ReadWalletSessionAsync(token, DateTimeOffset.UtcNow, ct);
        if (owner is null) return (null, Results.Unauthorized());
        if (await db.ReadWalletProfileAsync(owner, ct) is not { RegistrationRequired: false }) return (null, Results.StatusCode(403));
        return (owner.UserId, null);
    }

    private static bool AllowedRedirect(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        return uri.Scheme == Uri.UriSchemeHttp && (uri.Host == "localhost" || uri.Host == "127.0.0.1");
    }

    private static string? OptionalUri(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var raw = value.GetString();
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? raw : null;
    }

    private static bool PkceMatches(string verifier, string challenge)
    {
        if (verifier.Length is < 43 or > 128) return false;
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var computed = Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    private static IResult RedirectError(string redirect, string state, string error) =>
        Results.Redirect(Append(redirect, "error", error, string.IsNullOrWhiteSpace(state) ? null : state));

    private static string Append(string redirect, string key, string value, string? state)
    {
        var url = redirect + (redirect.Contains('?') ? "&" : "?") + key + "=" + Uri.EscapeDataString(value);
        if (!string.IsNullOrWhiteSpace(state)) url += "&state=" + Uri.EscapeDataString(state);
        return url;
    }

    internal static string DirectResource(RePayOptions options) => Issuer(options) + "/api/agent/payments";
    private static bool AllowedResource(RePayOptions options, string resource) =>
        resource == Issuer(options) + "/mcp" || (options.WalletDirectPaymentsEnabled && resource == DirectResource(options));

    internal static string Issuer(RePayOptions options) => options.WalletOAuthIssuer.TrimEnd('/');
}
