using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

internal static class WalletCardVaultChecks
{
    private const string Pan = "4000000000000002";
    private const string PanDelete = "4242424242424242";
    private const string PanCvv = "4012888888881881";
    private const string PanOtp = "5555555555554444";
    private const string PanThree = "5105105105105100";
    private const string PanRace = "4532015112830366";
    private const string McpToken = "mcp-sandbox-token-32chars!!";

    public static async Task RunAsync(ConversationStore db, string pg, Action<bool, string> check)
    {
        var merchant = await StartMerchantAsync();
        var merchantAddress = merchant.Address;
        var logs = new ListLoggerProvider();
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var options = new RePayOptions
        {
            WalletAuthEnabled = true,
            WalletCardVaultEnabled = true,
            WalletCardVaultKey = key,
            WalletMcpEnabled = true,
            WalletDirectPaymentsEnabled = true,
            WalletMcpSandboxToken = McpToken,
            WalletCheckoutAllowLoopback = true,
            WalletSplitFrontendEnabled = true,
            DatabaseConnectionString = pg
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(Options.Create(options));
        builder.Services.AddSingleton<ICheckoutFiller, CompositeCheckoutFiller>();
        builder.Services.AddSingleton<WalletVaultPaymentService>();
        builder.Services.AddSingleton<WalletPasskeyService>();
        builder.Services.AddCors(o =>
        {
            o.AddPolicy("wallet-summary", p => p.WithOrigins(options.WalletOrigins).WithMethods("GET", "POST", "PATCH", "DELETE").WithHeaders("Accept", "Authorization", "Content-Type", "X-CSRF-Token"));
            o.AddPolicy("oauth-public", p => p.AllowAnyOrigin().WithMethods("GET", "POST", "OPTIONS").WithHeaders("Accept", "Authorization", "Content-Type", "MCP-Protocol-Version"));
        });
        builder.Services.AddSingleton(new MetaWhatsAppClient(new HttpClient(new HttpClientHandler()), Options.Create(options)));
        builder.Services.AddSingleton(new BevatelOtpClient(new HttpClient(), Options.Create(options), NullLogger<BevatelOtpClient>.Instance));
        builder.Services.AddSingleton(new ResendOtpClient(new HttpClient(), Options.Create(options), NullLogger<ResendOtpClient>.Instance));
        builder.Services.AddSingleton(new VaultSandboxClient(new HttpClient(), Options.Create(options)));
        builder.Services.AddSingleton(new WalletSubscriptionSearchClient(new HttpClient(), Options.Create(options)));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 240));
            o.AddPolicy("wallet-subscription-search", ctx => WalletSecurity.IpLimit(ctx, 8));
            o.AddPolicy("wallet-otp-send", ctx => WalletSecurity.IpLimit(ctx, 20));
            o.AddPolicy("wallet-otp-verify", ctx => WalletSecurity.IpLimit(ctx, 40));
        });
        builder.Environment.ContentRootPath = Directory.GetCurrentDirectory();
        await using var app = builder.Build();
        app.UseRouting();
        app.UseCors("wallet-summary");
        app.UseRateLimiter();
        app.MapWalletPages(options);
        app.MapWalletApi();
        app.MapWalletCardVaultApi();
        app.MapWalletPasskeyApi();
        app.MapWalletMcp();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        var phone = "966500000188";
        await using (var account = await db.OpenSessionAsync(phone, default))
        { account.State.Name = "محمد السالم"; await account.SaveAsync(default); }
        var browser = ConversationStore.NewWalletToken();
        var challenge = ConversationStore.NewWalletToken();
        var session = ConversationStore.NewWalletToken();
        var now = DateTimeOffset.UtcNow;
        check(await db.CreateWalletChallengeAsync(challenge, phone, browser, "123456", now, default), "Vault test creates a wallet challenge");
        check(await db.VerifyWalletChallengeAsync(challenge, browser, "123456", session, now, default), "Vault test mints a wallet session");
        var csrf = ConversationStore.WalletMac(session, "wallet-csrf");
        var authenticator = new SoftWebAuthn();
        const string webOrigin = "https://wallet.repay.sa";

        using (var status = WalletGet("/api/wallet/vault/status", session))
        using (var response = await client.SendAsync(status))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"storesCvv\":false") && body.Contains("\"enabled\":true"), "Vault status is enabled and never stores CVV");
        }

        using (var cvv = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = Pan, expiryMonth = 12, expiryYear = 2030, cvv = "123" }))
        using (var response = await client.SendAsync(cvv))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest, "Add-card rejects a CVV field");
            check(!body.Contains(Pan) && !body.Contains("123"), "Rejected CVV response does not echo card data");
        }

        string cardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = Pan, expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"last4\":\"0002\"") && body.Contains("\"brand\":\"Visa\"") && body.Contains("\"agentEnabled\":false"), "Add-card stores a real card and returns masked metadata");
            check(!body.Contains(Pan), "Add-card response never returns PAN");
            cardId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
        }

        using (var duplicate = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = Pan, expiry = "12/30" }))
        using (var response = await client.SendAsync(duplicate))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.Conflict && body.Contains("card_already_registered") && !body.Contains(Pan), "Same user cannot save a card number that is already registered");
        }

        using (var spaced = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = "4000 0000 0000 0002", expiry = "12/30" }))
        using (var response = await client.SendAsync(spaced))
            check(response.StatusCode == HttpStatusCode.Conflict, "Normalized card numbers share one fingerprint");

        string savedFingerprint;
        await using (var verify = new Npgsql.NpgsqlConnection(pg))
        {
            await verify.OpenAsync();
            await using var clear = verify.CreateCommand();
            clear.CommandText = "UPDATE repay_wallet_vault_cards SET fingerprint=NULL WHERE id=@id";
            clear.Parameters.AddWithValue("id", cardId);
            check(await clear.ExecuteNonQueryAsync() == 1, "Existing card fingerprint can be cleared for backfill");
        }
        var backfillEnv = new TestEnvironment { ContentRootPath = Path.GetTempPath() };
        var backfillStore = new ConversationStore(Options.Create(new RePayOptions { DatabaseConnectionString = pg, WalletCardVaultKey = key }), backfillEnv);
        await backfillStore.InitializeWalletAsync();
        await using (var verify = new Npgsql.NpgsqlConnection(pg))
        {
            await verify.OpenAsync();
            await using var read = verify.CreateCommand();
            read.CommandText = "SELECT fingerprint FROM repay_wallet_vault_cards WHERE id=@id";
            read.Parameters.AddWithValue("id", cardId);
            savedFingerprint = (string)(await read.ExecuteScalarAsync())!;
            check(savedFingerprint is { Length: 64 }, "Startup backfill writes a fingerprint for an existing card");
        }
        using (var afterBackfill = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = Pan, expiry = "12/30" }))
        using (var response = await client.SendAsync(afterBackfill))
            check(response.StatusCode == HttpStatusCode.Conflict, "Backfilled fingerprint still blocks the same card number");

        var raceA = client.SendAsync(WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanRace, expiry = "12/30" }));
        var raceB = client.SendAsync(WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanRace, expiry = "12/30" }));
        using var raceFirst = await raceA;
        using var raceSecond = await raceB;
        var raceCodes = new[] { raceFirst.StatusCode, raceSecond.StatusCode };
        check(raceCodes.Count(code => code == HttpStatusCode.OK) == 1 && raceCodes.Count(code => code == HttpStatusCode.Conflict) == 1, "Concurrent saves of one card number keep a single winner");
        var raceWinner = raceFirst.StatusCode == HttpStatusCode.OK ? raceFirst : raceSecond;
        var raceCardId = JsonDocument.Parse(await raceWinner.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        using (var dropRace = WalletDelete("/api/wallet/vault/cards/" + raceCardId, session, csrf))
        using (var response = await client.SendAsync(dropRace))
            check(response.StatusCode == HttpStatusCode.NoContent, "Race winner card can be deleted");

        using (var list = WalletGet("/api/wallet/vault/cards", session))
        using (var response = await client.SendAsync(list))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains(cardId) && body.Contains("\"agentEnabled\":false") && !body.Contains(Pan), "Card list returns masked metadata only");
        }
        using (var noCsrf = WalletPatch("/api/wallet/vault/cards/" + cardId, session, csrf: null, new { agentEnabled = true }))
        using (var response = await client.SendAsync(noCsrf))
            check(response.StatusCode == HttpStatusCode.Forbidden, "Agent purchase toggle requires CSRF");

        string grant;
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/wallet/passkeys/register/options"))
        {
            preflight.Headers.Host = "repay-whatsapp-gateway-xtnyng.tarout.app";
            preflight.Headers.TryAddWithoutValidation("Origin", webOrigin);
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "authorization,content-type,x-csrf-token");
            using var response = await client.SendAsync(preflight);
            check(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowed) && allowed.Single() == webOrigin, "CORS allows passkey registration from the wallet origin");
        }

        using (var grantReq = WalletPost("/api/wallet/vault/agent-grant", session, csrf, new { }))
        using (var response = await client.SendAsync(grantReq))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode, "Wallet can mint an MCP agent grant");
            grant = JsonDocument.Parse(body).RootElement.GetProperty("grant").GetString()!;
        }

        using (var initialized = await Mcp(client, grant, "initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "Grok", version = "1" } }))
            check(initialized.IsSuccessStatusCode, "MCP initialize records the client name");

        using (var listed = await Mcp(client, grant, "tools/list", new { }))
        {
            var body = await listed.Content.ReadAsStringAsync();
            check(listed.IsSuccessStatusCode && body.Contains("repay_pay") && body.Contains("list_saved_cards") && body.Contains("get_payment_status") && !body.Contains("search_products") && body.Contains("productUrl") && body.Contains("checkoutUrl"), "MCP registers checkout and product-URL payment tools, not product search");
            var tools = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("tools");
            foreach (var tool in tools.EnumerateArray())
            {
                var name = tool.GetProperty("name").GetString();
                var hints = tool.GetProperty("annotations");
                check(hints.GetProperty("readOnlyHint").GetBoolean() == (name != "repay_pay")
                    && hints.GetProperty("destructiveHint").GetBoolean() == (name == "repay_pay")
                    && hints.GetProperty("openWorldHint").GetBoolean() == (name == "repay_pay"),
                    "MCP safety annotations match " + name);
            }
            check(body.Contains("ui://repay/add-card") && body.Contains("ui://repay/confirm-payment") && body.Contains("ui://repay/payment-status") && body.Contains("openai/outputTemplate") && body.Contains("openai/widgetAccessible"), "MCP tools declare UI resource metadata");
        }

        using (var productOnly = await McpCall(client, grant, "repay_pay", new { productUrl = merchantAddress + "/product", amountMinor = 100, currency = "SAR" }))
        {
            var body = await productOnly.Content.ReadAsStringAsync();
            check(!body.Contains("checkout_required") && !body.Contains(Pan), "MCP accepts a product URL as the cart-building fallback");
        }
        using (var insecure = await McpCall(client, grant, "repay_pay", new { checkoutUrl = "http://checkout.merchant-shop.com/pay", merchantHost = "checkout.merchant-shop.com", amountMinor = 100, currency = "SAR" }))
        {
            var body = await insecure.Content.ReadAsStringAsync();
            check(body.Contains("invalid_checkout") && !body.Contains("/approval/") && !body.Contains("merchant_integration_required"), "A non-HTTPS checkout URL is rejected before any payment action");
        }
        using (var spoof = await McpCall(client, grant, "repay_pay", new { checkoutUrl = "https://checkout.merchant-shop.com/pay", merchantHost = "other.merchant-shop.com", amountMinor = 100, currency = "SAR" }))
            check((await spoof.Content.ReadAsStringAsync()).Contains("invalid_merchant"), "Checkout host cannot be substituted by the agent");
        using (var search = await McpCall(client, grant, "search_products", new { query = "test" }))
            check((await search.Content.ReadAsStringAsync()).Contains("unknown_tool"), "Product search is no longer a callable MCP capability");
        check(!WalletCardVaultRules.IsTrustedPaymentCheckout("https://checkout.merchant-shop.com/pay", "checkout.merchant-shop.com", [])
            && WalletCardVaultRules.IsTrustedPaymentCheckout("https://checkout.merchant-shop.com/pay", "checkout.merchant-shop.com", ["checkout.merchant-shop.com"])
            && !WalletCardVaultRules.IsTrustedPaymentCheckout("https://other.merchant-shop.com/pay", "other.merchant-shop.com", ["checkout.merchant-shop.com"])
            && !WalletCardVaultRules.IsTrustedPaymentCheckout("https://checkout.merchant-shop.com:8443/pay", "checkout.merchant-shop.com", [])
            && !WalletCardVaultRules.IsTrustedPaymentCheckout("https://sub.checkout.merchant-shop.com/pay", "checkout.merchant-shop.com", [])
            && !WalletCardVaultRules.IsTrustedPaymentCheckout("http://checkout.merchant-shop.com/pay", "checkout.merchant-shop.com", [])
            && !WalletCardVaultRules.IsTrustedPaymentHostShape("127.0.0.1"), "An empty checkout host list disables live payment; configured exact merchant hosts are required");

        using (var unreviewed = await McpCall(client, grant, "repay_pay", new { checkoutUrl = "https://merchant-shop.com/pay", amountMinor = 100, currency = "SAR" }))
        {
            var body = await unreviewed.Content.ReadAsStringAsync();
            check(body.Contains("merchant_integration_required") && !body.Contains("/approval/"), "An unreviewed real checkout never creates a payment approval");
        }
        var requestJson = JsonSerializer.Serialize(new
        {
            messageType = "CReq", messageVersion = "2.2.0", threeDSServerTransID = "a51430f1-5a23-4d4a-8345-fd38d278ec1a",
            acsTransID = "ea7bbc3d-2f37-4c89-8a11-a4162c028071", challengeWindowSize = "05"
        });
        var creq = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(requestJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var acsFields = new Dictionary<string, string> { ["creq"] = creq };
        var issuer = "acs.bank-example.com";
        var validLaunch = new BankChallengeLaunch("POST", "https://" + issuer + "/challenge", acsFields);
        check(LiveCheckoutPolicy.IsApprovedBankLaunch(validLaunch, [issuer])
            && !LiveCheckoutPolicy.IsApprovedBankLaunch(validLaunch, [])
            && !LiveCheckoutPolicy.IsApprovedBankLaunch(validLaunch with { Method = "GET" }, [issuer])
            && !LiveCheckoutPolicy.IsApprovedBankLaunch(validLaunch with { Url = "https://evil.example.com/challenge" }, [issuer])
            && !LiveCheckoutPolicy.IsApprovedBankLaunch(validLaunch with { Fields = new Dictionary<string, string> { ["creq"] = creq, ["otp"] = "000000" } }, [issuer]),
            "Live bank launcher accepts only the configured exact issuer and understood 3DS request protocol fields");
        const string paidReceipt = """{"orderId":"order-test-1","paymentStatus":"paid","amountMinor":9950,"currency":"SAR"}""";
        check(LiveCheckoutPolicy.IsVerifiedReceipt(paidReceipt, 9950, "SAR")
            && !LiveCheckoutPolicy.IsVerifiedReceipt(paidReceipt, 9000, "SAR")
            && !LiveCheckoutPolicy.IsVerifiedReceipt(paidReceipt.Replace("paid", "authorized"), 9950, "SAR")
            && !LiveCheckoutPolicy.IsVerifiedReceipt("<h1>Thank you</h1>", 9950, "SAR"),
            "Live receipt requires a paid order with the exact authorized amount and currency; thank-you text alone is not success");

        using (var resources = await Mcp(client, grant, "resources/list", new { }))
        {
            var body = await resources.Content.ReadAsStringAsync();
            check(resources.IsSuccessStatusCode && body.Contains("ui://repay/add-card") && body.Contains("text/html;profile=mcp-app"), "MCP resources/list exposes the payment widgets");
        }
        using (var resource = await Mcp(client, grant, "resources/read", new { uri = "ui://repay/confirm-payment" }))
        {
            var body = await resource.Content.ReadAsStringAsync();
            check(resource.IsSuccessStatusCode && body.Contains("text/html;profile=mcp-app") && body.Contains("ui/open-link") && body.Contains("wallet.repay.sa") && body.Contains("تأكيد عملية الدفع"), "MCP resources/read returns the confirm-payment widget");
        }

        using (var hidden = await McpCall(client, grant, "list_saved_cards", new { }))
        {
            var body = await hidden.Content.ReadAsStringAsync();
            check(body.Contains("agent_purchase_disabled") && body.Contains("/cards/") && !body.Contains("addCardUrl") && !body.Contains(Pan), "MCP list_saved_cards hides cards until agent purchase is enabled");
        }
        using (var blocked = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 24900, currency = "SAR", cardId, merchantName = "Test Shop" }))
        {
            var body = await blocked.Content.ReadAsStringAsync();
            check(body.Contains("agent_purchase_disabled") && body.Contains("الشراء عبر الوكيل") && body.Contains("https://wallet.repay.sa/cards/") && !body.Contains("addCardUrl") && !body.Contains("pending"), "repay_pay refuses a card until the customer enables agent purchase");
        }
        using (var enable = WalletPatch("/api/wallet/vault/cards/" + cardId, session, csrf, new { agentEnabled = true }))
        using (var response = await client.SendAsync(enable))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"agentEnabled\":true") && !body.Contains(Pan), "Owner can enable agent purchase on a saved card");
        }

        using (var cards = await McpCall(client, grant, "list_saved_cards", new { }))
        {
            var body = await cards.Content.ReadAsStringAsync();
            var cardList = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("structuredContent");
            var listedCards = cardList.GetProperty("cards");
            check(cardList.GetProperty("defaultCardId").GetString() == cardId, "MCP identifies the enabled primary card");
            check(body.Contains("0002") && !body.Contains(Pan) && !body.Contains("expiry") && !body.Contains("12/30") && !body.Contains("addCardUrl") && listedCards[0].EnumerateObject().All(p => p.Name is "id" or "brand" or "last4"), "MCP list_saved_cards returns id, brand, and last4 only");
        }

        using (var leak = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 24900, currency = "SAR", cardId, number = Pan }))
        {
            var body = await leak.Content.ReadAsStringAsync();
            check(body.Contains("card_data_rejected") && !body.Contains(Pan), "MCP rejects card data in tool arguments");
        }

        using (var sensitive = await McpCall(client, grant, "repay_pay", new { password = "demo-only-test", otp = "000000", shippingAddress = "demo-only-street" }))
        {
            var body = await sensitive.Content.ReadAsStringAsync();
            check(body.Contains("personal_data_rejected") && !body.Contains("demo-only-test") && !body.Contains("demo-only-street"), "MCP rejects explicitly named personal details and credentials");
        }

        string requestId, quoteVersion, merchantId;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 24900, currency = "SAR", merchantName = "Test Shop", productName = "Blue mug" }))
        {
            var body = await pay.Content.ReadAsStringAsync();
            check(pay.IsSuccessStatusCode && body.Contains("pending") && body.Contains("/approval/") && !body.Contains(Pan), "MCP repay_pay returns pending approval without card data");
            var structured = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("structuredContent");
            requestId = structured.GetProperty("requestId").GetString()!;
            check(structured.GetProperty("approvalUrl").GetString()!.Contains("/approval/" + requestId), "MCP returns the existing approval page URL");
        }

        using (var quote = WalletGet("/api/wallet/approvals/" + requestId, session))
        using (var response = await client.SendAsync(quote))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"status\":\"pending\"") && body.Contains("0002") && !body.Contains(Pan), "Existing approval page can load the pending vault payment");
            var parsed = JsonDocument.Parse(body).RootElement;
            quoteVersion = parsed.GetProperty("quoteVersion").GetString()!;
            merchantId = parsed.GetProperty("merchantId").GetString()!;
            check(parsed.GetProperty("agentName").GetString() == "Grok" && parsed.GetProperty("productName").GetString() == "Blue mug" && parsed.GetProperty("passkeyRegistered").GetBoolean() == false && parsed.GetProperty("cardId").GetString() == cardId && parsed.GetProperty("last4").GetString() == "0002", "Approval details include agent name, product name, current card, and passkey registration state");
        }

        using (var missing = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve" }))
        using (var response = await client.SendAsync(missing))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("webauthn_required"), "Approve without a passkey assertion is rejected");
        }

        await RegisterPasskey(client, session, csrf, authenticator, webOrigin, check);

        using (var registered = WalletGet("/api/wallet/approvals/" + requestId, session))
        using (var response = await client.SendAsync(registered))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(parsed.GetProperty("passkeyRegistered").GetBoolean(), "Approval details report a registered passkey");
        }

        var wrong = await AssertionFor(client, session, csrf, requestId, authenticator, webOrigin, challengeOverride: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        using (var badChallenge = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", webauthn = wrong }))
        using (var response = await client.SendAsync(badChallenge))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("webauthn_invalid"), "Approve rejects an assertion for the wrong challenge");
        }

        using (var optionsReq = WalletPost("/api/wallet/approvals/" + requestId + "/assertion-options", session, csrf, new { }))
        using (var response = await client.SendAsync(optionsReq))
            check(response.IsSuccessStatusCode, "A fresh assertion challenge can be issued after a failed attempt");
        await using (var expire = new Npgsql.NpgsqlConnection(pg))
        {
            await expire.OpenAsync();
            await using var cmd = expire.CreateCommand();
            cmd.CommandText = "UPDATE repay_wallet_webauthn_challenges SET expires_at=@past WHERE approval_id=@id AND consumed=0";
            cmd.Parameters.AddWithValue("past", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
            cmd.Parameters.AddWithValue("id", requestId);
            await cmd.ExecuteNonQueryAsync();
        }
        var expiredAssertion = authenticator.CreateAssertion("""{"challenge":"unused","rpId":"wallet.repay.sa"}""", webOrigin);
        using (var expired = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", webauthn = expiredAssertion }))
        using (var response = await client.SendAsync(expired))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("webauthn_invalid"), "Approve rejects an expired passkey challenge");
        }

        var reusable = await AssertionFor(client, session, csrf, requestId, authenticator, webOrigin);
        using (var firstUse = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 1, currency = "SAR", quoteVersion, decision = "approve", webauthn = reusable }))
        using (var response = await client.SendAsync(firstUse))
            check(response.StatusCode == HttpStatusCode.Conflict, "A verified assertion still cannot approve a mismatched quote");
        using (var reused = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", webauthn = reusable }))
        using (var response = await client.SendAsync(reused))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("webauthn_invalid"), "Approve rejects a reused passkey assertion");
        }

        var assertion = await AssertionFor(client, session, csrf, requestId, authenticator, webOrigin);
        using (var missingCvv = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", webauthn = assertion }))
        using (var response = await client.SendAsync(missingCvv))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_cvv") && !body.Contains(Pan), "Approve without a CVV is rejected");
        }
        assertion = await AssertionFor(client, session, csrf, requestId, authenticator, webOrigin);
        using (var shortCvv = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", cvv = "12", webauthn = assertion }))
        using (var response = await client.SendAsync(shortCvv))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_cvv") && !body.Contains("\"12\""), "Approve rejects a CVV that is not 3 digits for this card");
        }
        assertion = await AssertionFor(client, session, csrf, requestId, authenticator, webOrigin);
        using (var approve = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve", cvv = "123", webauthn = assertion }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("filled") && !body.Contains(Pan), "Approve fills merchant checkout and returns status only");
        }

        check(merchant.ReceivedPan == Pan && merchant.Completed, "Merchant checkout received the card from the vault filler");

        using (var replay = WalletPost("/api/wallet/approvals/" + requestId + "/decision", session, csrf, new { merchantId, amountMinor = 24900, currency = "SAR", quoteVersion, decision = "approve" }))
        using (var response = await client.SendAsync(replay))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("filled") && merchant.Submits == 1, "Retrying a completed approval returns the same fill and does not submit again");
        }

        using (var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId }))
        {
            var body = await statusPay.Content.ReadAsStringAsync();
            check(body.Contains("filled") && body.Contains("pay_") && !body.Contains(Pan), "MCP payment status returns reference without PAN");
        }

        string denyPayId, denyVersion, denyMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 1200, currency = "SAR", cardId, merchantName = "Deny Shop" }))
            denyPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + denyPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            denyVersion = parsed.GetProperty("quoteVersion").GetString()!;
            denyMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var deny = WalletPost("/api/wallet/approvals/" + denyPayId + "/decision", session, csrf, new { merchantId = denyMerchant, amountMinor = 1200, currency = "SAR", quoteVersion = denyVersion, decision = "deny" }))
        using (var response = await client.SendAsync(deny))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("denied"), "Deny does not require a passkey assertion");
        }
        using (var deniedStatus = await McpCall(client, grant, "get_payment_status", new { requestId = denyPayId }))
        {
            var body = await deniedStatus.Content.ReadAsStringAsync();
            check(body.Contains("\"status\":\"denied\"") && body.Contains("customer_denied") && !body.Contains("\"status\":\"failed\""), "Customer denial is stored and returned as customer_denied");
        }

        string emptyPayId, emptyVersion, emptyMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/empty", amountMinor = 100, currency = "SAR", cardId, merchantName = "Example Domain" }))
            emptyPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + emptyPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            emptyVersion = parsed.GetProperty("quoteVersion").GetString()!;
            emptyMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var approveEmpty = WalletPost("/api/wallet/approvals/" + emptyPayId + "/decision", session, csrf, new { merchantId = emptyMerchant, amountMinor = 100, currency = "SAR", quoteVersion = emptyVersion, decision = "approve", cvv = "123", webauthn = await AssertionFor(client, session, csrf, emptyPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approveEmpty))
            check(response.IsSuccessStatusCode, "Approve against a page with no checkout form returns a payment status");
        using (var emptyStatus = await McpCall(client, grant, "get_payment_status", new { requestId = emptyPayId }))
        {
            var body = await emptyStatus.Content.ReadAsStringAsync();
            check(body.Contains("\"status\":\"failed\"") && body.Contains("checkout_form_not_found"), "A page with no checkout form fails with checkout_form_not_found");
        }

        merchant.SearchSubmits = 0;
        string productPayId, productVersion, productMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/product", amountMinor = 100, currency = "SAR", cardId, merchantName = "Product Page" }))
            productPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + productPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            productVersion = parsed.GetProperty("quoteVersion").GetString()!;
            productMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var approveProduct = WalletPost("/api/wallet/approvals/" + productPayId + "/decision", session, csrf, new { merchantId = productMerchant, amountMinor = 100, currency = "SAR", quoteVersion = productVersion, decision = "approve", cvv = "123", webauthn = await AssertionFor(client, session, csrf, productPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approveProduct))
            check(response.IsSuccessStatusCode, "Approve against a product page returns a payment status");
        using (var productStatus = await McpCall(client, grant, "get_payment_status", new { requestId = productPayId }))
        {
            var body = await productStatus.Content.ReadAsStringAsync();
            check(body.Contains("\"status\":\"failed\"") && body.Contains("checkout_form_not_found") && merchant.SearchSubmits == 0, "A product page with a search form and success text fails with checkout_form_not_found and clicks nothing");
        }

        string deleteCardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanDelete, expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode, "A second card can be saved for deletion checks");
            deleteCardId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
        }
        await EnableAgentCard(client, session, csrf, deleteCardId, check);

        string switchPayId, switchVersion, switchMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 1600, currency = "SAR", cardId, merchantName = "Switch Shop" }))
            switchPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + switchPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            switchVersion = parsed.GetProperty("quoteVersion").GetString()!;
            switchMerchant = parsed.GetProperty("merchantId").GetString()!;
            check(parsed.GetProperty("cardId").GetString() == cardId, "Approval starts on the card chosen by the agent");
        }
        using (var foreign = WalletPost("/api/wallet/approvals/" + switchPayId + "/assertion-options", session, csrf, new { cardId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }))
        using (var response = await client.SendAsync(foreign))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("card_not_allowed"), "Assertion options reject a card that is not the customer's");
        }
        using (var foreignDecision = WalletPost("/api/wallet/approvals/" + switchPayId + "/decision", session, csrf, new { merchantId = switchMerchant, amountMinor = 1600, currency = "SAR", quoteVersion = switchVersion, decision = "approve", cardId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }))
        using (var response = await client.SendAsync(foreignDecision))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("card_not_allowed"), "Approve rejects a card that does not belong to the wallet user");
        }
        var boundOptions = await LastAssertionOptions(client, session, csrf, switchPayId, deleteCardId);
        var mismatched = authenticator.CreateAssertion(boundOptions, webOrigin);
        using (var mismatch = WalletPost("/api/wallet/approvals/" + switchPayId + "/decision", session, csrf, new { merchantId = switchMerchant, amountMinor = 1600, currency = "SAR", quoteVersion = switchVersion, decision = "approve", cardId, webauthn = mismatched }))
        using (var response = await client.SendAsync(mismatch))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("webauthn_invalid"), "Approve rejects a card that does not match the bound assertion");
        }
        merchant.Completed = false;
        var switched = await AssertionFor(client, session, csrf, switchPayId, authenticator, webOrigin, cardId: deleteCardId);
        using (var approveSwitch = WalletPost("/api/wallet/approvals/" + switchPayId + "/decision", session, csrf, new { merchantId = switchMerchant, amountMinor = 1600, currency = "SAR", quoteVersion = switchVersion, decision = "approve", cardId = deleteCardId, cvv = "123", webauthn = switched }))
        using (var response = await client.SendAsync(approveSwitch))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("filled") && body.Contains(deleteCardId) && body.Contains("4242") && merchant.ReceivedPan == PanDelete, "Approve uses the card chosen on the approval page");
        }
        using (var switchedQuote = WalletGet("/api/wallet/approvals/" + switchPayId, session))
        using (var response = await client.SendAsync(switchedQuote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(parsed.GetProperty("cardId").GetString() == deleteCardId && parsed.GetProperty("last4").GetString() == "4242", "Approval status reflects the card chosen at approval");
        }

        string pendingId, pendingVersion, pendingMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 1500, currency = "SAR", cardId = deleteCardId, merchantName = "Delete Shop" }))
        {
            var body = await pay.Content.ReadAsStringAsync();
            check(body.Contains("pending"), "MCP can start a payment against the card that will be deleted");
            pendingId = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        }
        using (var quote = WalletGet("/api/wallet/approvals/" + pendingId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            pendingVersion = parsed.GetProperty("quoteVersion").GetString()!;
            pendingMerchant = parsed.GetProperty("merchantId").GetString()!;
        }

        using (var noCsrf = WalletDelete("/api/wallet/vault/cards/" + deleteCardId, session, csrf: null))
        using (var response = await client.SendAsync(noCsrf))
            check(response.StatusCode == HttpStatusCode.Forbidden, "Delete card requires CSRF");

        var otherPhone = "966500000189";
        await using (var account = await db.OpenSessionAsync(otherPhone, default))
        { account.State.Name = "سارة العتيبي"; await account.SaveAsync(default); }
        var otherBrowser = ConversationStore.NewWalletToken();
        var otherChallenge = ConversationStore.NewWalletToken();
        var otherSession = ConversationStore.NewWalletToken();
        check(await db.CreateWalletChallengeAsync(otherChallenge, otherPhone, otherBrowser, "123456", DateTimeOffset.UtcNow, default), "Other account challenge created");
        check(await db.VerifyWalletChallengeAsync(otherChallenge, otherBrowser, "123456", otherSession, DateTimeOffset.UtcNow, default), "Other account session minted");
        var otherCsrf = ConversationStore.WalletMac(otherSession, "wallet-csrf");
        using (var otherDup = WalletPost("/api/wallet/vault/cards", otherSession, otherCsrf, new { cardholderName = "Other User", number = Pan, expiry = "12/30" }))
        using (var response = await client.SendAsync(otherDup))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.Conflict && body.Contains("card_already_registered") && !body.Contains(Pan) && !body.Contains("user"), "Another account cannot register a card number that is already saved");
        }
        using (var foreign = WalletDelete("/api/wallet/vault/cards/" + deleteCardId, otherSession, otherCsrf))
        using (var response = await client.SendAsync(foreign))
            check(response.StatusCode == HttpStatusCode.NotFound, "Delete returns 404 when the card is not the signed-in user's");

        using (var split = SplitDelete("/api/wallet/vault/cards/" + deleteCardId, session, csrf))
        using (var response = await client.SendAsync(split))
            check(response.StatusCode == HttpStatusCode.NoContent, "Split frontend can delete its own card with Bearer, Origin, and CSRF");

        await using (var verify = new Npgsql.NpgsqlConnection(pg))
        {
            await verify.OpenAsync();
            await using var cmd = verify.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM repay_wallet_vault_cards WHERE id=@id";
            cmd.Parameters.AddWithValue("id", deleteCardId);
            check(Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0, "Delete removes the encrypted card row and wrapped data key");
        }

        using (var list = WalletGet("/api/wallet/vault/cards", session))
        using (var response = await client.SendAsync(list))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(!body.Contains(deleteCardId), "Deleted card is gone from the wallet card list");
        }
        using (var cards = await McpCall(client, grant, "list_saved_cards", new { }))
        {
            var body = await cards.Content.ReadAsStringAsync();
            check(!body.Contains(deleteCardId), "Deleted card is gone from MCP list_saved_cards");
        }
        using (var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId = pendingId }))
        {
            var body = await statusPay.Content.ReadAsStringAsync();
            check(body.Contains("denied") && !body.Contains("\"status\":\"pending\""), "Deleting a card invalidates its pending MCP payment");
        }
        using (var approve = WalletPost("/api/wallet/approvals/" + pendingId + "/decision", session, csrf, new { merchantId = pendingMerchant, amountMinor = 1500, currency = "SAR", quoteVersion = pendingVersion, decision = "approve" }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("denied") && body.Contains("card_removed") && !body.Contains("filled"), "Pending approval cannot be accepted after its card is deleted");
        }

        using (var missing = WalletDelete("/api/wallet/vault/cards/" + deleteCardId, session, csrf))
        using (var response = await client.SendAsync(missing))
            check(response.StatusCode == HttpStatusCode.NotFound, "Deleting an already removed card returns 404");
        using (var reuse = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanDelete, expiry = "12/30" }))
        using (var response = await client.SendAsync(reuse))
            check(response.IsSuccessStatusCode, "Deleting a card frees its fingerprint so the number can be saved again");

        string cvvCardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanCvv, expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
            cvvCardId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        await EnableAgentCard(client, session, csrf, cvvCardId, check);
        string cvvPayId, cvvVersion, cvvMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay-cvv", amountMinor = 1800, currency = "SAR", cardId = cvvCardId, merchantName = "CVV Shop" }))
            cvvPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + cvvPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            cvvVersion = parsed.GetProperty("quoteVersion").GetString()!;
            cvvMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        merchant.Completed = false; merchant.ReceivedCvv = "";
        using (var approve = WalletPost("/api/wallet/approvals/" + cvvPayId + "/decision", session, csrf, new { merchantId = cvvMerchant, amountMinor = 1800, currency = "SAR", quoteVersion = cvvVersion, decision = "approve", webauthn = await AssertionFor(client, session, csrf, cvvPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_cvv") && !body.Contains("\"739\"") && !merchant.Completed, "Approve without CVV is rejected before the merchant form is submitted");
        }
        using (var approve = WalletPost("/api/wallet/approvals/" + cvvPayId + "/decision", session, csrf, new { merchantId = cvvMerchant, amountMinor = 1800, currency = "SAR", quoteVersion = cvvVersion, decision = "approve", cvv = "739", webauthn = await AssertionFor(client, session, csrf, cvvPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("filled") && !body.Contains("\"739\"") && merchant.ReceivedCvv == "739", "Approve with CVV fills the security-code field and does not return CVV");
        }

        string amexCardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = "378282246310005", expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
            amexCardId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        await EnableAgentCard(client, session, csrf, amexCardId, check);
        string amexPayId, amexVersion, amexMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay", amountMinor = 1100, currency = "SAR", cardId = amexCardId, merchantName = "Amex Shop" }))
            amexPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + amexPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            amexVersion = parsed.GetProperty("quoteVersion").GetString()!;
            amexMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var approve = WalletPost("/api/wallet/approvals/" + amexPayId + "/decision", session, csrf, new { merchantId = amexMerchant, amountMinor = 1100, currency = "SAR", quoteVersion = amexVersion, decision = "approve", cvv = "123", webauthn = await AssertionFor(client, session, csrf, amexPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_cvv"), "Amex approval requires a 4-digit CVV");
        }

        string otpCardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanOtp, expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
            otpCardId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        await EnableAgentCard(client, session, csrf, otpCardId, check);
        string otpPayId, otpVersion, otpMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay-otp", amountMinor = 1900, currency = "SAR", cardId = otpCardId, merchantName = "OTP Shop" }))
            otpPayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + otpPayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            otpVersion = parsed.GetProperty("quoteVersion").GetString()!;
            otpMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var approve = WalletPost("/api/wallet/approvals/" + otpPayId + "/decision", session, csrf, new { merchantId = otpMerchant, amountMinor = 1900, currency = "SAR", quoteVersion = otpVersion, decision = "approve", cvv = "123", webauthn = await AssertionFor(client, session, csrf, otpPayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("needs_customer_action") && body.Contains("/bank-challenge?token=") && body.Contains("/approval/" + otpPayId + "/verify/") && !body.Contains(Pan), "Bank challenge sets needs_customer_action, a tokenized launcher, and the wallet fallback URL");
        }
        using (var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId = otpPayId }))
        {
            var body = await statusPay.Content.ReadAsStringAsync();
            check(body.Contains("needs_customer_action") && body.Contains("send actionUrl to the customer in the chat so they can complete their bank's verification") && body.Contains("/verify/") && !body.Contains(Pan) && !body.Contains("482913"), "MCP status tells the agent to send actionUrl to the customer");
        }
        string launcher;
        using (var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId = otpPayId }))
            launcher = JsonDocument.Parse(await statusPay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("actionUrl").GetString()!;
        var launcherPath = new Uri(launcher).PathAndQuery;
        using (var open = new HttpRequestMessage(HttpMethod.Get, launcherPath))
        using (var response = await client.SendAsync(open))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect && !body.Contains(Pan) && !body.Contains("\"739\"") && !body.Contains("value=\"739\""), "Bank launcher opens from the chat link without a wallet cookie");
        }
        using (var replayLaunch = new HttpRequestMessage(HttpMethod.Get, launcherPath))
        using (var response = await client.SendAsync(replayLaunch))
            check(response.StatusCode == HttpStatusCode.Conflict, "Bank launcher link is single-use");

        using (var challengeRead = WalletGet("/api/wallet/approvals/" + otpPayId + "/challenge", session))
        using (var response = await client.SendAsync(challengeRead))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("fields") && !body.Contains(Pan) && !body.Contains("\"739\"") && !body.Contains("value=\"739\""), "Challenge read returns prompt and fields without card data");
        }
        using (var noCsrf = new HttpRequestMessage(HttpMethod.Post, "/api/wallet/approvals/" + otpPayId + "/challenge"))
        {
            noCsrf.Headers.Host = "wallet.repay.sa";
            noCsrf.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
            noCsrf.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
            noCsrf.Content = JsonContent.Create(new { code = "482913" });
            using var response = await client.SendAsync(noCsrf);
            check(response.StatusCode == HttpStatusCode.Forbidden, "Challenge submit requires CSRF");
        }
        using (var submit = WalletPost("/api/wallet/approvals/" + otpPayId + "/challenge", session, csrf, new { code = "482913" }))
        using (var response = await client.SendAsync(submit))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("filled") && merchant.ChallengeCode == "482913" && !body.Contains("482913") && !body.Contains(Pan), "Challenge submit completes payment and returns status only");
        }
        using (var replay = WalletPost("/api/wallet/approvals/" + otpPayId + "/challenge", session, csrf, new { code = "482913" }))
        using (var response = await client.SendAsync(replay))
            check(response.StatusCode == HttpStatusCode.Conflict, "Challenge submit is single-use");

        merchant.Completed = false;
        string threeCardId;
        using (var save = WalletPost("/api/wallet/vault/cards", session, csrf, new { cardholderName = "Test User", number = PanThree, expiry = "12/30" }))
        using (var response = await client.SendAsync(save))
            threeCardId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        await EnableAgentCard(client, session, csrf, threeCardId, check);
        string threePayId, threeVersion, threeMerchant;
        using (var pay = await McpCall(client, grant, "repay_pay", new { merchantHost = "127.0.0.1", checkoutUrl = merchantAddress + "/pay-3ds", amountMinor = 2100, currency = "SAR", cardId = threeCardId, merchantName = "ACS Shop" }))
            threePayId = JsonDocument.Parse(await pay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("requestId").GetString()!;
        using (var quote = WalletGet("/api/wallet/approvals/" + threePayId, session))
        using (var response = await client.SendAsync(quote))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            threeVersion = parsed.GetProperty("quoteVersion").GetString()!;
            threeMerchant = parsed.GetProperty("merchantId").GetString()!;
        }
        using (var approve = WalletPost("/api/wallet/approvals/" + threePayId + "/decision", session, csrf, new { merchantId = threeMerchant, amountMinor = 2100, currency = "SAR", quoteVersion = threeVersion, decision = "approve", cvv = "123", webauthn = await AssertionFor(client, session, csrf, threePayId, authenticator, webOrigin) }))
        using (var response = await client.SendAsync(approve))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(body.Contains("needs_customer_action") && body.Contains("bank-challenge?token="), "3DS challenge returns a shareable launcher URL");
        }
        string threeLaunch;
        using (var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId = threePayId }))
            threeLaunch = JsonDocument.Parse(await statusPay.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("actionUrl").GetString()!;
        using (var open = new HttpRequestMessage(HttpMethod.Get, new Uri(threeLaunch).PathAndQuery))
        using (var response = await client.SendAsync(open))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("creq") && body.Contains("test-creq") && !body.Contains(Pan), "3DS launcher returns the ACS form without card data");
        }
        using (var acs = new HttpRequestMessage(HttpMethod.Post, merchantAddress + "/acs"))
        using (var response = await client.SendAsync(acs))
            check(response.IsSuccessStatusCode, "Test bank marks the challenge complete");
        var filled = false;
        var lastStatus = "";
        for (var i = 0; i < 20 && !filled; i++)
        {
            await Task.Delay(500);
            using var statusPay = await McpCall(client, grant, "get_payment_status", new { requestId = threePayId });
            lastStatus = await statusPay.Content.ReadAsStringAsync();
            filled = lastStatus.Contains("\"status\":\"filled\"");
        }
        check(filled, "Headless session detects bank challenge completion and marks the payment filled");

        using (var anonymous = new HttpRequestMessage(HttpMethod.Get, "/api/wallet/payments"))
        {
            anonymous.Headers.Host = "wallet.repay.sa";
            using var response = await client.SendAsync(anonymous);
            check(response.StatusCode == HttpStatusCode.Unauthorized, "Payment history requires a wallet session");
        }
        string newestId;
        string nextCursor;
        using (var history = WalletGet("/api/wallet/payments?limit=1", session))
        using (var response = await client.SendAsync(history))
        {
            var body = await response.Content.ReadAsStringAsync();
            var parsed = JsonDocument.Parse(body).RootElement;
            check(response.IsSuccessStatusCode && parsed.GetProperty("payments").GetArrayLength() == 1 && parsed.GetProperty("nextCursor").GetString() is { Length: > 0 }, "Payment history returns the newest payment and a cursor");
            var payment = parsed.GetProperty("payments")[0];
            newestId = payment.GetProperty("id").GetString()!;
            nextCursor = parsed.GetProperty("nextCursor").GetString()!;
            check(payment.TryGetProperty("createdAt", out _) && payment.TryGetProperty("updatedAt", out _) && payment.TryGetProperty("status", out _) && payment.TryGetProperty("merchantName", out _) && payment.TryGetProperty("amountMinor", out _) && payment.TryGetProperty("cardBrand", out _) && payment.TryGetProperty("cardLast4", out _) && payment.TryGetProperty("agentVerified", out _) && !body.Contains(Pan) && !body.Contains("expiry") && !body.Contains("expiryMonth"), "Payment history returns masked card fields and no expiry or PAN");
        }
        using (var next = WalletGet("/api/wallet/payments?limit=1&cursor=" + Uri.EscapeDataString(nextCursor), session))
        using (var response = await client.SendAsync(next))
        {
            var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(response.IsSuccessStatusCode && parsed.GetProperty("payments")[0].GetProperty("id").GetString() != newestId, "Payment history cursor returns the next older payment");
        }
        using (var detail = WalletGet("/api/wallet/payments/" + requestId, session))
        using (var response = await client.SendAsync(detail))
        {
            var body = await response.Content.ReadAsStringAsync();
            var payment = JsonDocument.Parse(body).RootElement;
            check(response.IsSuccessStatusCode && payment.GetProperty("status").GetString() == "filled" && payment.GetProperty("paymentReference").GetString()!.StartsWith("pay_") && payment.GetProperty("approvalUrl").ValueKind == JsonValueKind.Null && !body.Contains(Pan) && !body.Contains("12/30"), "Payment detail returns a filled payment without card secrets");
        }
        using (var denied = WalletGet("/api/wallet/payments/" + denyPayId, session))
        using (var response = await client.SendAsync(denied))
        {
            var payment = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(response.IsSuccessStatusCode && payment.GetProperty("status").GetString() == "denied" && payment.GetProperty("failureReason").GetString() == "customer_denied" && payment.GetProperty("failureReasonLabel").GetProperty("ar").GetString() == "رفض المستخدم الموافقة" && payment.GetProperty("failureReasonLabel").GetProperty("en").GetString() == "The user declined the approval", "Payment detail returns the denial reason and Arabic and English labels");
        }
        using (var other = WalletGet("/api/wallet/payments/" + requestId, otherSession))
        using (var response = await client.SendAsync(other))
            check(response.StatusCode == HttpStatusCode.NotFound, "Another account cannot read a payment");
        using (var otherList = WalletGet("/api/wallet/payments", otherSession))
        using (var response = await client.SendAsync(otherList))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && !body.Contains(requestId) && !body.Contains(denyPayId), "Another account payment list does not include this owner's payments");
        }
        using (var split = new HttpRequestMessage(HttpMethod.Get, "/api/wallet/payments/" + requestId))
        {
            split.Headers.Host = "repay-whatsapp-gateway-xtnyng.tarout.app";
            split.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
            split.Headers.Authorization = new("Bearer", session);
            using var response = await client.SendAsync(split);
            check(response.IsSuccessStatusCode, "Payment detail works for the split wallet API host");
        }

        using (var listed = WalletGet("/api/wallet/passkeys", session))
        using (var response = await client.SendAsync(listed))
        {
            var body = await response.Content.ReadAsStringAsync();
            var keys = JsonDocument.Parse(body).RootElement;
            check(response.IsSuccessStatusCode && keys.ValueKind == JsonValueKind.Array && keys.GetArrayLength() == 1 && keys[0].GetProperty("id").GetString() == authenticator.CredentialId && keys[0].GetProperty("label").ValueKind == JsonValueKind.Null && keys[0].TryGetProperty("createdAt", out _) && keys[0].TryGetProperty("lastUsedAt", out _), "Passkey list returns the owner's credential with a null label when the AAGUID is unknown");
        }
        using (var noCsrf = WalletDelete("/api/wallet/passkeys/" + authenticator.CredentialId, session, csrf: null))
        using (var response = await client.SendAsync(noCsrf))
            check(response.StatusCode == HttpStatusCode.Forbidden, "Delete passkey requires CSRF");
        using (var last = WalletDelete("/api/wallet/passkeys/" + authenticator.CredentialId, session, csrf))
        using (var response = await client.SendAsync(last))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode == HttpStatusCode.Conflict && body.Contains("last_passkey"), "The last passkey cannot be deleted while approvals require WebAuthn");
        }
        using (var keepExcluded = WalletPost("/api/wallet/passkeys/register/options", session, csrf, new { }))
        using (var response = await client.SendAsync(keepExcluded))
        {
            var excluded = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("excludeCredentials");
            check(response.IsSuccessStatusCode && excluded.GetArrayLength() == 1 && excluded[0].GetProperty("id").GetString() == authenticator.CredentialId, "Registration options exclude the owner's existing credential when replaceExisting is false");
        }
        using (var replaceOptionsEmpty = WalletPost("/api/wallet/passkeys/register/options?replaceExisting=true", session, csrf, new { }))
        using (var response = await client.SendAsync(replaceOptionsEmpty))
        {
            var excluded = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("excludeCredentials");
            check(response.IsSuccessStatusCode && excluded.GetArrayLength() == 0, "Registration options return empty excludeCredentials when replaceExisting is true");
        }
        var iphone = new SoftWebAuthn(Guid.Parse("fbfc3007-154e-4ecc-8c0b-6e020557d7bd"));
        await RegisterPasskey(client, session, csrf, iphone, webOrigin, check);
        using (var labeled = WalletGet("/api/wallet/passkeys", session))
        using (var response = await client.SendAsync(labeled))
        {
            var keys = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            var apple = keys.EnumerateArray().Single(key => key.GetProperty("id").GetString() == iphone.CredentialId);
            check(keys.GetArrayLength() == 2 && apple.GetProperty("label").GetString() == "iPhone", "A known Apple AAGUID is labeled iPhone");
        }
        using (var foreign = WalletDelete("/api/wallet/passkeys/" + iphone.CredentialId, otherSession, otherCsrf))
        using (var response = await client.SendAsync(foreign))
            check(response.StatusCode == HttpStatusCode.NotFound, "Delete returns 404 when the passkey is not the signed-in user's");
        using (var dropApple = WalletDelete("/api/wallet/passkeys/" + iphone.CredentialId, session, csrf))
        using (var response = await client.SendAsync(dropApple))
            check(response.StatusCode == HttpStatusCode.NoContent, "A non-final passkey can be deleted");
        var windows = new SoftWebAuthn(Guid.Parse("08987058-cadc-4b81-b6e1-30de50dcbe96"));
        await RegisterPasskey(client, session, csrf, windows, webOrigin, check);
        var replacement = new SoftWebAuthn(Guid.Parse("fbfc3007-154e-4ecc-8c0b-6e020557d7bd"));
        string replaceOptions;
        using (var optionsReq = WalletPost("/api/wallet/passkeys/register/options?replaceExisting=true", session, csrf, new { }))
        using (var response = await client.SendAsync(optionsReq))
        {
            replaceOptions = await response.Content.ReadAsStringAsync();
            var parsed = JsonDocument.Parse(replaceOptions).RootElement;
            check(response.IsSuccessStatusCode && parsed.GetProperty("user").GetProperty("name").GetString() == "966500000188" && parsed.GetProperty("user").GetProperty("displayName").GetString() == "RePay" && parsed.GetProperty("excludeCredentials").GetArrayLength() == 0, "Passkey registration options use the owner phone and RePay display name");
        }
        using (var verify = WalletPost("/api/wallet/passkeys/register/verify", session, csrf, new { credential = replacement.CreateCredential(replaceOptions, webOrigin) }))
        using (var response = await client.SendAsync(verify))
            check(response.IsSuccessStatusCode, "Replacement passkey registration verifies");
        using (var afterReplace = WalletGet("/api/wallet/passkeys", session))
        using (var response = await client.SendAsync(afterReplace))
        {
            var ids = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().Select(key => key.GetProperty("id").GetString()).ToHashSet();
            check(ids.Contains(replacement.CredentialId) && ids.Contains(windows.CredentialId) && ids.Contains(authenticator.CredentialId) && !ids.Contains(iphone.CredentialId), "replaceExisting removes other credentials on the same known platform and keeps a different platform");
        }
        var unknownReplacement = new SoftWebAuthn();
        string unknownOptions;
        using (var optionsReq = WalletPost("/api/wallet/passkeys/register/options", session, csrf, new { replaceExisting = true }))
        using (var response = await client.SendAsync(optionsReq))
            unknownOptions = await response.Content.ReadAsStringAsync();
        using (var verify = WalletPost("/api/wallet/passkeys/register/verify", session, csrf, new { credential = unknownReplacement.CreateCredential(unknownOptions, webOrigin) }))
        using (var response = await client.SendAsync(verify))
            check(response.IsSuccessStatusCode, "Replacement registration with an unknown platform verifies");
        using (var afterUnknown = WalletGet("/api/wallet/passkeys", session))
        using (var response = await client.SendAsync(afterUnknown))
        {
            var keys = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(keys.GetArrayLength() == 1 && keys[0].GetProperty("id").GetString() == unknownReplacement.CredentialId, "replaceExisting deletes every other credential when the new platform cannot be determined");
        }
        await using (var audit = new Npgsql.NpgsqlConnection(pg))
        {
            await audit.OpenAsync();
            await using var cmd = audit.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FILTER (WHERE action='passkey.registered'), COUNT(*) FILTER (WHERE action='passkey.deleted') FROM repay_wallet_audit_events WHERE user_id=(SELECT user_id FROM repay_user_identities WHERE phone=@phone)";
            cmd.Parameters.AddWithValue("phone", "966500000188");
            await using var reader = await cmd.ExecuteReaderAsync();
            check(await reader.ReadAsync() && reader.GetInt64(0) >= 4 && reader.GetInt64(1) >= 3, "Passkey registration and deletion write audit events");
        }
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/wallet/passkeys/" + unknownReplacement.CredentialId))
        {
            preflight.Headers.Host = "repay-whatsapp-gateway-xtnyng.tarout.app";
            preflight.Headers.TryAddWithoutValidation("Origin", webOrigin);
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "DELETE");
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "authorization,x-csrf-token");
            using var response = await client.SendAsync(preflight);
            check(response.Headers.TryGetValues("Access-Control-Allow-Methods", out var methods) && methods.Single().Contains("DELETE"), "CORS allows passkey DELETE from the wallet origin");
        }

        // Both routes exercise the real MCP, approval and status endpoints against
        // a loopback-only merchant. No live cards, merchant or charge is involved.
        await using (var fixture = await WalletProductCheckoutChecks.StartSallaFixtureAsync())
        {
            // An inaccessible agent checkout must not fall back to building a cart.
            using (var unavailable = await McpCall(client, grant, "repay_pay", new
            {
                checkoutMode = "sandbox_auto", checkoutUrl = fixture.Address + "/sandbox/product", merchantHost = "127.0.0.1",
                amountMinor = 9950, currency = "SAR", cardId
            }))
            {
                var failedBody = await unavailable.Content.ReadAsStringAsync();
                check(failedBody.Contains("agent_checkout_unavailable") && !failedBody.Contains("/approval/") && fixture.SandboxCartAdds == 0,
                    "Payment-only MCP does not create a cart when the agent supplied a product page");
            }
            {
                const string expectedMode = "agent_checkout";
                var handoffUrl = fixture.Address + "/sandbox/agent-handoff/" + fixture.Ticket;
                using var begin = await McpCall(client, grant, "repay_pay", new
                {
                    checkoutMode = "sandbox_auto", checkoutUrl = handoffUrl,
                    merchantHost = "127.0.0.1", merchantName = "Sandbox Test Store", productName = "Test mug",
                    amountMinor = 9950, currency = "SAR", cardId
                });
                var body = await begin.Content.ReadAsStringAsync();
                var payment = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("structuredContent");
                check(payment.GetProperty("checkoutMode").GetString() == expectedMode && payment.GetProperty("testMode").GetBoolean()
                    && payment.GetProperty("status").GetString() == "pending" && !body.Contains(Pan),
                    expectedMode + " returns one approval and no card secrets");
                var id = payment.GetProperty("requestId").GetString()!;
                using var quoteRequest = WalletGet("/api/wallet/approvals/" + id, session);
                using var quoteResponse = await client.SendAsync(quoteRequest);
                var quote = JsonDocument.Parse(await quoteResponse.Content.ReadAsStringAsync()).RootElement;
                var signed = await AssertionFor(client, session, csrf, id, unknownReplacement, webOrigin);
                var before = fixture.SandboxSubmits;
                using var approval = WalletPost("/api/wallet/approvals/" + id + "/decision", session, csrf, new
                {
                    merchantId = quote.GetProperty("merchantId").GetString(), amountMinor = 9950,
                    currency = "SAR", quoteVersion = quote.GetProperty("quoteVersion").GetString(), decision = "approve",
                    cvv = "123", webauthn = signed
                });
                using var approved = await client.SendAsync(approval);
                check(approved.IsSuccessStatusCode && (await approved.Content.ReadAsStringAsync()).Contains("filled")
                    && fixture.SandboxSubmits == before + 1, expectedMode + " approves and submits once");
                using var status = await McpCall(client, grant, "get_payment_status", new { requestId = id });
                var stateBody = await status.Content.ReadAsStringAsync();
                var state = JsonDocument.Parse(stateBody).RootElement.GetProperty("result").GetProperty("structuredContent");
                check(state.GetProperty("testMode").GetBoolean() && state.GetProperty("status").GetString() == "filled"
                    && state.GetProperty("paymentReference").GetString() is not null && !stateBody.Contains(Pan),
                    expectedMode + " status is explicitly synthetic and contains no card data");
            }
            check(fixture.SandboxCartAdds == 0 && fixture.SandboxSubmits == 1, "Payment-only MCP makes no cart and submits only once after approval");
            // Browser-only flow uses the SAME encrypted vault and the user's existing passkey,
            // without an MCP token, agent grant, or entering a card number at checkout.
            var directCheckoutUrl = fixture.Address + "/sandbox/agent-handoff/" + fixture.Ticket;
            var beforeDirect = fixture.SandboxSubmits;
            using (var direct = WalletPost("/api/wallet/payments/prepare", session, csrf, new
            {
                checkoutUrl = directCheckoutUrl, amountMinor = 9950, currency = "SAR"
            }))
            using (var preparedDirect = await client.SendAsync(direct))
            {
                var directBody = await preparedDirect.Content.ReadAsStringAsync();
                check(preparedDirect.StatusCode == HttpStatusCode.Created && !directBody.Contains(Pan)
                    && !directBody.Contains(fixture.Ticket), "Browser-only direct payment creates an approval without exposing card or checkout secrets");
                var directPayment = JsonDocument.Parse(directBody).RootElement;
                var directId = directPayment.GetProperty("requestId").GetString()!;
                check(directPayment.GetProperty("status").GetString() == "pending" && directPayment.GetProperty("testMode").GetBoolean()
                    && fixture.SandboxSubmits == beforeDirect, "Browser-only checkout does not submit before the user approves");
                using var directQuoteRequest = WalletGet("/api/wallet/approvals/" + directId, session);
                using var directQuote = await client.SendAsync(directQuoteRequest);
                var directQuoteBody = JsonDocument.Parse(await directQuote.Content.ReadAsStringAsync()).RootElement;
                check(directQuote.IsSuccessStatusCode && directQuoteBody.GetProperty("cardId").GetString() == cardId
                    && directQuoteBody.GetProperty("last4").GetString() == "0002", "Browser-only payment selects the user's existing enabled primary vault card");
                var directAssertion = await AssertionFor(client, session, csrf, directId, unknownReplacement, webOrigin);
                using var approveDirect = WalletPost("/api/wallet/approvals/" + directId + "/decision", session, csrf, new
                {
                    merchantId = directQuoteBody.GetProperty("merchantId").GetString(), amountMinor = 9950,
                    currency = "SAR", quoteVersion = directQuoteBody.GetProperty("quoteVersion").GetString(), decision = "approve",
                    cvv = "123", webauthn = directAssertion
                });
                using var directApproved = await client.SendAsync(approveDirect);
                var directApprovedBody = await directApproved.Content.ReadAsStringAsync();
                check(directApproved.IsSuccessStatusCode && directApprovedBody.Contains("filled") && !directApprovedBody.Contains(Pan)
                    && fixture.SandboxSubmits == beforeDirect + 1 && fixture.SandboxCartAdds == 0,
                    "Browser-only approval opens stored vault card and submits exactly once to the isolated test merchant");
            }
            var submissionsBeforeProduct = fixture.SandboxSubmits;
            using (var directProduct = WalletPost("/api/wallet/payments/prepare", session, csrf, new
            {
                productUrl = fixture.Address + "/sandbox/product", quantity = 1, amountMinor = 9000, currency = "SAR"
            }))
            using (var response = await client.SendAsync(directProduct))
            {
                var body = await response.Content.ReadAsStringAsync();
                var payment = JsonDocument.Parse(body).RootElement;
                check(response.StatusCode == HttpStatusCode.Created && payment.GetProperty("status").GetString() == "pending"
                    && payment.GetProperty("amountMinor").GetInt64() == 9950 && fixture.SandboxCartAdds == 1 && fixture.SandboxSubmits == submissionsBeforeProduct,
                    "Direct REST accepts the product fallback, creates a fresh exact quote, and never pays before user approval");
                var id = payment.GetProperty("requestId").GetString()!;
                using var quoteRequest = WalletGet("/api/wallet/approvals/" + id, session);
                using var quoteResponse = await client.SendAsync(quoteRequest);
                var q = JsonDocument.Parse(await quoteResponse.Content.ReadAsStringAsync()).RootElement;
                using var deny = WalletPost("/api/wallet/approvals/" + id + "/decision", session, csrf, new
                {
                    merchantId = q.GetProperty("merchantId").GetString(), amountMinor = 9950,
                    currency = "SAR", quoteVersion = q.GetProperty("quoteVersion").GetString(), decision = "deny"
                });
                using var deniedProduct = await client.SendAsync(deny);
                check(deniedProduct.IsSuccessStatusCode && fixture.SandboxSubmits == submissionsBeforeProduct, "Denying the direct cart fallback does not charge");
            }
        }

        var joined = string.Join('\n', logs.Lines);
        check(!joined.Contains(Pan) && !joined.Contains(PanDelete) && !joined.Contains(PanCvv) && !joined.Contains(PanOtp) && !joined.Contains(PanThree) && !joined.Contains(PanRace) && !joined.Contains(savedFingerprint) && !joined.Contains("\"739\"") && !joined.Contains("cvv=739") && !joined.Contains("\"123\"") && !joined.Contains("482913") && !joined.Contains("\"cvv\""), "Server logs never contain PAN, card fingerprint, CVV, or challenge codes");
        await app.StopAsync();
        await merchant.App.StopAsync();

        var disabled = new RePayOptions { WalletAuthEnabled = true, WalletCardVaultEnabled = false, WalletMcpEnabled = false, DatabaseConnectionString = pg };
        var disabledBuilder = WebApplication.CreateBuilder();
        disabledBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        disabledBuilder.Services.AddSingleton(db);
        disabledBuilder.Services.AddSingleton<IOptions<RePayOptions>>(Options.Create(disabled));
        disabledBuilder.Services.AddCors(o => o.AddPolicy("oauth-public", p => p.AllowAnyOrigin().WithMethods("GET", "POST", "OPTIONS").WithHeaders("Accept", "Authorization", "Content-Type")));
        disabledBuilder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 240));
        });
        await using var disabledApp = disabledBuilder.Build();
        disabledApp.UseCors();
        disabledApp.UseRateLimiter();
        disabledApp.MapWalletCardVaultApi();
        disabledApp.MapWalletMcp();
        await disabledApp.StartAsync();
        var disabledAddress = disabledApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var disabledClient = new HttpClient { BaseAddress = new Uri(disabledAddress) };
        using (var cardsOff = new HttpRequestMessage(HttpMethod.Post, "/api/wallet/vault/cards"))
        {
            cardsOff.Headers.Host = "wallet.repay.sa";
            using var response = await disabledClient.SendAsync(cardsOff);
            check(response.StatusCode == HttpStatusCode.NotFound, "Add-card is hidden when the vault flag is off");
        }
        using (var mcpOff = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
        {
            mcpOff.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"id\":1}", Encoding.UTF8, "application/json");
            using var response = await disabledClient.SendAsync(mcpOff);
            check(response.StatusCode == HttpStatusCode.NotFound, "MCP is hidden when the flag is off");
        }
        await disabledApp.StopAsync();
    }

    private static HttpRequestMessage WalletGet(string path, string session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        return request;
    }

    private static async Task EnableAgentCard(HttpClient client, string session, string csrf, string cardId, Action<bool, string> check)
    {
        using var enable = WalletPatch("/api/wallet/vault/cards/" + cardId, session, csrf, new { agentEnabled = true });
        using var response = await client.SendAsync(enable);
        check(response.IsSuccessStatusCode, "Agent purchase can be enabled for a test card");
    }

    private static HttpRequestMessage WalletPatch(string path, string session, string? csrf, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, path) { Content = JsonContent.Create(body) };
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        if (csrf is not null) request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return request;
    }

    private static HttpRequestMessage WalletDelete(string path, string session, string? csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        if (csrf is not null) request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return request;
    }

    private static HttpRequestMessage SplitDelete(string path, string session, string csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Host = "repay-whatsapp-gateway-xtnyng.tarout.app";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.Authorization = new("Bearer", session);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return request;
    }

    private static async Task RegisterPasskey(HttpClient client, string session, string csrf, SoftWebAuthn authenticator, string origin, Action<bool, string> check)
    {
        string optionsJson;
        using (var optionsReq = WalletPost("/api/wallet/passkeys/register/options", session, csrf, new { }))
        using (var response = await client.SendAsync(optionsReq))
        {
            optionsJson = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && optionsJson.Contains("challenge") && optionsJson.Contains("wallet.repay.sa"), "Passkey registration options are returned");
        }
        using (var verify = WalletPost("/api/wallet/passkeys/register/verify", session, csrf, new { credential = authenticator.CreateCredential(optionsJson, origin) }))
        using (var response = await client.SendAsync(verify))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"ok\":true"), "Passkey registration verifies and stores the credential");
        }
    }

    private static async Task<object> AssertionFor(HttpClient client, string session, string csrf, string approvalId, SoftWebAuthn authenticator, string origin, string? challengeOverride = null, string? cardId = null)
    {
        var optionsJson = await LastAssertionOptions(client, session, csrf, approvalId, cardId);
        return authenticator.CreateAssertion(optionsJson, origin, challengeOverride);
    }

    private static async Task<string> LastAssertionOptions(HttpClient client, string session, string csrf, string approvalId, string? cardId = null)
    {
        using var optionsReq = cardId is null
            ? WalletPost("/api/wallet/approvals/" + approvalId + "/assertion-options", session, csrf, new { })
            : WalletPost("/api/wallet/approvals/" + approvalId + "/assertion-options", session, csrf, new { cardId });
        using var response = await client.SendAsync(optionsReq);
        var optionsJson = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception("assertion options failed: " + optionsJson);
        return optionsJson;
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

    private static Task<HttpResponseMessage> Mcp(HttpClient client, string grant, string method, object parms)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + McpToken);
        request.Headers.TryAddWithoutValidation("X-RePay-Agent-Grant", grant);
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parms });
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> McpCall(HttpClient client, string grant, string name, object arguments) =>
        Mcp(client, grant, "tools/call", new { name, arguments });

    private static async Task<TestMerchant> StartMerchantAsync()
    {
        var merchant = new TestMerchant();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        merchant.App = builder.Build();
        merchant.App.MapGet("/empty", () => Results.Content("<html><body><p>Example Domain</p></body></html>", "text/html"));
        merchant.App.MapGet("/product", () => Results.Content("""
            <html><body>
            <h1>Blue mug</h1>
            <form method="post" action="/search">
              <input name="q" />
              <button type="submit">Search</button>
            </form>
            <script>window.checkoutState = "success"; var paid = false;</script>
            </body></html>
            """, "text/html"));
        merchant.App.MapPost("/search", () => { merchant.SearchSubmits++; return Results.Content("success paid", "text/plain"); });
        merchant.App.MapGet("/order-received", () => Results.Content("<html><body><main data-payment-confirmation=\"paid\"><h1>Order received</h1></main></body></html>", "text/html"));
        merchant.App.MapGet("/pay", () => Results.Content("""
            <html><body>
            <form method="post" action="/pay">
              <input name="cardholder" autocomplete="cc-name" />
              <input name="cardnumber" autocomplete="cc-number" />
              <input name="expiry" autocomplete="cc-exp" />
              <button type="submit">Pay</button>
            </form>
            </body></html>
            """, "text/html"));
        merchant.App.MapPost("/pay", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            merchant.Submits++;
            merchant.ReceivedPan = form["cardnumber"].ToString();
            merchant.ReceivedCvv = form["cvv"].ToString();
            merchant.Completed = merchant.ReceivedPan == Pan || merchant.ReceivedPan == PanDelete;
            return merchant.Completed ? Results.Redirect("/order-received") : Results.Content("declined", "text/plain");
        });
        merchant.App.MapGet("/pay-cvv", () => Results.Content("""
            <html><body>
            <form method="post" action="/pay-cvv">
              <input name="cardholder" autocomplete="cc-name" />
              <input name="cardnumber" autocomplete="cc-number" />
              <input name="expiry" autocomplete="cc-exp" />
              <input name="cvv" autocomplete="cc-csc" required />
              <button type="submit">Pay</button>
            </form>
            </body></html>
            """, "text/html"));
        merchant.App.MapPost("/pay-cvv", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            merchant.ReceivedPan = form["cardnumber"].ToString();
            merchant.ReceivedCvv = form["cvv"].ToString();
            merchant.Completed = merchant.ReceivedPan == PanCvv && merchant.ReceivedCvv == "739";
            return merchant.Completed ? Results.Redirect("/order-received") : Results.Content("declined", "text/plain");
        });
        merchant.App.MapGet("/pay-otp", () => Results.Content("""
            <html><body>
            <form method="post" action="/pay-otp">
              <input name="cardholder" autocomplete="cc-name" />
              <input name="cardnumber" autocomplete="cc-number" />
              <input name="expiry" autocomplete="cc-exp" />
              <button type="submit">Pay</button>
            </form>
            </body></html>
            """, "text/html"));
        merchant.App.MapPost("/pay-otp", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            merchant.ReceivedPan = form["cardnumber"].ToString();
            return Results.Content("""
                <html><body>
                <p>Bank authentication required. Enter the verification code.</p>
                <form method="post" action="/otp">
                  <input name="otp" autocomplete="one-time-code" />
                  <button type="submit">Verify</button>
                </form>
                </body></html>
                """, "text/html");
        });
        merchant.App.MapGet("/pay-3ds", () => Results.Content("""
            <html><body>
            <form method="post" action="/pay-3ds">
              <input name="cardholder" autocomplete="cc-name" />
              <input name="cardnumber" autocomplete="cc-number" />
              <input name="expiry" autocomplete="cc-exp" />
              <button type="submit">Pay</button>
            </form>
            </body></html>
            """, "text/html"));
        merchant.App.MapPost("/pay-3ds", () => Results.Redirect("/pay-3ds/wait"));
        merchant.App.MapGet("/pay-3ds/wait", () => merchant.Completed
            ? Results.Redirect("/order-received")
            : Results.Content("""
            <html><body>
            <form method="post" action="/acs">
              <input type="hidden" name="creq" value="test-creq" />
              <input type="hidden" name="threeDSSessionData" value="test-session" />
            </form>
            </body></html>
            """, "text/html"));
        merchant.App.MapGet("/pay-3ds/done", () => merchant.Completed ? Results.Redirect("/order-received") : Results.Content("pending", "text/plain"));
        merchant.App.MapPost("/acs", () => { merchant.Completed = true; return Results.Content("challenge accepted", "text/plain"); });
        merchant.App.MapPost("/otp", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            merchant.ChallengeCode = form["otp"].ToString();
            merchant.Completed = merchant.ChallengeCode == "482913";
            return merchant.Completed ? Results.Redirect("/order-received") : Results.Content("declined", "text/plain");
        });
        await merchant.App.StartAsync();
        merchant.Address = merchant.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
        return merchant;
    }

    private sealed class TestMerchant
    {
        public WebApplication App { get; set; } = null!;
        public string Address { get; set; } = "";
        public string ReceivedPan { get; set; } = "";
        public string ReceivedCvv { get; set; } = "";
        public string ChallengeCode { get; set; } = "";
        public bool Completed { get; set; }
        public int Submits { get; set; }
        public int SearchSubmits { get; set; }
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new ListLogger(Lines);
        public void Dispose() { }
    }

    private sealed class ListLogger(List<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }
}
