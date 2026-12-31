using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

internal static class WalletOAuthChecks
{
    private const string Issuer = "https://repay-whatsapp-gateway-xtnyng.tarout.app";
    private const string McpToken = "mcp-sandbox-token-32chars!!";

    public static async Task RunAsync(ConversationStore db, string pg, Action<bool, string> check)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var options = new RePayOptions
        {
            WalletAuthEnabled = true,
            WalletCardVaultEnabled = true,
            WalletCardVaultKey = key,
            WalletMcpEnabled = true,
            WalletDirectPaymentsEnabled = true,
            WalletPaymentCheckoutHosts = ["checkout.example.com"],
            WalletMcpSandboxToken = McpToken,
            WalletSplitFrontendEnabled = true,
            WalletOAuthIssuer = Issuer,
            DatabaseConnectionString = pg
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(Options.Create(options));
        builder.Services.AddSingleton(new WalletSubscriptionSearchClient(new HttpClient(), Options.Create(options)));
        builder.Services.AddSingleton(new MetaWhatsAppClient(new HttpClient(), Options.Create(options)));
        builder.Services.AddSingleton(new BevatelOtpClient(new HttpClient(), Options.Create(options), Microsoft.Extensions.Logging.Abstractions.NullLogger<BevatelOtpClient>.Instance));
        builder.Services.AddSingleton(new ResendOtpClient(new HttpClient(), Options.Create(options), Microsoft.Extensions.Logging.Abstractions.NullLogger<ResendOtpClient>.Instance));
        builder.Services.AddSingleton(new VaultSandboxClient(new HttpClient(), Options.Create(options)));
        builder.Services.AddCors(o =>
        {
            o.AddPolicy("wallet-summary", p => p.WithOrigins(options.WalletOrigins).WithMethods("GET", "POST", "PATCH", "DELETE").WithHeaders("Accept", "Authorization", "Content-Type", "X-CSRF-Token"));
            o.AddPolicy("oauth-public", p => p.AllowAnyOrigin().WithMethods("GET", "POST", "OPTIONS").WithHeaders("Accept", "Authorization", "Content-Type", "MCP-Protocol-Version"));
        });
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 120));
            o.AddPolicy("oauth-register", ctx => WalletSecurity.IpLimit(ctx, 20));
        });
        await using var app = builder.Build();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.MapWalletApi();
        app.MapWalletCardVaultApi();
        app.MapWalletMcp();
        app.MapWalletOAuth();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };

        using (var pre = new HttpRequestMessage(HttpMethod.Options, "/.well-known/oauth-authorization-server"))
        {
            pre.Headers.TryAddWithoutValidation("Origin", "https://chatgpt.com");
            pre.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using var response = await client.SendAsync(pre);
            check(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowed) && allowed.Single() == "*", "OAuth discovery CORS allows consumer origins");
        }
        using (var discovery = await client.GetAsync("/.well-known/oauth-protected-resource"))
        {
            var body = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync()).RootElement;
            check(discovery.IsSuccessStatusCode && body.GetProperty("resource").GetString() == Issuer + "/mcp" && body.GetProperty("scopes_supported")[0].GetString() == "wallet.pay", "Protected resource metadata names the MCP resource");
        }
        using (var discovery = await client.GetAsync("/.well-known/oauth-protected-resource/mcp"))
            check(discovery.IsSuccessStatusCode, "Protected resource metadata is also served under the MCP path");
        using (var metadata = await client.GetAsync("/.well-known/oauth-authorization-server"))
        {
            var body = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync()).RootElement;
            check(body.GetProperty("issuer").GetString() == Issuer && body.GetProperty("authorization_endpoint").GetString() == Issuer + "/oauth/authorize" && body.GetProperty("code_challenge_methods_supported")[0].GetString() == "S256", "Authorization server metadata advertises PKCE S256");
        }
        using (var unauth = await client.PostAsync("/mcp", new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")))
        {
            check(unauth.StatusCode == HttpStatusCode.Unauthorized && unauth.Headers.WwwAuthenticate.ToString().Contains(Issuer + "/.well-known/oauth-protected-resource"), "Unauthenticated MCP returns the resource metadata challenge");
        }
        using (var directMetadata = await client.GetAsync("/.well-known/oauth-protected-resource/api/agent/payments"))
        {
            var body = JsonDocument.Parse(await directMetadata.Content.ReadAsStringAsync()).RootElement;
            check(directMetadata.IsSuccessStatusCode && body.GetProperty("resource").GetString() == Issuer + "/api/agent/payments", "Direct no-plugin API has its own OAuth audience");
        }
        using (var directUnauth = await client.PostAsJsonAsync("/api/agent/payments", new { }))
            check(directUnauth.StatusCode == HttpStatusCode.Unauthorized, "Direct no-plugin API rejects unauthenticated callers");
        using (var browserUnauth = await client.PostAsJsonAsync("/api/wallet/payments/prepare", new { }))
            check(!browserUnauth.IsSuccessStatusCode, "Browser preparation requires wallet authentication and CSRF");
        using (var get = await client.GetAsync("/mcp"))
            check(get.StatusCode == HttpStatusCode.MethodNotAllowed, "GET /mcp returns 405");

        string clientId;
        using (var register = await client.PostAsJsonAsync("/oauth/register", new { client_name = "ChatGPT", redirect_uris = new[] { "https://chatgpt.com/connector/oauth/callback" }, token_endpoint_auth_method = "none" }))
        {
            var body = JsonDocument.Parse(await register.Content.ReadAsStringAsync()).RootElement;
            check(register.StatusCode == HttpStatusCode.Created && body.GetProperty("client_id").GetString() is { Length: 32 }, "Dynamic client registration stores a public client");
            clientId = body.GetProperty("client_id").GetString()!;
        }
        using (var badRedirect = await client.PostAsJsonAsync("/oauth/register", new { client_name = "Bad", redirect_uris = new[] { "http://evil.example/callback" } }))
            check(badRedirect.StatusCode == HttpStatusCode.BadRequest, "Registration rejects a non-local HTTP redirect");
        using (var wrong = await client.GetAsync("/oauth/authorize?response_type=code&client_id=" + clientId + "&redirect_uri=" + Uri.EscapeDataString("https://evil.example/callback") + "&state=abc&code_challenge=abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG&code_challenge_method=S256"))
            check(wrong.StatusCode == HttpStatusCode.BadRequest, "Authorize rejects a redirect URI that was not registered");

        var phone = "966500000199";
        await using (var account = await db.OpenSessionAsync(phone, default))
        { account.State.Name = "محمد السالم"; await account.SaveAsync(default); }
        var browser = ConversationStore.NewWalletToken();
        var challenge = ConversationStore.NewWalletToken();
        var session = ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(challenge, phone, browser, "123456", DateTimeOffset.UtcNow, default), "OAuth test creates a wallet challenge");
        check(await db.VerifyWalletChallengeAsync(challenge, browser, "123456", session, DateTimeOffset.UtcNow, default), "OAuth test mints a wallet session");
        var csrf = ConversationStore.WalletMac(session, "wallet-csrf");
        using (var spoof = await client.PostAsJsonAsync("/oauth/register", new { client_name = "ChatGPT", redirect_uris = new[] { "https://evil.example/callback" }, token_endpoint_auth_method = "none" }))
        {
            var spoofId = JsonDocument.Parse(await spoof.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
            check(spoof.StatusCode == HttpStatusCode.Created, "A client can still register with an unverified redirect host");
            var spoofChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) + "abcd")));
            using var spoofAuthorize = await client.GetAsync("/oauth/authorize?response_type=code&client_id=" + spoofId + "&redirect_uri=" + Uri.EscapeDataString("https://evil.example/callback") + "&state=spoof&code_challenge=" + spoofChallenge + "&code_challenge_method=S256");
            var spoofRequest = (spoofAuthorize.Headers.Location?.ToString() ?? "").Split("request=")[1];
            using var spoofConsent = WalletGet("/api/wallet/oauth/requests/" + spoofRequest, session);
            using var spoofResponse = await client.SendAsync(spoofConsent);
            var spoofBody = JsonDocument.Parse(await spoofResponse.Content.ReadAsStringAsync()).RootElement;
            check(spoofResponse.IsSuccessStatusCode && !spoofBody.GetProperty("verified").GetBoolean() && spoofBody.GetProperty("agentKey").ValueKind == JsonValueKind.Null && spoofBody.GetProperty("clientName").GetString() == "Unverified: ChatGPT", "A self-declared ChatGPT name is unverified when the redirect host is not ChatGPT");
        }

        var verifier = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) + "abcd";
        var challengeS256 = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string requestId;
        using (var authorize = await client.GetAsync("/oauth/authorize?response_type=code&client_id=" + clientId + "&redirect_uri=" + Uri.EscapeDataString("https://chatgpt.com/connector/oauth/callback") + "&state=xyz&code_challenge=" + challengeS256 + "&code_challenge_method=S256&scope=wallet.pay&resource=" + Uri.EscapeDataString(Issuer + "/mcp")))
        {
            var location = authorize.Headers.Location?.ToString() ?? "";
            check(authorize.StatusCode == HttpStatusCode.Redirect && location.StartsWith("https://wallet.repay.sa/oauth/consent/?request=", StringComparison.Ordinal), "Authorize redirects to the wallet consent page");
            requestId = location.Split("request=")[1];
        }
        using (var consent = WalletGet("/api/wallet/oauth/requests/" + requestId, session))
        using (var response = await client.SendAsync(consent))
        {
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(response.IsSuccessStatusCode && body.GetProperty("clientName").GetString() == "ChatGPT" && body.GetProperty("verified").GetBoolean() && body.GetProperty("agentKey").GetString() == "chatgpt" && body.GetProperty("redirectHost").GetString() == "chatgpt.com" && body.GetProperty("scopes")[0].GetString() == "wallet.pay", "Consent API returns the pending client request");
        }
        string code;
        using (var decision = WalletPost("/api/wallet/oauth/requests/" + requestId + "/decision", session, csrf, new { decision = "allow" }))
        using (var response = await client.SendAsync(decision))
        {
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            var redirect = body.GetProperty("redirectUrl").GetString()!;
            check(response.IsSuccessStatusCode && redirect.Contains("code=") && redirect.Contains("state=xyz"), "Allow returns a redirect with code and state");
            code = redirect.Split("code=")[1].Split('&')[0];
        }
        string access, refresh;
        using (var token = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://chatgpt.com/connector/oauth/callback",
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
            ["resource"] = Issuer + "/mcp"
        })))
        {
            var body = JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement;
            check(token.IsSuccessStatusCode && body.GetProperty("token_type").GetString() == "Bearer" && body.GetProperty("expires_in").GetInt32() == 3600, "Token endpoint exchanges the code with PKCE");
            access = body.GetProperty("access_token").GetString()!;
            refresh = body.GetProperty("refresh_token").GetString()!;
        }
        using (var replay = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://chatgpt.com/connector/oauth/callback",
            ["client_id"] = clientId,
            ["code_verifier"] = verifier
        })))
            check(replay.StatusCode == HttpStatusCode.BadRequest, "Authorization codes are single-use");

        using (var init = await Mcp(client, access, "initialize", new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "ChatGPT", version = "1" } }))
        {
            var body = await init.Content.ReadAsStringAsync();
            check(init.IsSuccessStatusCode && init.Content.Headers.ContentType?.MediaType == "application/json" && body.Contains("2025-03-26"), "MCP initialize works with an OAuth token alone");
        }
        using (var listed = await Mcp(client, access, "tools/list", new { }))
        {
            var body = await listed.Content.ReadAsStringAsync();
            check(body.Contains("list_saved_cards") && body.Contains("checkoutUrl") && !body.Contains("search_products") && !body.Contains("productUrl"), "Payment-only MCP advertises prepared checkout, not product search or cart construction");
        }
        using (var wrongAudience = new HttpRequestMessage(HttpMethod.Post, "/api/agent/payments"))
        {
            wrongAudience.Headers.TryAddWithoutValidation("Authorization", "Bearer " + access);
            wrongAudience.Content = JsonContent.Create(new { });
            using var response = await client.SendAsync(wrongAudience);
            check(response.StatusCode == HttpStatusCode.Unauthorized, "An MCP token cannot call the no-plugin REST API");
        }
        using (var browserInvalid = WalletPost("/api/wallet/payments/prepare", session, csrf, new { productUrl = "https://shop.example/product" }))
        using (var response = await client.SendAsync(browserInvalid))
            check(!response.IsSuccessStatusCode, "Browser-only flow rejects product-only arguments before payment");


        string connectionId;
        using (var connections = WalletGet("/api/wallet/agents/connections", session))
        using (var response = await client.SendAsync(connections))
        {
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(response.IsSuccessStatusCode && body.GetArrayLength() == 1 && body[0].GetProperty("clientName").GetString() == "ChatGPT" && body[0].GetProperty("verified").GetBoolean() && body[0].GetProperty("agentKey").GetString() == "chatgpt", "Connections API lists the linked agent");
            connectionId = body[0].GetProperty("id").GetString()!;
        }

        string rotated;
        using (var refreshCall = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = clientId
        })))
        {
            var body = JsonDocument.Parse(await refreshCall.Content.ReadAsStringAsync()).RootElement;
            check(refreshCall.IsSuccessStatusCode && body.GetProperty("refresh_token").GetString() != refresh, "Refresh rotates the refresh token");
            rotated = body.GetProperty("refresh_token").GetString()!;
            access = body.GetProperty("access_token").GetString()!;
        }
        using (var reused = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = clientId
        })))
            check(reused.StatusCode == HttpStatusCode.BadRequest, "A rotated refresh token cannot be reused");

        using (var revoke = await client.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = access })))
            check(revoke.IsSuccessStatusCode, "Revocation accepts an access token");
        using (var afterRevoke = await Mcp(client, access, "tools/list", new { }))
            check(afterRevoke.StatusCode == HttpStatusCode.Unauthorized, "A revoked OAuth token cannot call MCP");

        using (var refreshCall = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = rotated,
            ["client_id"] = clientId
        })))
            access = JsonDocument.Parse(await refreshCall.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;
        using (var delete = WalletDelete("/api/wallet/agents/connections/" + connectionId, session, csrf))
        using (var response = await client.SendAsync(delete))
            check(response.StatusCode == HttpStatusCode.NoContent, "Deleting a connection revokes it");
        using (var afterDelete = await Mcp(client, access, "tools/list", new { }))
            check(afterDelete.StatusCode == HttpStatusCode.Unauthorized, "Tokens stop working after the connection is deleted");

        var grantReq = WalletPost("/api/wallet/vault/agent-grant", session, csrf, new { });
        using (grantReq)
        using (var response = await client.SendAsync(grantReq))
        {
            var grant = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("grant").GetString()!;
            using var legacy = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            legacy.Headers.TryAddWithoutValidation("Authorization", "Bearer " + McpToken);
            legacy.Headers.TryAddWithoutValidation("X-RePay-Agent-Grant", grant);
            legacy.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
            using var listed = await client.SendAsync(legacy);
            check(listed.IsSuccessStatusCode && (await listed.Content.ReadAsStringAsync()).Contains("list_saved_cards"), "Legacy sandbox token and agent grant still call MCP");
        }

        // A direct REST client can authorize independently without installing a plugin.
        // This account has no cards; no browser or real merchant is contacted.
        const string directRedirect = "https://client.example.com/callback";
        var directResource = Issuer + "/api/agent/payments";
        using var directRegistration = await client.PostAsJsonAsync("/oauth/register", new { client_name = "Direct API Test", redirect_uris = new[] { directRedirect }, token_endpoint_auth_method = "none" });
        var directClient = JsonDocument.Parse(await directRegistration.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
        var directVerifier = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) + "rest";
        var directChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(directVerifier)));
        using var directAuthorize = await client.GetAsync("/oauth/authorize?response_type=code&client_id=" + directClient + "&redirect_uri=" + Uri.EscapeDataString(directRedirect) + "&state=direct&code_challenge=" + directChallenge + "&code_challenge_method=S256&scope=wallet.pay&resource=" + Uri.EscapeDataString(directResource));
        check(directAuthorize.StatusCode == HttpStatusCode.Redirect, "Direct OAuth resource accepts an authorization request without MCP");
        var directRequestId = (directAuthorize.Headers.Location?.ToString() ?? "").Split("request=")[1];
        using var allowDirect = WalletPost("/api/wallet/oauth/requests/" + directRequestId + "/decision", session, csrf, new { decision = "allow" });
        using var directConsent = await client.SendAsync(allowDirect);
        var directCode = JsonDocument.Parse(await directConsent.Content.ReadAsStringAsync()).RootElement.GetProperty("redirectUrl").GetString()!.Split("code=")[1].Split('&')[0];
        using var directTokenResponse = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = directCode, ["redirect_uri"] = directRedirect,
            ["client_id"] = directClient, ["code_verifier"] = directVerifier, ["resource"] = directResource
        }));
        check(directTokenResponse.IsSuccessStatusCode, "Direct OAuth code exchanges for a resource-bound access token");
        var directToken = JsonDocument.Parse(await directTokenResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;
        using var directPay = new HttpRequestMessage(HttpMethod.Post, "/api/agent/payments");
        directPay.Headers.TryAddWithoutValidation("Authorization", "Bearer " + directToken);
        directPay.Content = JsonContent.Create(new { checkoutUrl = "https://checkout.example.com/checkouts/fixture", amountMinor = 5400, currency = "SAR" });
        using var directPayment = await client.SendAsync(directPay);
        var directBody = JsonDocument.Parse(await directPayment.Content.ReadAsStringAsync()).RootElement;
        check(directPayment.IsSuccessStatusCode && directBody.GetProperty("status").GetString() == "no_saved_card", "Direct REST uses same wallet vault and correctly signals empty card list");
        using var rejectedMcp = await Mcp(client, directToken, "tools/list", new { });
        check(rejectedMcp.StatusCode == HttpStatusCode.Unauthorized, "A direct payment token cannot call MCP");
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Task<HttpResponseMessage> Mcp(HttpClient client, string access, string method, object parms)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + access);
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parms });
        return client.SendAsync(request);
    }

    private static HttpRequestMessage WalletGet(string path, string session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        return request;
    }

    private static HttpRequestMessage WalletPost(string path, string session, string csrf, object data)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        request.Content = JsonContent.Create(data);
        return request;
    }

    private static HttpRequestMessage WalletDelete(string path, string session, string csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return request;
    }
}
