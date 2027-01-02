using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace RePay.WhatsAppPoc.Services;

internal sealed class PreparedCheckout : IAsyncDisposable
{
    public required string PaymentId { get; init; }
    public required string OwnerId { get; init; }
    public required string MerchantHost { get; init; }
    public required DateTimeOffset ExpiresAt { get; set; }
    public required IPlaywright Playwright { get; init; }
    public required IBrowser Browser { get; init; }
    public required IBrowserContext Context { get; init; }
    public required IPage Page { get; init; }
    public CheckoutPrepareRequest? Request { get; set; }
    public string? LatestFrame { get; set; }
    public bool CardFillActive { get; set; }
    public bool AgentDeliveryUsed { get; init; }
    public bool LiveCheckout { get; init; }
    public string[] DemoFields { get; set; } = [];
    public SemaphoreSlim DemoGate { get; } = new(1, 1);
    public ICDPSession? Cdp { get; set; }
    public int? LastStatus { get; set; }

    public async ValueTask DisposeAsync()
    {
        try { if (Cdp is not null) await Cdp.DetachAsync(); } catch { }
        await Context.CloseAsync();
        await Browser.CloseAsync();
        Playwright.Dispose();
    }
}

internal static class ProductCheckoutBrowser
{
    public static readonly ConcurrentDictionary<string, PreparedCheckout> Sessions = new();

    public static async Task<CheckoutPrepareResult> PrepareAsync(CheckoutPrepareRequest request, CancellationToken ct)
    {
        if (request.Delivery is not null && (!request.SandboxOnly || !request.Delivery.IsSyntheticFixture(request.ProductUrl)))
            return new CheckoutPrepareResult("delivery_integration_required");
        var first = await PrepareOnceAsync(request, ct);
        if (request.Delivery is not null)
        {
            if (first.Status != "ready") await CloseAsync(request.PaymentId);
            return first;
        }
        if (first.TotalMinor != -1) return first;
        // A browser timeout returns cart_failed. Retry once from a fresh session.
        return await PrepareOnceAsync(request, ct);
    }

    private static async Task<CheckoutPrepareResult> PrepareOnceAsync(CheckoutPrepareRequest request, CancellationToken ct)
    {
        await CloseAsync(request.PaymentId);
        var chrome = ChromeCheckoutFiller.FindChrome();
        if (chrome is null) return new CheckoutPrepareResult("cart_failed");
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(ChromeCheckoutFiller.LaunchOptions(chrome));
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            IsMobile = true,
            HasTouch = true,
            ServiceWorkers = ServiceWorkerPolicy.Block
        });
        if (request.SandboxOnly)
        {
            // The new automatic route is a fixture, never a live merchant browser.
            // Prevent redirects/subresources from reaching another origin.
            var origin = new Uri(request.ProductUrl).GetLeftPart(UriPartial.Authority);
            await context.RouteAsync("**/*", async route =>
            {
                if (Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var url)
                    && url.Scheme == Uri.UriSchemeHttp && url.Host == "127.0.0.1"
                    && url.GetLeftPart(UriPartial.Authority) == origin)
                    await route.ContinueAsync();
                else
                    await route.AbortAsync();
            });
        }
        if (new Uri(request.ProductUrl).Scheme == Uri.UriSchemeHttps && !request.SandboxOnly)
        {
            var origin = new Uri(request.ProductUrl).GetLeftPart(UriPartial.Authority);
            await context.RouteAsync("**/*", async route =>
            {
                if (Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var target) && target.Scheme == Uri.UriSchemeHttps
                    && target.Port == 443 && target.UserInfo.Length == 0 && target.GetLeftPart(UriPartial.Authority) == origin)
                    await route.ContinueAsync();
                else await route.AbortAsync();
            });
        }
        if (new Uri(request.ProductUrl).IsLoopback && !request.PreparedCheckoutOnly && request.Delivery is null) await RestoreCookiesAsync(context, request.CookiesJson, request.MerchantHost);
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        var session = new PreparedCheckout
        {
            PaymentId = request.PaymentId,
            OwnerId = request.OwnerId,
            MerchantHost = request.MerchantHost,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
            Playwright = playwright,
            Browser = browser,
            Context = context,
            Page = page,
            Request = request,
            AgentDeliveryUsed = request.Delivery is not null,
            LiveCheckout = new Uri(request.ProductUrl).Scheme == Uri.UriSchemeHttps
        };
        page.Response += (_, response) =>
        {
            if (response.Request.IsNavigationRequest && response.Frame == page.MainFrame)
                session.LastStatus = response.Status;
        };
        Sessions[request.PaymentId] = session;
        try
        {
            return await ContinueAsync(session, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"checkout-step platform=unknown merchant={request.MerchantHost} cart=unknown result=cart_failed error={ex.GetType().Name}");
            await CloseAsync(request.PaymentId);
            return new CheckoutPrepareResult("cart_failed", -1);
        }
    }

    public static async Task<CheckoutPrepareResult> ResumeAsync(string paymentId, CancellationToken ct)
    {
        if (!Sessions.TryGetValue(paymentId, out var session) || session.Request is null || session.AgentDeliveryUsed || session.LiveCheckout)
            return new CheckoutPrepareResult("cart_failed");
        session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        return await ContinueAsync(session, ct);
    }

    public static async Task<CheckoutFillResult> FillPreparedAsync(CheckoutFillRequest request, ConcurrentDictionary<string, LiveChallenge> challenges, CancellationToken ct)
    {
        if (!Sessions.TryGetValue(request.PaymentId, out var session))
            return new CheckoutFillResult(false, "checkout_form_not_found");
        if (!string.Equals(session.MerchantHost, request.MerchantHost, StringComparison.Ordinal))
            return new CheckoutFillResult(false, "checkout_host_mismatch");
        if (session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await CloseAsync(request.PaymentId);
            return new CheckoutFillResult(false, "checkout_session_expired");
        }
        if (session.Request?.SandboxOnly == true && request.Pan is not ("4000000000000002" or "4242424242424242"))
            return new CheckoutFillResult(false, "sandbox_test_card_required");
        session.CardFillActive = true;
        try
        {
            if (!MerchantCheckoutAdapters.HostAllowed(session.Page.Url, session.MerchantHost))
                return new CheckoutFillResult(false, "checkout_host_mismatch");
            var html = await session.Page.ContentAsync();
            var total = MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor(html);
            if (total is null || total.Value > request.AmountMinor || (session.AgentDeliveryUsed || session.LiveCheckout) && total.Value != request.AmountMinor)
                return new CheckoutFillResult(false, "amount_mismatch");
            var paymentForm = await FindPaymentFormOnAsync(session.Page, session.LiveCheckout);
            if (paymentForm is null) return new CheckoutFillResult(false, "checkout_form_not_found");
            await paymentForm.Value.Number.FillAsync(request.Pan);
            if (paymentForm.Value.Name is not null) await paymentForm.Value.Name.FillAsync(request.CardholderName);
            var expiry = $"{request.ExpiryMonth:00}/{request.ExpiryYear % 100:00}";
            if (paymentForm.Value.Expiry is not null) await paymentForm.Value.Expiry.FillAsync(expiry);
            if (paymentForm.Value.ExpiryMonth is not null) await paymentForm.Value.ExpiryMonth.FillAsync(request.ExpiryMonth.ToString("00"));
            if (paymentForm.Value.ExpiryYear is not null) await paymentForm.Value.ExpiryYear.FillAsync(request.ExpiryYear.ToString());
            if (paymentForm.Value.Cvv is not null && !string.IsNullOrWhiteSpace(request.Cvv))
                await paymentForm.Value.Cvv.FillAsync(request.Cvv);
            if (paymentForm.Value.Submit is null) return new CheckoutFillResult(false, "checkout_submit_missing");
            // Re-read the exact total after card fields are entered, before submitting.
            var filledTotal = MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor(await session.Page.ContentAsync());
            if (filledTotal is null || filledTotal.Value > request.AmountMinor || (session.AgentDeliveryUsed || session.LiveCheckout) && filledTotal.Value != request.AmountMinor)
                return new CheckoutFillResult(false, "amount_mismatch");
            // Click once. Navigation is already awaited by Playwright. An extra
            // load-state wait can time out after the merchant received the order.
            // Never reopen/retry a possibly submitted checkout.
            CheckoutFillResult classified;
            try
            {
                await paymentForm.Value.Submit.ClickAsync();
                if (session.Request?.SandboxOnly == true)
                    await session.Page.Locator("[data-payment-confirmation]").First.WaitForAsync(
                        new LocatorWaitForOptions { Timeout = 5000 });
                classified = await ChromeCheckoutFiller.ClassifyAsync(session.Page, request.PaymentId, request.Pan);
            }
            catch
            {
                try { classified = await ChromeCheckoutFiller.ClassifyAsync(session.Page, request.PaymentId, request.Pan); }
                catch { classified = new CheckoutFillResult(false, "checkout_outcome_unknown"); }
            }
            if (session.LiveCheckout && classified.Status != "needs_customer_action")
            {
                classified = await LiveCheckoutPolicy.VerifyReceiptAsync(session.Page, request.MerchantHost, request.AmountMinor, request.Currency)
                    ? new CheckoutFillResult(true, "filled") : new CheckoutFillResult(false, "checkout_outcome_unknown");
            }
            else if (classified.Status == "checkout_not_confirmed")
                classified = new CheckoutFillResult(false, "checkout_outcome_unknown");
            if (classified.Status == "needs_customer_action" && session.AgentDeliveryUsed)
            {
                // The fixture has no certified issuer integration. Never relay a
                // bank code through RePay or the agent; do not retry the order.
                try { await CloseAsync(request.PaymentId); } catch { }
                return new CheckoutFillResult(false, "checkout_outcome_unknown");
            }
            if (classified.Status == "needs_customer_action")
            {
                var token = ConversationStore.NewWalletToken();
                challenges[request.PaymentId] = new LiveChallenge
                {
                    PaymentId = request.PaymentId,
                    ExpiresAt = DateTimeOffset.UtcNow + WalletCardVaultRules.ChallengeLifetime,
                    Page = session.Page,
                    Launch = await BankChallengeCapture.FromPageAsync(session.Page),
                    LaunchTokenHash = ConversationStore.WalletHash(token)
                };
                return classified with { LaunchToken = token };
            }
            // Cleanup must not overwrite an observed payment outcome.
            try { await CloseAsync(request.PaymentId); } catch { }
            return classified with { Challenge = null };
        }
        finally
        {
            session.CardFillActive = false;
        }
    }

    public static async Task<string?> ExportCookiesAsync(PreparedCheckout session)
    {
        if (session.AgentDeliveryUsed || session.LiveCheckout) return null;
        var cookies = await session.Context.CookiesAsync();
        var kept = cookies.Where(c => MerchantCheckoutAdapters.HostAllowed("https://" + c.Domain.TrimStart('.'), session.MerchantHost)
            || c.Domain.TrimStart('.').Equals(session.MerchantHost, StringComparison.OrdinalIgnoreCase)
            || session.MerchantHost == "127.0.0.1").Select(c => new { c.Name, c.Value, c.Domain, c.Path, c.Expires, c.HttpOnly, c.Secure });
        return JsonSerializer.Serialize(kept);
    }

    public static void Bind(string fromId, string toId)
    {
        if (!Sessions.TryRemove(fromId, out var session)) return;
        Sessions[toId] = session;
    }

    public static async Task CloseAsync(string paymentId)
    {
        if (Sessions.TryRemove(paymentId, out var session))
            await session.DisposeAsync();
    }

    public static ProductHandoffSession? FindHandoff(string paymentId)
    {
        if (!Sessions.TryGetValue(paymentId, out var session) || session.AgentDeliveryUsed || session.LiveCheckout || session.ExpiresAt <= DateTimeOffset.UtcNow) return null;
        return new ProductHandoffSession
        {
            PaymentId = session.PaymentId,
            OwnerId = session.OwnerId,
            MerchantHost = session.MerchantHost,
            ExpiresAt = session.ExpiresAt,
            DemoStep = DemoStep(session),
            DemoFields = session.DemoFields.ToArray(),
            LatestFrame = session.LatestFrame,
            CardFillActive = session.CardFillActive,
            SendInputAsync = json => HandleInputAsync(session, json)
        };
    }

    // Only the isolated synthetic fixture can use a typed-step sheet. No
    // third-party password/OTP/address is accepted by this endpoint.
    private static string? DemoStep(PreparedCheckout session)
    {
        if (session.Request?.SandboxOnly != true || session.CardFillActive
            || session.ExpiresAt <= DateTimeOffset.UtcNow
            || !Uri.TryCreate(session.Page.Url, UriKind.Absolute, out var current)
            || current.Scheme != "http" || current.Host != "127.0.0.1"
            || current.GetLeftPart(UriPartial.Authority) != new Uri(session.Request.ProductUrl).GetLeftPart(UriPartial.Authority))
            return null;
        return current.AbsolutePath switch
        {
            "/sandbox/handoff/login" => "sign_in",
            "/sandbox/handoff/verify" => "verify",
            "/sandbox/handoff/checkout" => "delivery",
            _ => null
        };
    }

    // Schema contains field identifiers only; labels/values are not taken
    // from a site's HTML. Allowlisted demo keys vary with merchant fixtures.
    private static async Task<string[]> ReadDemoFieldsAsync(PreparedCheckout session, string step)
    {
        var allowed = step switch
        {
            "sign_in" => new[] { "email", "phone" },
            "verify" => new[] { "verification" },
            "delivery" => new[] { "street", "city", "postal_code" },
            _ => Array.Empty<string>()
        };
        var fields = new List<string>();
        var scope = session.Page.Locator("form[data-repay-demo-step='" + step + "'] [data-repay-demo-field]");
        foreach (var node in await scope.AllAsync())
        {
            var key = await node.GetAttributeAsync("data-repay-demo-field");
            if (key is not null && allowed.Contains(key) && !fields.Contains(key)) fields.Add(key);
        }
        return fields.ToArray();
    }

    public static async Task<bool> AdvanceDemoAsync(string paymentId, string expectedStep, CancellationToken ct)
    {
        if (!Sessions.TryGetValue(paymentId, out var session)) return false;
        await session.DemoGate.WaitAsync(ct);
        try
        {
            var previous = DemoStep(session);
            if (previous is null || previous != expectedStep) return false;
            var scope = session.Page.Locator("form[data-repay-demo-step='" + expectedStep + "']");
            if (await scope.CountAsync() != 1) return false;
            // Re-read the allowed fixture field markers. Never accept actual
            // credentials or personal data from the wallet/action body.
            var fields = await ReadDemoFieldsAsync(session, expectedStep);
            if (!fields.SequenceEqual(session.DemoFields)) return false;
            foreach (var key in fields)
            {
                if (key is "email" or "phone" or "verification") continue; // simulated merchant-origin sign-in
                var value = key switch { "street" => "1 Demo Street", "city" => "Demo City", "postal_code" => "00000", _ => null };
                if (value is null) return false;
                var field = scope.Locator("input[data-repay-demo-field='" + key + "']");
                if (await field.CountAsync() != 1) return false;
                await field.FillAsync(value);
            }
            var button = scope.Locator("button[type='submit']");
            if (await button.CountAsync() != 1) return false;
            await button.ClickAsync();
            return DemoStep(session) != previous;
        }
        finally { session.DemoGate.Release(); }
    }

    public static async Task StartScreencastAsync(PreparedCheckout session)
    {
        if (session.Cdp is not null) return;
        session.Cdp = await session.Context.NewCDPSessionAsync(session.Page);
        session.Cdp.Event("Page.screencastFrame").OnEvent += async (_, payload) =>
        {
            try
            {
                if (session.CardFillActive) return;
                var data = payload.Value.GetProperty("data").GetString();
                var sessionId = payload!.Value.GetProperty("sessionId").GetInt32();
                session.LatestFrame = data;
                await session.Cdp.SendAsync("Page.screencastFrameAck", new Dictionary<string, object> { ["sessionId"] = sessionId });
            }
            catch { }
        };
        await session.Cdp.SendAsync("Page.startScreencast", new Dictionary<string, object>
        {
            ["format"] = "jpeg",
            ["quality"] = 45,
            ["maxWidth"] = 390,
            ["maxHeight"] = 844,
            ["everyNthFrame"] = 1
        });
    }

    private static async Task<CheckoutPrepareResult> ContinueAsync(PreparedCheckout session, CancellationToken ct)
    {
        var request = session.Request!;
        var page = session.Page;
        if (!page.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || page.Url == "about:blank")
            await page.GotoAsync(request.ProductUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        if (!MerchantCheckoutAdapters.HostAllowed(page.Url, request.MerchantHost))
            return Fail(session, "generic", "cart_failed", null);
        var html = await page.ContentAsync();
        var platform = MerchantCheckoutAdapters.DetectPlatform(page.Url, html);
        if (MerchantCheckoutAdapters.LooksBlocked(session.LastStatus, html))
            return Fail(session, platform, "merchant_unsupported", null);
        var wall = Wall(page.Url, html);
        if (wall is not null && session.LiveCheckout)
            return Fail(session, platform, wall, null);
        if (wall is not null && (request.PreparedCheckoutOnly || session.AgentDeliveryUsed))
            return Fail(session, platform, "agent_checkout_unavailable", null);
        if (wall is not null) return session.AgentDeliveryUsed || session.LiveCheckout ? Fail(session, platform, wall, null) : await HandoffAsync(session, wall);
        if (request.PreparedCheckoutOnly && (MerchantCheckoutAdapters.IsCartPage(page.Url) || !MerchantCheckoutAdapters.AlreadyInCheckout(page.Url, html)))
            return Fail(session, platform, "agent_checkout_unavailable", null);
        if (!request.PreparedCheckoutOnly && MerchantCheckoutAdapters.IsCartPage(page.Url) && !MerchantCheckoutAdapters.HasCardFields(html))
        {
            if (MerchantCheckoutAdapters.LooksEmptyCart(page.Url, html))
                return Fail(session, platform, "cart_failed", 0);
            await OpenCheckoutAsync(page, request.MerchantHost);
            html = await page.ContentAsync();
            wall = Wall(page.Url, html);
            if (wall is not null) return session.AgentDeliveryUsed || session.LiveCheckout ? Fail(session, platform, wall, null) : await HandoffAsync(session, wall);
        }
        else if (!request.PreparedCheckoutOnly && !MerchantCheckoutAdapters.AlreadyInCheckout(page.Url, html))
        {
            if (MerchantCheckoutAdapters.LooksOutOfStock(html)) return Fail(session, platform, "out_of_stock", null);
            var options = MerchantCheckoutAdapters.RequiredOptions(html);
            if (options.Length > 0)
            {
                var matched = MerchantCheckoutAdapters.MatchVariant(options, request.Variant);
                if (matched is null)
                    return new CheckoutPrepareResult("variant_required", Options: options);
                await SelectVariantAsync(page, matched);
            }
            else if (MerchantCheckoutAdapters.VariantMissing(html, request.Variant))
                return Fail(session, platform, "variant_not_found", null);
            var before = MerchantCheckoutAdapters.CartCount(html) ?? 0;
            if (!await AddToCartAsync(page, request))
                return Fail(session, platform, "cart_failed", before);
            html = await page.ContentAsync();
            if (Regex.IsMatch(MerchantCheckoutAdapters.VisibleText(html), "please select|يرجى اختيار|اختر", RegexOptions.IgnoreCase)
                && MerchantCheckoutAdapters.RequiredOptions(html).Length > 0)
                return new CheckoutPrepareResult("variant_required", Options: MerchantCheckoutAdapters.RequiredOptions(html));
            var after = MerchantCheckoutAdapters.CartCount(html);
            if (after is not null && after <= before)
                return Fail(session, platform, "cart_failed", after);
            if (!MerchantCheckoutAdapters.AlreadyInCheckout(page.Url, html))
                await OpenCheckoutAsync(page, request.MerchantHost);
            html = await page.ContentAsync();
            wall = Wall(page.Url, html);
            if (wall is not null) return session.AgentDeliveryUsed || session.LiveCheckout ? Fail(session, platform, wall, null) : await HandoffAsync(session, wall);
        }
        if (!MerchantCheckoutAdapters.HostAllowed(page.Url, request.MerchantHost))
            return Fail(session, platform, "cart_failed", null);
        if (MerchantCheckoutAdapters.LooksBlocked(session.LastStatus, html))
            return Fail(session, platform, "merchant_unsupported", null);
        if (MerchantCheckoutAdapters.LooksEmptyCart(page.Url, html) || !MerchantCheckoutAdapters.AlreadyInCheckout(page.Url, html))
            return Fail(session, platform, "cart_failed", MerchantCheckoutAdapters.CartCount(html));
        var needsShipping = MerchantCheckoutAdapters.NeedsShipping(html);
        if (request.Delivery is not null)
        {
            if (!await FillSyntheticDeliveryAsync(session, request.Delivery))
                return Fail(session, platform, "delivery_integration_required", null);
            // The request no longer holds the shipping object while awaiting approval.
            session.Request = request with { Delivery = null };
            html = await page.ContentAsync();
        }
        if (MerchantCheckoutAdapters.NeedsUnfilledCheckoutDetails(html))
        {
            if (session.LiveCheckout) return Fail(session, platform, "merchant_details_required", null);
            if (request.PreparedCheckoutOnly || session.AgentDeliveryUsed) return Fail(session, platform, "agent_checkout_unavailable", null);
            return await HandoffAsync(session, "merchant_details_required");
        }
        html = await page.ContentAsync();
        var form = await FindPaymentFormOnAsync(page, session.LiveCheckout);
        if (form is null || form.Value.Submit is null)
            return Fail(session, platform, "checkout_form_not_found", null);
        var total = MerchantCheckoutAdapters.ReadVerifiedCheckoutTotalMinor(html);
        if (total is null or <= 0)
            return Fail(session, platform, "amount_unavailable", null);
        var cookies = request.PreparedCheckoutOnly || session.AgentDeliveryUsed || session.LiveCheckout ? null : await ExportCookiesAsync(session);
        Log(session, platform, MerchantCheckoutAdapters.CartCount(html), "ready");
        return new CheckoutPrepareResult("ready", total, cookies, needsShipping);
    }

    // Explicit fixture adapter. No arbitrary field discovery, live merchants,
    // passwords, OTPs, card data or remote browser handoff.
    private static async Task<bool> FillSyntheticDeliveryAsync(PreparedCheckout session, AgentCheckoutDelivery delivery)
    {
        var page = session.Page;
        if (!session.Request!.SandboxOnly || !delivery.IsSyntheticFixture(page.Url)
            || new Uri(page.Url).AbsolutePath != "/sandbox/delivery-checkout") return false;
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        var form = page.Locator("form[data-repay-delivery-fixture]");
        if (await form.CountAsync() != 1
            || await form.GetAttributeAsync("action") != "/sandbox/delivery-submit"
            || !string.Equals(await form.GetAttributeAsync("method"), "post", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var key in new[] { "fullName", "email", "phone", "street", "city", "postalCode", "country" })
        {
            var input = form.Locator("input[name='" + key + "']");
            if (await input.CountAsync() != 1 || !await input.IsVisibleAsync() || !await input.IsEditableAsync()) return false;
            await input.FillAsync(delivery.Fields[key]);
        }
        var submit = form.Locator("button[type='submit']");
        if (await submit.CountAsync() != 1) return false;
        await submit.ClickAsync();
        return Uri.TryCreate(page.Url, UriKind.Absolute, out var result)
            && result.GetLeftPart(UriPartial.Authority) == origin
            && result.AbsolutePath == "/sandbox/checkout" && result.Query.Length == 0;
    }

    private static CheckoutPrepareResult Fail(PreparedCheckout session, string platform, string status, int? cart)
    {
        Log(session, platform, cart, status);
        return new CheckoutPrepareResult(status);
    }

    private static void Log(PreparedCheckout session, string platform, int? cart, string result) =>
        Console.WriteLine($"checkout-step platform={platform} merchant={session.MerchantHost} cart={cart?.ToString() ?? "unknown"} result={result}");

    private static async Task<CheckoutPrepareResult> HandoffAsync(PreparedCheckout session, string reason)
    {
        if (DemoStep(session) is { } step) session.DemoFields = await ReadDemoFieldsAsync(session, step);
        else { session.DemoFields = []; await StartScreencastAsync(session); }
        return new CheckoutPrepareResult(reason, CookiesJson: await ExportCookiesAsync(session));
    }

    private static string? Wall(string url, string html)
    {
        if (MerchantCheckoutAdapters.LooksLikeSignupWall(url, html)) return "merchant_signup_required";
        if (MerchantCheckoutAdapters.LooksLikeLoginWall(url, html)) return "merchant_login_required";
        if (MerchantCheckoutAdapters.LooksLikeVerificationWall(html)) return "merchant_verification_required";
        return null;
    }

    private static async Task<bool> AddToCartAsync(IPage page, CheckoutPrepareRequest request)
    {
        if (request.Delivery is not null)
        {
            if (!request.Delivery.IsSyntheticFixture(page.Url)
                || new Uri(page.Url).AbsolutePath != "/sandbox/delivery-product" || request.Quantity is < 1 or > 10) return false;
            var form = page.Locator("form[data-repay-delivery-product]");
            if (await form.CountAsync() != 1 || await form.GetAttributeAsync("action") != "/sandbox/delivery-cart"
                || !string.Equals(await form.GetAttributeAsync("method"), "post", StringComparison.OrdinalIgnoreCase)) return false;
            var count = form.Locator("input[name='quantity']");
            var button = form.Locator("button[type='submit']");
            if (await count.CountAsync() != 1 || await button.CountAsync() != 1) return false;
            await count.FillAsync(request.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await button.ClickAsync();
            return new Uri(page.Url).AbsolutePath == "/sandbox/delivery-checkout";
        }
        var html = await page.ContentAsync();
        var platform = MerchantCheckoutAdapters.DetectPlatform(page.Url, html);
        if (new Uri(page.Url).Scheme == Uri.UriSchemeHttps
            && (request.Quantity != 1 || !string.IsNullOrWhiteSpace(request.Variant)))
            return false; // use the agent's prepared checkout for an explicit option/quantity
        if (platform == "shopify" && MerchantCheckoutAdapters.ShopifyCartPath(html, request.Quantity, request.ProductUrl) is { } shopify)
        {
            var target = new Uri(new Uri(page.Url), shopify).ToString();
            await page.GotoAsync(target, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            return true;
        }
        if (platform == "woocommerce" && MerchantCheckoutAdapters.WooCartPath(page.Url, html, request.Quantity) is { } woo)
        {
            await page.GotoAsync(woo, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            return true;
        }
        var add = await FirstVisibleAsync(page.Locator("button:has-text('Add to cart'), button:has-text('Add to bag'), button:has-text('Add to basket'), button:has-text('أضف إلى السلة'), button:has-text('إضافة إلى السلة'), button:has-text('اضافة للسلة'), button:has-text('أضف للسلة'), input[value='Add to cart' i], button[name='add'], input[name='add-to-cart'], salla-add-product-button, [data-add-to-cart], a:has-text('Add to cart'), [role='button']:has-text('Add to bag')"));
        if (add is null) return false;
        await add.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        return true;
    }

    private static async Task OpenCheckoutAsync(IPage page, string merchantHost)
    {
        var checkout = await FirstVisibleAsync(page.Locator("a[href*='checkout'], button:has-text('Checkout'), button:has-text('Proceed to checkout'), button:has-text('إتمام الطلب'), button:has-text('إكمال الطلب'), button:has-text('متابعة الدفع'), a:has-text('إتمام الطلب'), a:has-text('إكمال الطلب'), a:has-text('Checkout'), [role='button']:has-text('Checkout')"));
        if (checkout is not null)
        {
            await checkout.ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            return;
        }
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        await page.GotoAsync(origin + "/checkout", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        if (!MerchantCheckoutAdapters.HostAllowed(page.Url, merchantHost))
            await page.GotoAsync(origin + "/cart", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
    }

    private static async Task SelectVariantAsync(IPage page, string variant)
    {
        var safe = variant.Replace("'", "");
        var select = page.Locator("select[required], select[name^='options']").First;
        if (await select.CountAsync() > 0)
        {
            await select.SelectOptionAsync(new SelectOptionValue { Label = safe });
            return;
        }
        var option = page.Locator($"button:has-text('{safe}'), label:has-text('{safe}'), input[value='{safe}']").First;
        if (await option.CountAsync() > 0 && await option.IsVisibleAsync()) await option.ClickAsync();
    }

    private static async Task RestoreCookiesAsync(IBrowserContext context, string? cookiesJson, string merchantHost)
    {
        if (string.IsNullOrWhiteSpace(cookiesJson)) return;
        try
        {
            var cookies = JsonSerializer.Deserialize<List<Cookie>>(cookiesJson);
            if (cookies is null) return;
            await context.AddCookiesAsync(cookies.Where(c => c.Domain.TrimStart('.').EndsWith(merchantHost, StringComparison.OrdinalIgnoreCase) || merchantHost == "127.0.0.1"));
        }
        catch (JsonException) { }
    }

    private static async Task HandleInputAsync(PreparedCheckout session, string json)
    {
        if (session.CardFillActive || DemoStep(session) is not null) return;
        if (!MerchantCheckoutAdapters.HostAllowed(session.Page.Url, session.MerchantHost))
        {
            if (session.Request is not null)
                await session.Page.GotoAsync(session.Request.ProductUrl);
            return;
        }
        using var doc = JsonDocument.Parse(json);
        var type = doc.RootElement.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
        if (type == "tap" && doc.RootElement.TryGetProperty("x", out var x) && doc.RootElement.TryGetProperty("y", out var y))
            await session.Page.Mouse.ClickAsync(x.GetSingle(), y.GetSingle());
        else if (type == "scroll" && doc.RootElement.TryGetProperty("deltaY", out var delta))
            await session.Page.Mouse.WheelAsync(0, delta.GetSingle());
        else if (type == "text" && doc.RootElement.TryGetProperty("text", out var text))
            await session.Page.Keyboard.TypeAsync(text.GetString() ?? "");
        if (!MerchantCheckoutAdapters.HostAllowed(session.Page.Url, session.MerchantHost) && session.Request is not null)
            await session.Page.GotoAsync(session.Request.ProductUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
    }

    private static async Task<ILocator?> FirstVisibleAsync(ILocator candidates)
    {
        foreach (var field in await candidates.AllAsync())
            if (await field.IsVisibleAsync() && await field.IsEnabledAsync()) return field;
        return null;
    }

    private static async Task<(ILocator Number, ILocator? Name, ILocator? Expiry, ILocator? ExpiryMonth, ILocator? ExpiryYear, ILocator? Cvv, ILocator? Submit)?> FindPaymentFormOnAsync(IPage page, bool liveCheckout)
    {
        // Detect a real enabled card-number/expiry pair on the merchant page.
        // Never guess at a generic text input or fill an unrelated cross-origin iframe.
        var number = await FirstVisibleAsync(page.Locator("input[autocomplete='cc-number'], input[name='cardnumber' i], input[name='card_number' i], input[name='pan' i], input[id='card-number' i]"));
        if (number is null) return null;
        var form = number.Locator("xpath=ancestor::form[1]");
        var formCount = await form.CountAsync();
        var scope = formCount > 0 ? form : page.Locator("body");
        var pageUri = new Uri(page.Url);
        if (liveCheckout && (formCount != 1 || !string.Equals(await form.GetAttributeAsync("method"), "post", StringComparison.OrdinalIgnoreCase)))
            return null;
        bool TargetAllowed(Uri target) => liveCheckout
            ? target.Scheme == Uri.UriSchemeHttps && target.Port == 443 && target.UserInfo.Length == 0
                && target.GetLeftPart(UriPartial.Authority) == pageUri.GetLeftPart(UriPartial.Authority)
            : MerchantCheckoutAdapters.HostAllowed(target.AbsoluteUri, pageUri.IdnHost);
        if (await form.CountAsync() > 0 && await form.GetAttributeAsync("action") is { Length: > 0 } action
            && (!Uri.TryCreate(pageUri, action, out var target) || !TargetAllowed(target)))
            return null;
        var expiry = await FirstVisibleAsync(scope.Locator("input[autocomplete='cc-exp'], input[name='expiry' i], input[name='exp' i], input[name='expiration' i], input[name='cardExpiry' i], input[id='card-expiry' i]"));
        var month = await FirstVisibleAsync(scope.Locator("input[autocomplete='cc-exp-month'], input[name='expiryMonth' i], input[name='exp_month' i], input[name='expiry_month' i]"));
        var year = await FirstVisibleAsync(scope.Locator("input[autocomplete='cc-exp-year'], input[name='expiryYear' i], input[name='exp_year' i], input[name='expiry_year' i]"));
        if (expiry is null && (month is null || year is null)) return null;
        var submit = await FirstVisibleAsync(scope.Locator("button[type='submit'], input[type='submit'], button:has-text('Pay'), button:has-text('ادفع'), button:has-text('إتمام الدفع'), button:has-text('دفع الآن')"));
        if (submit is not null && await submit.GetAttributeAsync("formaction") is { Length: > 0 } submitAction
            && (!Uri.TryCreate(pageUri, submitAction, out var submitTarget) || !TargetAllowed(submitTarget)))
            return null;
        if (liveCheckout && submit is not null
            && await submit.GetAttributeAsync("formmethod") is { Length: > 0 } overrideMethod
            && !string.Equals(overrideMethod, "post", StringComparison.OrdinalIgnoreCase)) return null;
        var cvv = await FirstVisibleAsync(scope.Locator("input[autocomplete='cc-csc'], input[name='cvv' i], input[name='cvc' i], input[name='securityCode' i], input[name='security_code' i]"));
        var name = await FirstVisibleAsync(scope.Locator("input[autocomplete='cc-name'], input[name='cardholder' i], input[name='ccname' i], input[name='cardholderName' i]"));
        return (number, name, expiry, month, year, cvv, submit);
    }
}
