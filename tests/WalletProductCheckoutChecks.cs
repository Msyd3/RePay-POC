using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

internal static class WalletProductCheckoutChecks
{
    public static async Task RunAsync(ConversationStore db, string pg, Action<bool, string> check)
    {
        const string shopify = """
            <html><head><script src="https://cdn.shopify.com/s/files/1/theme.js"></script></head>
            <body><form action="/cart/add"><input type="hidden" name="id" value="445566" /><button name="add">Add to cart</button></form>
            <p>Total 120.00 SAR</p></body></html>
            """;
        const string woo = """
            <html><body class="woocommerce"><a href="?add-to-cart=91">Add to cart</a><span>الإجمالي 80.50 ر.س</span></body></html>
            """;
        const string salla = """
            <html><body><salla-add-product-button>أضف إلى السلة</salla-add-product-button><div class="login">تسجيل الدخول <input type="password" /></div></body></html>
            """;
        const string zid = "<html><body data-store=\"zid.store\"><p>Sold out</p></body></html>";
        check(MerchantCheckoutAdapters.DetectPlatform("https://shop.example/products/mug", shopify) == "shopify", "Shopify product pages are detected");
        check(MerchantCheckoutAdapters.ShopifyCartPath(shopify, 2) == "/cart/445566:2", "Shopify cart path uses the variant id and quantity");
        check(MerchantCheckoutAdapters.ShopifyCartPath("<html></html>", 1, "https://alephksa.com/products/airpods?variant=49211631042856") == "/cart/49211631042856:1", "Shopify cart path prefers the product URL variant id");
        check(MerchantCheckoutAdapters.ShopifyCartPath("""<script type="application/json">{"variants":[{"id":11,"available":false},{"id":22,"available":true}]}</script>""", 1) == "/cart/22:1", "Shopify cart path uses the first available variant when the URL has none");
        check(MerchantCheckoutAdapters.RequiredOptions("""<input type="hidden" name="options[prefix]" value="last" />""").Length == 0, "A hidden Shopify options field is not a required product option");
        check(MerchantCheckoutAdapters.DetectPlatform("https://woo.example/product/mug", woo) == "woocommerce", "WooCommerce product pages are detected");
        check(MerchantCheckoutAdapters.WooCartPath("https://woo.example/product/mug", woo, 1)?.Contains("add-to-cart=91") == true, "WooCommerce cart path uses add-to-cart");
        check(MerchantCheckoutAdapters.DetectPlatform("https://store.example/p/mug", salla) == "salla", "Salla product pages are detected");
        check(MerchantCheckoutAdapters.LooksLikeLoginWall("https://store.example/checkout", salla), "A store login wall is detected");
        check(MerchantCheckoutAdapters.DetectPlatform("https://zid.example/product/mug", zid) == "zid", "Zid product pages are detected");
        check(MerchantCheckoutAdapters.LooksOutOfStock(zid), "An out-of-stock product page is detected");
        check(MerchantCheckoutAdapters.ReadTotalMinor(shopify) == 12000, "Checkout total is read in halalas");
        check(MerchantCheckoutAdapters.AmountAllowed(10000, 10000, 0) && !MerchantCheckoutAdapters.AmountAllowed(10000, 10001, 0), "Amount guard refuses a checkout total above the approved amount");
        check(!MerchantCheckoutAdapters.HostAllowed("https://evil.example/login", "shop.example"), "Handoff navigation is limited to the merchant host");
        check(MerchantCheckoutAdapters.HostAllowed("https://checkout.shop.example/pay", "shop.example"), "Handoff allows the merchant host and its subdomains");
        check(MerchantCheckoutAdapters.NeedsUnfilledCheckoutDetails("<form><input name=\"street\" /><input name=\"city\" value=\"\" /></form>"), "Empty store checkout details require the customer handoff");
        check(!MerchantCheckoutAdapters.NeedsUnfilledCheckoutDetails("<form><input name=\"street\" value=\"Tahlia\" /><input name=\"city\" value=\"Riyadh\" /></form>"), "A store account with saved checkout details does not require the handoff");
        const string sallaOption = """
            <html><body class="salla">
            <label>اللون</label>
            <select name="options[12]" required>
              <option value="">اختر</option>
              <option value="black">أسود</option>
              <option value="white">أبيض</option>
            </select>
            <button>أضف إلى السلة</button>
            <script>var shipping = "عنوان الشحن"; var otp = "رمز التحقق";</script>
            </body></html>
            """;
        var required = MerchantCheckoutAdapters.RequiredOptions(sallaOption);
        check(required.Length == 1 && required[0].Values.Contains("أسود") && required[0].Values.Contains("أبيض"), "A required Salla colour option is detected");
        check(MerchantCheckoutAdapters.MatchVariant(required, null) is null && MerchantCheckoutAdapters.MatchVariant(required, "أسود") == "أسود", "A colour variant maps to the Salla option value");
        check(!MerchantCheckoutAdapters.NeedsShipping(sallaOption) && !MerchantCheckoutAdapters.LooksLikeVerificationWall(sallaOption), "Script text is ignored by shipping and verification checks");
        check(MerchantCheckoutAdapters.LooksBlocked(403, "<html><body>Coming Soon</body></html>"), "A blocked store page is detected");
        var genericCardForm = """
             <html><body><form><input id="card-number" /><input name="cardExpiry" /><button type="submit">Pay</button></form><p>Subtotal 80.00 SAR</p><p>Order total 100.00 SAR</p></body></html>
             """;
        check(MerchantCheckoutAdapters.DetectPlatform("https://independent.example/order", genericCardForm) == "generic"
            && MerchantCheckoutAdapters.HasCardFields(genericCardForm)
            && MerchantCheckoutAdapters.AlreadyInCheckout("https://independent.example/order", genericCardForm), "A non-platform card checkout is detected without a known merchant adapter");
        check(MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor(genericCardForm) == 10000, "Verified checkout total ignores subtotal");
        check(MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor("<p>Total SAR 1,234.50</p>") == 123450, "Verified checkout total accepts currency prefixes");
        check(!MerchantCheckoutAdapters.HostAllowed("http://127.0.0.1/pay", "shop.example"), "Merchant redirects cannot switch to local loopback");
        check(MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor("<p>Subtotal 80.00 SAR</p>") is null, "Subtotal alone cannot authorize payment");
        check(MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor("<p>Total 80.00 USD</p>") is null, "Foreign or unknown currency cannot authorize a SAR payment");
        check(MerchantCheckoutAdapters.IsCartPage("https://independent.example/basket") && !MerchantCheckoutAdapters.AlreadyInCheckout("https://independent.example/basket", "<p>Basket</p>"), "Basket pages proceed to checkout instead of pretending payment is ready");
        check(MerchantCheckoutAdapters.AlreadyInCheckout("https://shop.example/checkouts/test", "<p>Total 99 SAR</p>"), "Shopify plural checkout paths are recognized");
        var primary = new WalletVaultCard("primary", "Visa", "4242", 12, 2030, true);
        var secondary = new WalletVaultCard("secondary", "Mastercard", "4444", 12, 2030, true);
        check(WalletCardSelection.Select([primary, secondary], null)?.Id == "primary", "Primary enabled card is selected automatically");
        check(WalletCardSelection.Select([primary, secondary], "secondary")?.Id == "secondary", "Explicit enabled card overrides primary");
        check(WalletCardSelection.Select([primary with { AgentEnabled = false }, secondary], null)?.Id == "secondary", "Only enabled card is selected when primary is disabled");
        check(WalletCardSelection.Select([primary with { AgentEnabled = false }], null) is null, "Disabled card is never selected");

        var filler = new CompositeCheckoutFiller(Options.Create(new RePayOptions { WalletCheckoutAllowLoopback = true }), Microsoft.Extensions.Logging.Abstractions.NullLogger<CompositeCheckoutFiller>.Instance);
        await using var store = await StartSallaFixtureAsync();
        var missingId = Guid.NewGuid().ToString("N");
        var missing = await filler.PrepareProductAsync(new CheckoutPrepareRequest(missingId, "owner", store.Address + "/product", "127.0.0.1", 1, null, null, 10000, 7500, null), default);
        check(missing.Status == "variant_required" && missing.Options is { Length: 1 } && missing.Options[0].Values.Contains("أسود"), "A required Salla option without a variant returns variant_required");
        await filler.CloseChallengeAsync(missingId);
        var chosenId = Guid.NewGuid().ToString("N");
        var chosen = await filler.PrepareProductAsync(new CheckoutPrepareRequest(chosenId, "owner", store.Address + "/product", "127.0.0.1", 1, "أسود", null, 10000, 7500, null), default);
        check(chosen.Status is "ready" or "merchant_details_required" && store.CartCount > 0, "Choosing أسود adds the Salla product to the cart");
        await filler.CloseChallengeAsync(chosenId);
        store.CartCount = 0;
        var emptyId = Guid.NewGuid().ToString("N");
        var empty = await filler.PrepareProductAsync(new CheckoutPrepareRequest(emptyId, "owner", store.Address + "/empty-checkout", "127.0.0.1", 1, "أسود", null, 10000, 7500, null), default);
        check(empty.Status == "cart_failed", "Landing on an empty cart returns cart_failed");
        await filler.CloseChallengeAsync(emptyId);
        var independentId = Guid.NewGuid().ToString("N");
        var independent = await filler.PrepareProductAsync(new CheckoutPrepareRequest(independentId, "owner", store.Address + "/independent-product", "127.0.0.1", 1, null, null, 9950, 0, null), default);
        check(independent.Status == "ready" && independent.TotalMinor == 9950, "Independent generic product uses Add to bag and reaches a verified card checkout");
        await filler.CloseChallengeAsync(independentId);
        var missingFormId = Guid.NewGuid().ToString("N");
        var missingForm = await filler.PrepareProductAsync(new CheckoutPrepareRequest(missingFormId, "owner", store.Address + "/payment/no-form", "127.0.0.1", 1, null, null, 9950, 0, null), default);
        check(missingForm.Status == "checkout_form_not_found", "A payment-like URL with no card form cannot become ready");
        await filler.CloseChallengeAsync(missingFormId);
        store.CartCount = 0;
        var directProductId = Guid.NewGuid().ToString("N");
        var directProduct = await filler.PrepareProductAsync(new CheckoutPrepareRequest(directProductId, "owner", store.Address + "/product", "127.0.0.1", 1, null, null, 10000, 0, null, PreparedCheckoutOnly: true, SandboxOnly: true), default);
        check(directProduct.Status != "ready" && store.CartCount == 0, "Payment-only never adds a product to the cart");
        await filler.CloseChallengeAsync(directProductId);
        var directId = Guid.NewGuid().ToString("N");
        var direct = await filler.PrepareProductAsync(new CheckoutPrepareRequest(directId, "owner", store.Address + "/payment", "127.0.0.1", 1, null, null, 9950, 0, null, PreparedCheckoutOnly: true, SandboxOnly: true), default);
        check(direct.Status == "ready" && direct.TotalMinor == 9950 && store.CartCount == 0, "Payment-only verifies an already prepared card checkout without mutating the cart");
        await filler.CloseChallengeAsync(directId);
        var mismatchId = Guid.NewGuid().ToString("N");
        var mismatch = await filler.PrepareProductAsync(new CheckoutPrepareRequest(mismatchId, "owner", store.Address + "/payment", "127.0.0.1", 1, null, null, 9900, 0, null, PreparedCheckoutOnly: true, SandboxOnly: true), default);
        check(mismatch.Status == "ready" && mismatch.TotalMinor == 9950, "Payment-only returns the verified checkout total so approval can be requoted");
        await filler.CloseChallengeAsync(mismatchId);
        const string agentDeliveryJson = """
            {"fullName":"Test Customer","email":"buyer@example.test","phone":"+966500000000","street":"1 Demo Street","city":"Demo City","postalCode":"00000","country":"SA","consentToShareWithMerchant":true}
            """;
        using var deliveryDoc = JsonDocument.Parse(agentDeliveryJson);
        check(AgentCheckoutDelivery.TryParse(deliveryDoc.RootElement, out var agentDelivery) && agentDelivery is not null,
            "Agent delivery accepts the typed, consented synthetic checkout context");
        using var noConsent = JsonDocument.Parse(agentDeliveryJson.Replace("true", "false"));
        using var otp = JsonDocument.Parse(agentDeliveryJson.Replace("\"country\":", "\"otp\":\"123456\",\"country\":"));
        using var duplicate = JsonDocument.Parse(agentDeliveryJson.Replace("\"country\":", "\"country\":\"SA\",\"country\":"));
        check(!AgentCheckoutDelivery.TryParse(noConsent.RootElement, out _)
            && !AgentCheckoutDelivery.TryParse(otp.RootElement, out _)
            && !AgentCheckoutDelivery.TryParse(duplicate.RootElement, out _),
            "Delivery rejects missing permission, OTPs and duplicate fields");
        check(agentDelivery is not null && !agentDelivery.IsSyntheticFixture("https://merchant.invalid/sandbox/delivery-checkout")
            && !agentDelivery.IsSyntheticFixture(store.Address + "/sandbox/delivery-checkout?extra=1")
            && !agentDelivery.ToString().Contains("buyer@example.test"),
            "Delivery cannot be directed to a live merchant and its diagnostic representation is redacted");
        var liveDelivery = await filler.PrepareProductAsync(new CheckoutPrepareRequest(Guid.NewGuid().ToString("N"), "owner",
            "https://merchant.com/sandbox/delivery-checkout", "merchant.invalid", 1, null, null, 9950, 0, null,
            PreparedCheckoutOnly: true, Delivery: agentDelivery), default);
        check(liveDelivery.Status == "delivery_integration_required", "Delivery browser refuses live destinations before navigation");
        var deliveryId = Guid.NewGuid().ToString("N");
        var deliveryResult = await filler.PrepareProductAsync(new CheckoutPrepareRequest(deliveryId, "owner",
            store.Address + "/sandbox/delivery-product", "127.0.0.1", 2, "Black", null, 9000, 0, null,
            SandboxOnly: true, Delivery: agentDelivery), default);
        check(deliveryResult.Status == "ready" && deliveryResult.TotalMinor == 9950,
            "Agent delivery prepares the independently verified final total");
        check(store.AgentDeliverySubmits == 1 && store.AgentDeliveryQuantity == 2 && store.AgentDeliveryVariant == "Black",
            "The fixture receives the selected product quantity, variant and synthetic shipping once");
        check(deliveryResult.CookiesJson is null && store.SandboxSubmits == 0 && filler.FindHandoff(deliveryId) is null,
            "Agent delivery requires no customer browser, exported cookies or charge before approval");
        var staleApproval = await filler.FillAndSubmitAsync(new CheckoutFillRequest(deliveryId, store.Address + "/sandbox/delivery-product",
            "127.0.0.1", 9000, "SAR", "4242424242424242", 12, 2030, "Test Customer", "123", RequiresPreparedSession: true), default);
        check(!staleApproval.Completed && staleApproval.Status == "amount_mismatch" && store.SandboxSubmits == 0,
            "A stale approval cannot submit the agent delivery checkout");
        await filler.CloseChallengeAsync(deliveryId);

        await filler.DisposeAsync();

        var phone = "966500000277";
        await using (var account = await db.OpenSessionAsync(phone, default))
        { account.State.Name = "نورة العتيبي"; await account.SaveAsync(default); }
        var browser = ConversationStore.NewWalletToken();
        var challenge = ConversationStore.NewWalletToken();
        var session = ConversationStore.NewWalletToken();
        var now = DateTimeOffset.UtcNow;
        check(await db.CreateWalletChallengeAsync(challenge, phone, browser, "123456", now, default), "Address test creates a wallet challenge");
        check(await db.VerifyWalletChallengeAsync(challenge, browser, "123456", session, now, default), "Address test mints a wallet session");
        var csrf = ConversationStore.WalletMac(session, "wallet-csrf");
        var owner = await db.FindByMobileAsync(phone, default);
        var vaultKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var saved = await db.SaveWalletVaultCardAsync(owner!.UserId, Convert.FromBase64String(vaultKey), "4000000000000002", 12, 2030, "Test User", DateTimeOffset.UtcNow, default);
        check(saved.Card is not null && await db.SetWalletVaultCardAgentEnabledAsync(owner.UserId, saved.Card.Id, true, default) is not null, "Requote test saves an enabled vault card");
        var quoted = await db.CreateWalletVaultPaymentAsync(owner.UserId, saved.Card!.Id, "shop", "Shop", "shop.example", "https://shop.example/", 9000, "SAR", DateTimeOffset.UtcNow.AddMinutes(-6), default, requestedAmountMinor: 9000);
        check(quoted is not null, "Requote test creates an approval that can expire during handoff");
        await db.SetWalletPaymentHandoffAsync(owner.UserId, quoted!.Id, "merchant_details_required", "https://wallet.repay.sa/handoff/" + quoted.Id + "/", DateTimeOffset.UtcNow.AddMinutes(10), default);
        check(await db.RequoteWalletVaultPaymentAsync(owner.UserId, quoted.Id, 9950, DateTimeOffset.UtcNow, default), "Handoff completion issues a fresh approval quote");
        var renewed = await db.ReadWalletVaultPaymentAsync(owner.UserId, quoted.Id, DateTimeOffset.UtcNow, default);
        check(renewed is { Status: "pending", AmountMinor: 9950, RequestedAmountMinor: 9000 } && renewed.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(4) && renewed.QuoteVersion != quoted.QuoteVersion,
            "The renewed approval shows the final total and a new five-minute window");

        var options = new RePayOptions
        {
            WalletAuthEnabled = true,
            WalletCardVaultEnabled = true,
            WalletMcpEnabled = true,
            WalletCardVaultKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
            WalletBaseUrl = "https://wallet.repay.sa",
            WalletOrigins = ["https://wallet.repay.sa"],
            WalletCheckoutAllowLoopback = true,
            DatabaseConnectionString = pg
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(Options.Create(options));
        builder.Services.AddSingleton<ICheckoutFiller, CompositeCheckoutFiller>();
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 120));
        });
        await using var app = builder.Build();
        app.UseWebSockets();
        app.UseRateLimiter();
        app.MapWalletHandoffApi();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        using (var addresses = WalletGet("/api/wallet/addresses", session))
        using (var response = await client.SendAsync(addresses))
            check(response.StatusCode == HttpStatusCode.NotFound, "RePay does not expose a saved-address API");
        using (var anonymous = new HttpRequestMessage(HttpMethod.Get, "/api/wallet/handoff/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"))
        {
            anonymous.Headers.Host = "wallet.repay.sa";
            using var response = await client.SendAsync(anonymous);
            check(response.StatusCode == HttpStatusCode.Unauthorized, "Handoff view requires a wallet session");
        }
        using (var missingHandoff = WalletGet("/api/wallet/handoff/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", session))
        using (var response = await client.SendAsync(missingHandoff))
            check(response.StatusCode == HttpStatusCode.NotFound, "Handoff view returns 404 when the session is not the owner's live checkout");
        await app.StopAsync();
    }

    // Only local fake merchant routes and a published processor test number.
    // The cookie proves the cart session was preserved through payment.
    public static async Task RunSandboxRoutesAsync(Action<bool, string> check)
    {
        await using var store = await StartSallaFixtureAsync();
        await using var filler = new CompositeCheckoutFiller(Options.Create(new RePayOptions { WalletCheckoutAllowLoopback = true }), Microsoft.Extensions.Logging.Abstractions.NullLogger<CompositeCheckoutFiller>.Instance);
        CheckoutPrepareRequest Prepare(string id, string path, bool agent) =>
            new(id, "synthetic-owner", store.Address + path, "127.0.0.1", 1, null, null, 9950, 0, null, agent, true);
        CheckoutFillRequest Fill(string id, long amount = 9950) =>
            new(id, store.Address + "/sandbox/checkout", "127.0.0.1", amount, "SAR", "4242424242424242", 12, 2030, "Sandbox Test", null, RequiresPreparedSession: true);

        var preparedId = Guid.NewGuid().ToString("N");
        var prepared = await filler.PrepareProductAsync(Prepare(preparedId, "/sandbox/agent-handoff/" + store.Ticket, true), default);
        check(prepared.Status == "ready" && prepared.TotalMinor == 9950 && store.SandboxCartAdds == 0,
            "Agent checkout: transferable synthetic session needs no repeated cart step");
        var approvedId = Guid.NewGuid().ToString("N");
        ProductCheckoutBrowser.Bind(preparedId, approvedId);
        var paid = await filler.FillAndSubmitAsync(Fill(approvedId), default);
        check(paid.Completed && store.SandboxSubmits == 1,
            "Agent checkout: preserved cookie reaches synthetic payment confirmation");
        var replay = await filler.FillAndSubmitAsync(Fill(approvedId), default);
        check(!replay.Completed && store.SandboxSubmits == 1, "Prepared checkout never reopens after its session is consumed");

        var unavailable = Guid.NewGuid().ToString("N");
        var unusable = await filler.PrepareProductAsync(Prepare(unavailable, "/sandbox/product", true), default);
        check(unusable.Status == "agent_checkout_unavailable" && store.SandboxCartAdds == 0,
            "Absent agent checkout does not silently add products or submit payment");
        await filler.CloseChallengeAsync(unavailable);
        var fallback = Guid.NewGuid().ToString("N");
        var cart = await filler.PrepareProductAsync(Prepare(fallback, "/sandbox/product", false), default);
        check(cart.Status == "ready" && cart.TotalMinor == 9950 && store.SandboxCartAdds == 1,
            "RePay fallback: internally prepares cart and verifies final total");
        var fallbackApproved = Guid.NewGuid().ToString("N");
        ProductCheckoutBrowser.Bind(fallback, fallbackApproved);
        var fallbackPaid = await filler.FillAndSubmitAsync(Fill(fallbackApproved), default);
        check(fallbackPaid.Completed && store.SandboxSubmits == 2,
            "RePay fallback: same internal session reaches synthetic payment confirmation");

        var mismatch = Guid.NewGuid().ToString("N");
        check((await filler.PrepareProductAsync(Prepare(mismatch, "/sandbox/product", false), default)).Status == "ready", "Mismatch test prepares fresh synthetic cart");
        var refused = await filler.FillAndSubmitAsync(Fill(mismatch, 9900), default);
        check(!refused.Completed && refused.Status == "amount_mismatch" && store.SandboxSubmits == 2, "Total mismatch blocks submission");
        await filler.CloseChallengeAsync(mismatch);

        var lost = Guid.NewGuid().ToString("N");
        check((await filler.PrepareProductAsync(Prepare(lost, "/sandbox/product", false), default)).Status == "ready", "Lost-session test prepares a cart");
        await filler.CloseChallengeAsync(lost);
        var missing = await filler.FillAndSubmitAsync(Fill(lost), default);
        check(!missing.Completed && missing.Status == "checkout_session_expired" && store.SandboxSubmits == 2, "Lost session fails closed rather than starting another checkout");

        var demo = Guid.NewGuid().ToString("N");
        check((await filler.PrepareProductAsync(Prepare(demo, "/sandbox/handoff/login", false), default)).Status == "merchant_login_required"
            && filler.FindHandoff(demo)?.DemoStep == "sign_in", "Synthetic checkout requests a compact sign-in step");
        check(!await ProductCheckoutBrowser.AdvanceDemoAsync(demo, "verify", default), "Out-of-order demo step is refused");
        check(!await ProductCheckoutBrowser.AdvanceDemoAsync(demo, "create_account", default), "Account creation is not a RePay demo action");
        check(filler.FindHandoff(demo)?.DemoFields.SequenceEqual(new[] { "email" }) == true, "Login schema requests only the merchant's email field");
        check(await ProductCheckoutBrowser.AdvanceDemoAsync(demo, "sign_in", default)
            && (await ProductCheckoutBrowser.ResumeAsync(demo, default)).Status == "merchant_verification_required"
            && filler.FindHandoff(demo)?.DemoStep == "verify" && filler.FindHandoff(demo)?.DemoFields.SequenceEqual(new[] { "verification" }) == true, "Demo sign-in progresses to verification without a stored password");
        check(await ProductCheckoutBrowser.AdvanceDemoAsync(demo, "verify", default)
            && (await ProductCheckoutBrowser.ResumeAsync(demo, default)).Status == "merchant_details_required"
            && filler.FindHandoff(demo)?.DemoStep == "delivery" && filler.FindHandoff(demo)?.DemoFields.SequenceEqual(new[] { "street", "city", "postal_code" }) == true, "Demo verification progresses to delivery without a stored OTP");
        check(await ProductCheckoutBrowser.AdvanceDemoAsync(demo, "delivery", default)
            && (await ProductCheckoutBrowser.ResumeAsync(demo, default)).Status == "ready", "Fixed fake delivery data reaches the checkout without persisting personal data");
        await filler.CloseChallengeAsync(demo);
        var phoneDemo = Guid.NewGuid().ToString("N");
        check((await filler.PrepareProductAsync(Prepare(phoneDemo, "/sandbox/handoff/login?phone=1", false), default)).Status == "merchant_login_required"
            && filler.FindHandoff(phoneDemo)?.DemoFields.SequenceEqual(new[] { "phone" }) == true, "A second merchant schema requests phone instead of email");
        await filler.CloseChallengeAsync(phoneDemo);
        check(WalletCardVaultRules.MerchantSiteUrl("shop.example") == "https://shop.example/"
            && WalletCardVaultRules.MerchantSiteUrl("127.0.0.1") is null
            && WalletCardVaultRules.MerchantSiteUrl("demo.example.test") is null, "Merchant navigation is bound to DNS host and excludes demo or IPs");

        var uncertain = Guid.NewGuid().ToString("N");
        check((await filler.PrepareProductAsync(Prepare(uncertain, "/sandbox/uncertain", true), default)).Status == "ready", "Uncertain-outcome test prepares a synthetic checkout");
        var unknown = await filler.FillAndSubmitAsync(Fill(uncertain), default);
        check(!unknown.Completed && unknown.Status == "checkout_outcome_unknown" && store.SandboxUncertainSubmits == 1,
            "A submitted checkout without confirmation is never reported as paid");
        var unknownRetry = await filler.FillAndSubmitAsync(Fill(uncertain), default);
        check(!unknownRetry.Completed && store.SandboxUncertainSubmits == 1,
            "An uncertain outcome cannot trigger another form submission");
    }

    internal static async Task<SallaFixture> StartSallaFixtureAsync()
    {
        var fixture = new SallaFixture();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        fixture.App = builder.Build();
        fixture.App.MapGet("/product", () => Results.Content("""
            <html><body class="salla">
            <h1>Salla shirt</h1>
            <p>100.00 SAR</p>
            <label>اللون</label>
            <select name="options[12]" required>
              <option value="">اختر</option>
              <option value="أسود">أسود</option>
              <option value="أبيض">أبيض</option>
            </select>
            <form method="post" action="/cart/add">
              <input type="hidden" name="options[12]" id="colour" />
              <button type="submit">أضف إلى السلة</button>
            </form>
            <span class="cart-count">0</span>
            <script>
              document.querySelector('select').addEventListener('change', function () {
                document.getElementById('colour').value = this.value;
              });
            </script>
            </body></html>
            """, "text/html; charset=utf-8"));
        fixture.App.MapPost("/cart/add", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (string.IsNullOrWhiteSpace(form["options[12]"]))
                return Results.Content("<html><body class=\"salla\"><p>Please select an item</p><span class=\"cart-count\">0</span><select name=\"options[12]\" required><option value=\"\">اختر</option><option>أسود</option><option>أبيض</option></select></body></html>", "text/html; charset=utf-8");
            fixture.CartCount = 1;
            return Results.Redirect("/cart");
        });
        fixture.App.MapGet("/cart", () => fixture.CartCount > 0
            ? Results.Content("<html><body class=\"salla\"><span class=\"cart-count\">1</span><p>Salla shirt أسود</p><a href=\"/checkout\">إتمام الطلب</a><p>Total 100.00 SAR</p></body></html>", "text/html; charset=utf-8")
            : Results.Content("<html><body class=\"salla\"><span class=\"cart-count\">0</span><p>السلة فارغة</p></body></html>", "text/html; charset=utf-8"));
        fixture.App.MapGet("/checkout", () => fixture.CartCount > 0
            ? Results.Content("<html><body class=\"salla\"><span class=\"cart-count\">1</span><p>Total 100.00 SAR</p><input name=\"street\" value=\"Tahlia\" /><input name=\"city\" value=\"Riyadh\" /><form><input autocomplete=\"cc-number\" /><input autocomplete=\"cc-exp\" /><button type=\"submit\">Pay</button></form></body></html>", "text/html; charset=utf-8")
            : Results.Redirect("/ar/cart"));
        fixture.App.MapGet("/ar/cart", () => Results.Content("<html><body class=\"salla\"><span class=\"cart-count\">0</span><p>السلة فارغة</p></body></html>", "text/html; charset=utf-8"));
        fixture.App.MapGet("/empty-checkout", () => Results.Redirect("/checkout"));
        fixture.App.MapGet("/independent-product", () => Results.Content("""
            <html><body><h1>Independent mug</h1><form action="/independent-bag" method="post"><button>Add to bag</button></form></body></html>
            """, "text/html; charset=utf-8"));
        fixture.App.MapPost("/independent-bag", () => Results.Redirect("/bag"));
        fixture.App.MapGet("/bag", () => Results.Content("""
            <html><body><p>Independent mug</p><a href="/payment">Checkout</a></body></html>
            """, "text/html; charset=utf-8"));
        fixture.App.MapGet("/payment", () => Results.Content("""
            <html><body><p>Order total SAR 99.50</p><form><input id="card-number"/><input name="cardExpiry"/><button type="submit">Pay</button></form></body></html>
            """, "text/html; charset=utf-8"));
        fixture.App.MapGet("/payment/no-form", () => Results.Content("<p>Total 99.50 SAR</p>", "text/html; charset=utf-8"));
        fixture.App.MapGet("/sandbox/product", () => Results.Content("""
            <html><body><h1>Test mug</h1><form action="/sandbox/cart" method="post"><button>Add to bag</button></form></body></html>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/cart", (HttpContext ctx) =>
        {
            fixture.SandboxCartAdds++;
            ctx.Response.Cookies.Append("fixture_cart", fixture.Ticket, new CookieOptions { HttpOnly = true, Path = "/sandbox" });
            return Results.Redirect("/sandbox/checkout");
        });
        fixture.App.MapGet("/sandbox/agent-handoff/{ticket}", (HttpContext ctx, string ticket) =>
        {
            if (ticket != fixture.Ticket) return Results.NotFound();
            ctx.Response.Cookies.Append("fixture_cart", fixture.Ticket, new CookieOptions { HttpOnly = true, Path = "/sandbox" });
            return Results.Redirect("/sandbox/checkout");
        });
        fixture.App.MapGet("/sandbox/checkout", (HttpContext ctx) => ctx.Request.Cookies["fixture_cart"] == fixture.Ticket
            ? Results.Content("""
              <html><body><p>Order total SAR 99.50</p><form method="post" action="/sandbox/pay">
              <input name="cardnumber" autocomplete="cc-number" /><input name="expiry" autocomplete="cc-exp" />
              <button type="submit">Pay</button></form></body></html>
              """, "text/html")
            : Results.Content("<html><body><p>Cart is empty</p></body></html>", "text/html"));
        fixture.App.MapPost("/sandbox/pay", async (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies["fixture_cart"] != fixture.Ticket) return Results.BadRequest();
            var fields = await ctx.Request.ReadFormAsync();
            if (fields["cardnumber"] != "4242424242424242" && fields["cardnumber"] != "4000000000000002") return Results.BadRequest();
            fixture.SandboxSubmits++;
            return Results.Redirect("/sandbox/paid");
        });
        fixture.App.MapGet("/sandbox/handoff/login", (HttpContext ctx) => Results.Content(
            ctx.Request.Query.ContainsKey("phone")
            ? """<form data-repay-demo-step="sign_in" method="post" action="/sandbox/handoff/login"><span data-repay-demo-field="phone">Demo phone</span><button type="submit">Use test sign-in</button></form>"""
            : """<form data-repay-demo-step="sign_in" method="post" action="/sandbox/handoff/login"><span data-repay-demo-field="email">Demo email</span><button type="submit">Use test sign-in</button></form>""", "text/html"));
        fixture.App.MapPost("/sandbox/handoff/login", () => Results.Redirect("/sandbox/handoff/verify"));
        fixture.App.MapGet("/sandbox/handoff/verify", () => Results.Content("""
            <p>One-time verification (test)</p><form data-repay-demo-step="verify" method="post" action="/sandbox/handoff/verify"><span data-repay-demo-field="verification">Demo verification</span>
            <button type="submit">Verify demo</button></form>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/handoff/verify", () => Results.Redirect("/sandbox/handoff/checkout"));
        fixture.App.MapGet("/sandbox/handoff/checkout", () => Results.Content("""
            <p>Shipping address</p><form data-repay-demo-step="delivery" method="post" action="/sandbox/handoff/checkout">
            <input name="street" data-repay-demo-field="street" required /><input name="city" data-repay-demo-field="city" required /><input name="postal_code" data-repay-demo-field="postal_code" required /><button type="submit">Continue</button></form>
            <form><input autocomplete="cc-number" /><input autocomplete="cc-exp" /><button type="submit">Pay</button></form>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/handoff/checkout", async (HttpContext ctx) =>
        {
            var fields = await ctx.Request.ReadFormAsync();
            if (fields["street"] != "1 Demo Street" || fields["city"] != "Demo City" || fields["postal_code"] != "00000") return Results.BadRequest();
            ctx.Response.Cookies.Append("fixture_cart", fixture.Ticket, new CookieOptions { HttpOnly = true, Path = "/sandbox" });
            return Results.Redirect("/sandbox/checkout");
        });
        fixture.App.MapGet("/sandbox/delivery-product", () => Results.Content("""
            <html><body><h1>Test mug</h1><form data-repay-delivery-product method="post" action="/sandbox/delivery-cart">
            <label>Color</label><select name="variant" required><option value="">Choose</option><option value="Black">Black</option><option value="White">White</option></select>
            <input name="quantity" type="number" min="1" max="10" value="1"/><button type="submit">Add to bag</button></form></body></html>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/delivery-cart", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (!int.TryParse(form["quantity"].ToString(), out var quantity) || quantity != 2 || form["variant"] != "Black")
                return Results.BadRequest();
            fixture.AgentDeliveryQuantity = quantity;
            fixture.AgentDeliveryVariant = form["variant"].ToString();
            return Results.Redirect("/sandbox/delivery-checkout");
        });
        fixture.App.MapGet("/sandbox/delivery-checkout", () => Results.Content("""
            <html><body><p>Shipping address</p><form data-repay-delivery-fixture method="post" action="/sandbox/delivery-submit">
            <input name="fullName" required/><input name="email" required/><input name="phone" required/><input name="street" required/>
            <input name="city" required/><input name="postalCode" required/><input name="country" required/><button type="submit">Continue</button>
            </form></body></html>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/delivery-submit", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (form["fullName"] != "Test Customer" || form["email"] != "buyer@example.test" || form["phone"] != "+966500000000"
                || form["street"] != "1 Demo Street" || form["city"] != "Demo City" || form["postalCode"] != "00000" || form["country"] != "SA")
                return Results.BadRequest();
            fixture.AgentDeliverySubmits++;
            ctx.Response.Cookies.Append("fixture_cart", fixture.Ticket, new CookieOptions { HttpOnly = true, Path = "/sandbox" });
            return Results.Redirect("/sandbox/checkout");
        });
        fixture.App.MapGet("/sandbox/uncertain", () => Results.Content("""
            <html><body><p>Order total SAR 99.50</p><form method="post" action="/sandbox/unknown">
            <input name="cardnumber" autocomplete="cc-number" /><input name="expiry" autocomplete="cc-exp" />
            <button type="submit">Pay</button></form></body></html>
            """, "text/html"));
        fixture.App.MapPost("/sandbox/unknown", () =>
        {
            fixture.SandboxUncertainSubmits++;
            return Results.Content("<html><body>Processing your request</body></html>", "text/html");
        });
        fixture.App.MapGet("/sandbox/paid", () => Results.Content("<html><body><main data-payment-confirmation='paid'>Order received (test)</main></body></html>", "text/html"));
        await fixture.App.StartAsync();
        fixture.Address = fixture.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
        return fixture;
    }

    internal sealed class SallaFixture : IAsyncDisposable
    {
        public WebApplication App { get; set; } = null!;
        public string Address { get; set; } = "";
        public int CartCount { get; set; }
        public string Ticket { get; } = Guid.NewGuid().ToString("N");
        public int SandboxCartAdds { get; set; }
        public int SandboxSubmits { get; set; }
        public int SandboxUncertainSubmits { get; set; }
        public int AgentDeliverySubmits { get; set; }
        public int AgentDeliveryQuantity { get; set; }
        public string? AgentDeliveryVariant { get; set; }
        public async ValueTask DisposeAsync() => await App.StopAsync();
    }

    private static HttpRequestMessage WalletGet(string path, string session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        return request;
    }

    private static HttpRequestMessage WalletPost(string path, string session, string csrf, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body) };
        request.Headers.Host = "wallet.repay.sa";
        request.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
        request.Headers.TryAddWithoutValidation("Cookie", WalletSecurity.Cookie + "=" + session);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return request;
    }

    private static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
}
