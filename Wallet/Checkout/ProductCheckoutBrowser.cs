using System.Collections.Concurrent;
using System.Text.Json;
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
    public ICDPSession? Cdp { get; set; }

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
        await CloseAsync(request.PaymentId);
        var chrome = ChromeCheckoutFiller.FindChrome();
        if (chrome is null) return new CheckoutPrepareResult("cart_failed");
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(ChromeCheckoutFiller.LaunchOptions(chrome));
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            IsMobile = true,
            HasTouch = true
        });
        await RestoreCookiesAsync(context, request.CookiesJson, request.MerchantHost);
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
            Request = request
        };
        Sessions[request.PaymentId] = session;
        try
        {
            return await ContinueAsync(session, ct);
        }
        catch
        {
            await CloseAsync(request.PaymentId);
            return new CheckoutPrepareResult("cart_failed");
        }
    }

    public static async Task<CheckoutPrepareResult> ResumeAsync(string paymentId, CancellationToken ct)
    {
        if (!Sessions.TryGetValue(paymentId, out var session) || session.Request is null)
            return new CheckoutPrepareResult("cart_failed");
        session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        return await ContinueAsync(session, ct);
    }

    public static async Task<CheckoutFillResult> FillPreparedAsync(CheckoutFillRequest request, ConcurrentDictionary<string, LiveChallenge> challenges, CancellationToken ct)
    {
        if (!Sessions.TryGetValue(request.PaymentId, out var session))
            return new CheckoutFillResult(false, "checkout_form_not_found");
        session.CardFillActive = true;
        try
        {
            var html = await session.Page.ContentAsync();
            var total = MerchantCheckoutAdapters.ReadTotalMinor(html);
            if (total is { } amount && !MerchantCheckoutAdapters.AmountAllowed(request.AmountMinor, amount, request.OverageCapMinor))
                return new CheckoutFillResult(false, "amount_mismatch");
            var paymentForm = await FindPaymentFormOnAsync(session.Page);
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
            await paymentForm.Value.Submit.ClickAsync();
            await session.Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            var classified = await ChromeCheckoutFiller.ClassifyAsync(session.Page, request.PaymentId, request.Pan);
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
            var cookies = await ExportCookiesAsync(session);
            await CloseAsync(request.PaymentId);
            return classified with { Challenge = null };
        }
        finally
        {
            session.CardFillActive = false;
        }
    }

    public static async Task<string?> ExportCookiesAsync(PreparedCheckout session)
    {
        var cookies = await session.Context.CookiesAsync();
        var kept = cookies.Where(c => MerchantCheckoutAdapters.HostAllowed("https://" + c.Domain.TrimStart('.'), session.MerchantHost)
            || c.Domain.TrimStart('.').Equals(session.MerchantHost, StringComparison.OrdinalIgnoreCase)
            || session.MerchantHost == "127.0.0.1").Select(c => new { c.Name, c.Value, c.Domain, c.Path, c.Expires, c.HttpOnly, c.Secure });
        return JsonSerializer.Serialize(kept);
    }

    public static async Task CloseAsync(string paymentId)
    {
        if (Sessions.TryRemove(paymentId, out var session))
            await session.DisposeAsync();
    }

    public static ProductHandoffSession? FindHandoff(string paymentId)
    {
        if (!Sessions.TryGetValue(paymentId, out var session) || session.ExpiresAt <= DateTimeOffset.UtcNow) return null;
        return new ProductHandoffSession
        {
            PaymentId = session.PaymentId,
            OwnerId = session.OwnerId,
            MerchantHost = session.MerchantHost,
            ExpiresAt = session.ExpiresAt,
            LatestFrame = session.LatestFrame,
            CardFillActive = session.CardFillActive,
            SendInputAsync = json => HandleInputAsync(session, json)
        };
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
            return new CheckoutPrepareResult("cart_failed");
        var html = await page.ContentAsync();
        var wall = Wall(page.Url, html);
        if (wall is not null) return await HandoffAsync(session, wall);
        if (MerchantCheckoutAdapters.LooksOutOfStock(html)) return new CheckoutPrepareResult("out_of_stock");
        if (MerchantCheckoutAdapters.VariantMissing(html, request.Variant)) return new CheckoutPrepareResult("variant_not_found");
        if (!string.IsNullOrWhiteSpace(request.Variant))
            await SelectVariantAsync(page, request.Variant);
        if (!await AddToCartAsync(page, request))
            return new CheckoutPrepareResult("cart_failed");
        await OpenCheckoutAsync(page, request.MerchantHost);
        html = await page.ContentAsync();
        wall = Wall(page.Url, html);
        if (wall is not null) return await HandoffAsync(session, wall);
        var needsShipping = MerchantCheckoutAdapters.NeedsShipping(html);
        if (needsShipping && request.Address is null)
            return new CheckoutPrepareResult("address_required", NeedsShipping: true);
        if (needsShipping && request.Address is not null)
            await FillAddressAsync(page, request.Address, request.Notes);
        html = await page.ContentAsync();
        var total = MerchantCheckoutAdapters.ReadTotalMinor(html);
        if (total is { } amount && !MerchantCheckoutAdapters.AmountAllowed(request.AmountMinor, amount, request.OverageCapMinor))
            return new CheckoutPrepareResult("amount_mismatch", amount, await ExportCookiesAsync(session), needsShipping);
        var cookies = await ExportCookiesAsync(session);
        return new CheckoutPrepareResult("ready", total, cookies, needsShipping);
    }

    private static async Task<CheckoutPrepareResult> HandoffAsync(PreparedCheckout session, string reason)
    {
        await StartScreencastAsync(session);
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
        var html = await page.ContentAsync();
        var platform = MerchantCheckoutAdapters.DetectPlatform(page.Url, html);
        if (platform == "shopify" && MerchantCheckoutAdapters.ShopifyCartPath(html, request.Quantity) is { } shopify)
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
        var add = page.Locator("button:has-text('Add to cart'), button:has-text('أضف إلى السلة'), button:has-text('اضافة للسلة'), button[name='add'], input[name='add-to-cart'], salla-add-product-button, [data-add-to-cart]").First;
        if (await add.CountAsync() == 0) return false;
        await add.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        return true;
    }

    private static async Task OpenCheckoutAsync(IPage page, string merchantHost)
    {
        var checkout = page.Locator("a[href*='checkout'], button:has-text('Checkout'), button:has-text('إتمام الطلب'), a:has-text('إتمام الطلب'), a:has-text('Checkout')").First;
        if (await checkout.CountAsync() > 0)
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
        var option = page.Locator($"button:has-text('{variant.Replace("'", "")}'), label:has-text('{variant.Replace("'", "")}'), option:has-text('{variant.Replace("'", "")}')").First;
        if (await option.CountAsync() > 0) await option.ClickAsync();
    }

    private static async Task FillAddressAsync(IPage page, WalletShippingAddress address, string? notes)
    {
        await FillNamedAsync(page, ["input[name='name']", "input[autocomplete='name']", "input[name='full_name']"], address.FullName);
        await FillNamedAsync(page, ["input[name='phone']", "input[autocomplete='tel']", "input[name='mobile']"], address.Phone);
        await FillNamedAsync(page, ["input[name='city']", "input[autocomplete='address-level2']"], address.City);
        await FillNamedAsync(page, ["input[name='district']", "input[name='neighborhood']"], address.District ?? "");
        await FillNamedAsync(page, ["input[name='address']", "input[name='street']", "input[autocomplete='street-address']", "input[autocomplete='address-line1']"], address.Street);
        await FillNamedAsync(page, ["input[name='details']", "textarea[name='details']", "input[name='building']"], address.Details ?? "");
        await FillNamedAsync(page, ["input[name='postal']", "input[name='postcode']", "input[autocomplete='postal-code']"], address.PostalCode ?? "");
        if (!string.IsNullOrWhiteSpace(notes))
            await FillNamedAsync(page, ["textarea[name='notes']", "textarea[name='note']"], notes);
    }

    private static async Task FillNamedAsync(IPage page, string[] selectors, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (var selector in selectors)
        {
            var field = page.Locator(selector).First;
            if (await field.CountAsync() == 0 || !await field.IsVisibleAsync()) continue;
            await field.FillAsync(value);
            return;
        }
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
        if (session.CardFillActive) return;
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

    private static async Task<(ILocator Number, ILocator? Name, ILocator? Expiry, ILocator? ExpiryMonth, ILocator? ExpiryYear, ILocator? Cvv, ILocator? Submit)?> FindPaymentFormOnAsync(IPage page)
    {
        // Reuse the strict payment-form rule by asking the existing filler classifier path:
        // a visible card number and expiry must exist before any card value is typed.
        var number = page.Locator("input[autocomplete='cc-number'], input[name='cardnumber'], input[name='cardNumber'], input[name='card_number']").First;
        if (await number.CountAsync() == 0 || !await number.IsVisibleAsync()) return null;
        var expiry = page.Locator("input[autocomplete='cc-exp'], input[name='expiry'], input[name='exp']").First;
        var month = page.Locator("input[autocomplete='cc-exp-month'], input[name='expiryMonth']").First;
        var year = page.Locator("input[autocomplete='cc-exp-year'], input[name='expiryYear']").First;
        var hasExpiry = await expiry.CountAsync() > 0 && await expiry.IsVisibleAsync();
        var hasSplit = await month.CountAsync() > 0 && await year.CountAsync() > 0;
        if (!hasExpiry && !hasSplit) return null;
        var form = number.Locator("xpath=ancestor::form[1]");
        var scope = await form.CountAsync() > 0 ? form : page.Locator("body");
        var submit = scope.Locator("button[type='submit'], input[type='submit'], button:has-text('Pay'), button:has-text('ادفع')").First;
        var cvv = scope.Locator("input[autocomplete='cc-csc'], input[name='cvv'], input[name='cvc']").First;
        var name = scope.Locator("input[autocomplete='cc-name'], input[name='cardholder']").First;
        return (number,
            await name.CountAsync() > 0 ? name : null,
            hasExpiry ? expiry : null,
            hasSplit ? month : null,
            hasSplit ? year : null,
            await cvv.CountAsync() > 0 ? cvv : null,
            await submit.CountAsync() > 0 ? submit : null);
    }
}
