using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace RePay.WhatsAppPoc.Services;

// Tries a headless browser first, then a same-origin HTML form post.
// Card values and challenge codes stay inside this process.
public sealed class CompositeCheckoutFiller(IOptions<RePayOptions> options, ILogger<CompositeCheckoutFiller> log) : ICheckoutFiller, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, LiveChallenge> sessions = new();

    public async Task<CheckoutFillResult> FillAndSubmitAsync(CheckoutFillRequest request, CancellationToken ct)
    {
        var cfg = options.Value;
        var synthetic = WalletCardVaultRules.IsIsolatedTestCheckout(request.CheckoutUrl, request.MerchantHost, cfg);
        if (!WalletCardVaultRules.TryCheckoutUrl(request.CheckoutUrl, request.MerchantHost, synthetic, out _)
            || (!synthetic && !WalletCardVaultRules.IsTrustedPaymentCheckout(request.CheckoutUrl, request.MerchantHost, cfg.WalletPaymentCheckoutHosts)))
            return new CheckoutFillResult(false, "checkout_url_rejected");
        if (!synthetic && !request.RequiresPreparedSession)
            return new CheckoutFillResult(false, "checkout_session_expired");
        // A prepared checkout owns the cart and its cookies. Never tear it down
        // before consuming the approved quote, and never reopen a product after
        // a prepared session has been lost (including after process restart).
        if (ProductCheckoutBrowser.Sessions.ContainsKey(request.PaymentId))
        {
            var result = await ProductCheckoutBrowser.FillPreparedAsync(request, sessions, ct);
            if (!synthetic && result.Status == "needs_customer_action")
            {
                if (!sessions.TryGetValue(request.PaymentId, out var challenge)
                    || !LiveCheckoutPolicy.IsApprovedBankLaunch(challenge.Launch, cfg.WalletBankChallengeHosts))
                {
                    await CloseChallengeAsync(request.PaymentId);
                    return new CheckoutFillResult(false, "checkout_outcome_unknown");
                }
                challenge.OfficialOnly = true;
                challenge.ApprovedMerchantHost = request.MerchantHost;
                challenge.ApprovedAmountMinor = request.AmountMinor;
                challenge.ApprovedCurrency = request.Currency;
            }
            return result;
        }
        if (request.RequiresPreparedSession)
            return new CheckoutFillResult(false, "checkout_session_expired");
        await CloseChallengeAsync(request.PaymentId);
        try
        {
            var chrome = await ChromeCheckoutFiller.FillAsync(request, sessions, ct);
            if (chrome.Completed || chrome.Status is not "browser_unavailable") return chrome;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Headless checkout fill unavailable: {Reason}: {Message}", ex.GetType().Name, ex.Message);
        }
        return await HtmlFormCheckoutFiller.FillAsync(request, options.Value.WalletCheckoutAllowLoopback, sessions, ct);
    }

    public Task<CheckoutPrepareResult> PrepareProductAsync(CheckoutPrepareRequest request, CancellationToken ct)
    {
        var cfg = options.Value;
        var synthetic = WalletCardVaultRules.IsIsolatedTestCheckout(request.ProductUrl, request.MerchantHost, cfg);
        if (request.Delivery is not null && !synthetic)
            return Task.FromResult(new CheckoutPrepareResult("delivery_integration_required"));
        if (!synthetic && !WalletCardVaultRules.IsTrustedPaymentCheckout(request.ProductUrl, request.MerchantHost, cfg.WalletPaymentCheckoutHosts))
            return Task.FromResult(new CheckoutPrepareResult("merchant_integration_required"));
        return ProductCheckoutBrowser.PrepareAsync(request, ct);
    }

    public async Task<bool> ResumeHandoffAsync(string paymentId, CancellationToken ct)
    {
        var result = await ProductCheckoutBrowser.ResumeAsync(paymentId, ct);
        return result.Status is "ready" or "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required";
    }

    public ProductHandoffSession? FindHandoff(string paymentId) => ProductCheckoutBrowser.FindHandoff(paymentId);

    public async Task<CheckoutChallengeView?> ReadChallengeAsync(string paymentId, CancellationToken ct)
    {
        await ExpireAsync(paymentId);
        if (!sessions.TryGetValue(paymentId, out var session) || session.OfficialOnly) return null;
        return await session.DescribeAsync(ct);
    }

    public async Task<CheckoutFillResult> ContinueChallengeAsync(string paymentId, string? code, IReadOnlyDictionary<string, string>? fields, CancellationToken ct)
    {
        await ExpireAsync(paymentId);
        if (!sessions.TryGetValue(paymentId, out var session) || session.OfficialOnly)
            return new CheckoutFillResult(false, "challenge_expired");
        var result = await session.ContinueAsync(code, fields, ct);
        if (result.Status != "needs_customer_action") await CloseChallengeAsync(paymentId);
        return result;
    }

    public async Task CloseChallengeAsync(string paymentId)
    {
        if (sessions.TryRemove(paymentId, out var session)) await session.DisposeAsync();
        if (!sessions.ContainsKey(paymentId))
            await ProductCheckoutBrowser.CloseAsync(paymentId);
    }

    public async Task<BankChallengeLaunch?> TakeBankLaunchAsync(string paymentId, string? token)
    {
        await ExpireAsync(paymentId);
        if (!sessions.TryGetValue(paymentId, out var session) || session.Launch is null
            || (session.OfficialOnly && !LiveCheckoutPolicy.IsApprovedBankLaunch(session.Launch, options.Value.WalletBankChallengeHosts))
            || !session.TryConsumeLaunch(token))
            return null;
        return session.Launch;
    }

    public string? AuthorizeBankBrowserLaunch(string paymentId) =>
        sessions.TryGetValue(paymentId, out var session) && session.OfficialOnly
        && LiveCheckoutPolicy.IsApprovedBankLaunch(session.Launch, options.Value.WalletBankChallengeHosts)
            ? session.AuthorizeBrowserLaunch() : null;

    public bool LaunchTokenMatches(string paymentId, string? token) =>
        sessions.TryGetValue(paymentId, out var session) && session.TokenMatches(token);

    public async Task<CheckoutFillResult?> PollChallengeAsync(string paymentId, CancellationToken ct)
    {
        await ExpireAsync(paymentId);
        if (!sessions.TryGetValue(paymentId, out var session)) return null;
        if (session.Page is not null)
        {
            var classified = await ChromeCheckoutFiller.ClassifyAsync(session.Page, paymentId, null);
            if (session.OfficialOnly)
            {
                // Observe only. Never replay the merchant form or navigate a
                // challenge URL in the background after the customer opens it.
                if (await LiveCheckoutPolicy.VerifyReceiptAsync(session.Page, session.ApprovedMerchantHost,
                    session.ApprovedAmountMinor, session.ApprovedCurrency))
                    return new CheckoutFillResult(true, "filled");
                return classified.Completed || classified.Status == "failed"
                    ? new CheckoutFillResult(false, "checkout_outcome_unknown") : classified;
            }
            if (classified.Status == "needs_customer_action" && !string.IsNullOrWhiteSpace(session.Page.Url))
            {
                try
                {
                    var fresh = session.Page.Url.Split('#')[0];
                    fresh = Regex.Replace(fresh, @"([?&])repayPoll=\d+", "$1").TrimEnd('?', '&');
                    fresh += (fresh.Contains('?') ? "&" : "?") + "repayPoll=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await session.Page.GotoAsync(fresh, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                    classified = await ChromeCheckoutFiller.ClassifyAsync(session.Page, paymentId, null);
                }
                catch (Exception) { }
            }
            return classified;
        }
        if (session.Http is not null && session.HtmlAction is not null)
        {
            using var response = await session.Http.GetAsync(session.HtmlAction, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            session.Html = body;
            return HtmlFormCheckoutFiller.Classify(body, paymentId, response.RequestMessage?.RequestUri?.ToString());
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in sessions.Keys) await CloseChallengeAsync(id);
    }

    private async Task ExpireAsync(string paymentId)
    {
        if (sessions.TryGetValue(paymentId, out var session) && session.ExpiresAt <= DateTimeOffset.UtcNow)
            await CloseChallengeAsync(paymentId);
    }
}

internal sealed class LiveChallenge : IAsyncDisposable
{
    public required string PaymentId { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public IPlaywright? Playwright { get; init; }
    public IBrowser? Browser { get; init; }
    public IPage? Page { get; init; }
    public HttpClient? Http { get; init; }
    public string? HtmlAction { get; init; }
    public string? Html { get; set; }
    public BankChallengeLaunch? Launch { get; init; }
    public string LaunchTokenHash { get; init; } = "";
    private readonly object launchGate = new();
    private bool launchConsumed;
    private string? browserLaunchHash;
    private DateTimeOffset browserLaunchExpiresAt;
    public string? AuthorizeBrowserLaunch()
    {
        lock (launchGate)
        {
            if (!OfficialOnly || launchConsumed || ExpiresAt <= DateTimeOffset.UtcNow) return null;
            var token = ConversationStore.NewWalletToken();
            browserLaunchHash = ConversationStore.WalletHash(token);
            browserLaunchExpiresAt = DateTimeOffset.UtcNow.AddSeconds(60);
            return token;
        }
    }

    private bool MatchesUnderLock(string? token)
    {
        if (launchConsumed || ExpiresAt <= DateTimeOffset.UtcNow || !ConversationStore.ValidWalletToken(token)) return false;
        // The initial token from the checkout is NOT a browser grant for a live
        // payment. Only a fresh grant issued after owner authentication works.
        var hash = OfficialOnly && browserLaunchExpiresAt > DateTimeOffset.UtcNow ? browserLaunchHash : OfficialOnly ? null : LaunchTokenHash;
        return hash is not null && ConversationStore.WalletEqual(hash, ConversationStore.WalletHash(token!));
    }
    public bool TokenMatches(string? token)
    {
        lock (launchGate) return MatchesUnderLock(token);
    }
    public bool TryConsumeLaunch(string? token)
    {
        lock (launchGate)
        {
            if (!MatchesUnderLock(token)) return false;
            launchConsumed = true;
            browserLaunchHash = null;
            return true;
        }
    }
    public bool OfficialOnly { get; set; }
    public string ApprovedMerchantHost { get; set; } = "";
    public long ApprovedAmountMinor { get; set; }
    public string ApprovedCurrency { get; set; } = "";

    public async Task<CheckoutChallengeView> DescribeAsync(CancellationToken ct)
    {
        if (Page is not null)
        {
            var prompt = await ChallengeDetector.PromptAsync(Page);
            var fields = await ChallengeDetector.FieldsAsync(Page);
            string? shot = null;
            var body = await Page.ContentAsync();
            if (!VaultCardCrypto.ContainsCardSecret(body))
            {
                var bytes = await Page.ScreenshotAsync(new PageScreenshotOptions { FullPage = true, Type = ScreenshotType.Png });
                shot = "data:image/png;base64," + Convert.ToBase64String(bytes);
            }
            return new CheckoutChallengeView(ChallengeDetector.TypeOf(Page.Url, body), prompt, fields, shot);
        }
        var html = Html ?? "";
        return new CheckoutChallengeView(ChallengeDetector.TypeOf(HtmlAction ?? "", html), ChallengeDetector.PromptFromHtml(html), ChallengeDetector.FieldsFromHtml(html), null);
    }

    public async Task<CheckoutFillResult> ContinueAsync(string? code, IReadOnlyDictionary<string, string>? fields, CancellationToken ct)
    {
        if (Page is not null)
        {
            if (!string.IsNullOrWhiteSpace(code))
                await ChromeCheckoutFiller.FillIfPresent(Page, ChallengeDetector.CodeSelectors, code);
            if (fields is not null)
            {
                foreach (var pair in fields)
                    await ChromeCheckoutFiller.FillIfPresent(Page, [$"input[name='{pair.Key}']", $"#{pair.Key}"], pair.Value);
            }
            var submit = Page.Locator("button[type='submit'], input[type='submit'], button:has-text('Verify'), button:has-text('Continue'), button:has-text('تحقق')").First;
            if (await submit.CountAsync() > 0) await submit.ClickAsync();
            await Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            return await ChromeCheckoutFiller.ClassifyAsync(Page, PaymentId, null);
        }
        if (Http is null || HtmlAction is null) return new CheckoutFillResult(false, "challenge_expired");
        var form = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(code)) form["code"] = code;
        if (fields is not null) foreach (var pair in fields) form[pair.Key] = pair.Value;
        using var posted = await Http.PostAsync(HtmlAction, new FormUrlEncodedContent(form), ct);
        var body = await posted.Content.ReadAsStringAsync(ct);
        Html = body;
        return HtmlFormCheckoutFiller.Classify(body, PaymentId, posted.RequestMessage?.RequestUri?.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        if (Page is not null) await Page.CloseAsync();
        if (Browser is not null) await Browser.CloseAsync();
        Playwright?.Dispose();
        Http?.Dispose();
    }
}

internal static class ChallengeDetector
{
    public static readonly string[] CodeSelectors =
    [
        "input[autocomplete='one-time-code']", "input[name='otp']", "input[name='code']", "input[name='challenge']",
        "input[id*='otp' i]", "input[name*='otp' i]"
    ];

    public static bool LooksLikeChallenge(string url, string body)
    {
        var text = url + "\n" + body;
        return Regex.IsMatch(text, "acs|3ds|3dsecure|three.?ds|cardinal|arcot", RegexOptions.IgnoreCase)
            || Regex.IsMatch(body, "one-time-code|name=['\"]otp['\"]|name=['\"]code['\"]", RegexOptions.IgnoreCase)
            || Regex.IsMatch(body, "verify|authentication|رمز التحقق|تحقق", RegexOptions.IgnoreCase)
               && Regex.IsMatch(body, "<input", RegexOptions.IgnoreCase);
    }

    public static string TypeOf(string url, string body) =>
        Regex.IsMatch(url + body, "3ds|3dsecure|acs", RegexOptions.IgnoreCase) ? "3ds"
        : Regex.IsMatch(body, "otp|one-time-code|رمز", RegexOptions.IgnoreCase) ? "otp"
        : "authentication";

    public static async Task<string> PromptAsync(IPage page)
    {
        var text = (await page.InnerTextAsync("body")).Trim();
        text = Regex.Replace(text, @"\b\d{13,19}\b", "");
        return text.Length <= 280 ? text : text[..280];
    }

    public static string PromptFromHtml(string html)
    {
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        text = Regex.Replace(text, @"\b\d{13,19}\b", "");
        return text.Length <= 280 ? text : text[..280];
    }

    public static async Task<IReadOnlyList<CheckoutChallengeField>> FieldsAsync(IPage page)
    {
        var fields = new List<CheckoutChallengeField>();
        foreach (var selector in CodeSelectors)
        {
            var field = page.Locator(selector).First;
            if (await field.CountAsync() == 0) continue;
            var name = await field.GetAttributeAsync("name") ?? "code";
            fields.Add(new CheckoutChallengeField(name, "Verification code", "text"));
            break;
        }
        if (fields.Count == 0) fields.Add(new CheckoutChallengeField("code", "Verification code", "text"));
        return fields;
    }

    public static IReadOnlyList<CheckoutChallengeField> FieldsFromHtml(string html)
    {
        var fields = new List<CheckoutChallengeField>();
        foreach (Match input in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var name = Attr(input.Value, "name");
            if (string.IsNullOrWhiteSpace(name) || name is "cardnumber" or "cardholder" or "expiry" or "cvv") continue;
            fields.Add(new CheckoutChallengeField(name, name, Attr(input.Value, "type") ?? "text"));
        }
        if (fields.Count == 0) fields.Add(new CheckoutChallengeField("code", "Verification code", "text"));
        return fields;
    }

    private static string? Attr(string tag, string name)
    {
        var match = Regex.Match(tag, name + "\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
}

internal static class BankChallengeCapture
{
    private static readonly HashSet<string> CardFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "cardnumber", "cardNumber", "card_number", "pan", "cvv", "cvc", "csc", "cardholder", "expiry"
    };

    public static async Task<BankChallengeLaunch?> FromPageAsync(IPage page)
    {
        var html = await page.ContentAsync();
        var captured = FromHtml(html, page.Url);
        if (captured is not null) return captured;
        foreach (var frame in page.Frames)
        {
            if (string.IsNullOrWhiteSpace(frame.Url) || frame.Url == "about:blank") continue;
            if (ChallengeDetector.LooksLikeChallenge(frame.Url, ""))
                return new BankChallengeLaunch("GET", frame.Url, new Dictionary<string, string>());
        }
        return string.IsNullOrWhiteSpace(page.Url) ? null : new BankChallengeLaunch("GET", page.Url, new Dictionary<string, string>());
    }

    public static BankChallengeLaunch? FromHtml(string html, string baseUrl)
    {
        var form = Regex.Match(html, "<form\\b[^>]*>.*?</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (form.Success && Regex.IsMatch(form.Value, "creq|pareq|threeDSSessionData|name=['\"]md['\"]|termurl", RegexOptions.IgnoreCase))
        {
            var action = Attr(form.Value, "action") ?? baseUrl;
            if (Uri.TryCreate(new Uri(baseUrl), action, out var absolute)) action = absolute.ToString();
            var method = (Attr(form.Value, "method") ?? "post").Equals("get", StringComparison.OrdinalIgnoreCase) ? "GET" : "POST";
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match input in Regex.Matches(form.Value, "<input\\b[^>]*>", RegexOptions.IgnoreCase))
            {
                var name = Attr(input.Value, "name");
                if (string.IsNullOrWhiteSpace(name) || CardFields.Contains(name)) continue;
                fields[name] = Attr(input.Value, "value") ?? "";
            }
            return new BankChallengeLaunch(method, action, fields);
        }
        var iframe = Regex.Match(html, "<iframe\\b[^>]*src=['\"]([^'\"]+)['\"]", RegexOptions.IgnoreCase);
        if (iframe.Success && Uri.TryCreate(new Uri(baseUrl), iframe.Groups[1].Value, out var frameUrl))
            return new BankChallengeLaunch("GET", frameUrl.ToString(), new Dictionary<string, string>());
        return null;
    }

    private static string? Attr(string tag, string name)
    {
        var match = Regex.Match(tag, name + "\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
}

internal static class ChromeCheckoutFiller
{
    public static async Task<CheckoutFillResult> FillAsync(CheckoutFillRequest request, ConcurrentDictionary<string, LiveChallenge> sessions, CancellationToken ct)
    {
        var chrome = FindChrome();
        if (chrome is null) return new CheckoutFillResult(false, "browser_unavailable");
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(LaunchOptions(chrome));
        var page = await browser.NewPageAsync();
        page.SetDefaultTimeout(15000);
        try
        {
            await page.GotoAsync(request.CheckoutUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            if (!HostMatches(page.Url, request.MerchantHost))
            {
                await browser.CloseAsync(); playwright.Dispose();
                return new CheckoutFillResult(false, "checkout_host_mismatch");
            }
            var paymentForm = await FindPaymentFormAsync(page);
            if (paymentForm is null)
            {
                await browser.CloseAsync(); playwright.Dispose();
                return new CheckoutFillResult(false, "checkout_form_not_found");
            }
            var checkoutTotal = MerchantCheckoutAdapters.ReadTotalMinor(await page.ContentAsync());
            if (checkoutTotal is { } total && !MerchantCheckoutAdapters.AmountAllowed(request.AmountMinor, total, request.OverageCapMinor))
            {
                await browser.CloseAsync(); playwright.Dispose();
                return new CheckoutFillResult(false, "amount_mismatch");
            }
            if (paymentForm.Cvv is not null && paymentForm.CvvRequired && string.IsNullOrWhiteSpace(request.Cvv))
            {
                await browser.CloseAsync(); playwright.Dispose();
                return new CheckoutFillResult(false, "needs_cvv");
            }
            await paymentForm.Number.FillAsync(request.Pan);
            if (paymentForm.Name is not null) await paymentForm.Name.FillAsync(request.CardholderName);
            var expiry = $"{request.ExpiryMonth:00}/{request.ExpiryYear % 100:00}";
            if (paymentForm.Expiry is not null) await paymentForm.Expiry.FillAsync(expiry);
            if (paymentForm.ExpiryMonth is not null) await paymentForm.ExpiryMonth.FillAsync(request.ExpiryMonth.ToString("00"));
            if (paymentForm.ExpiryYear is not null) await paymentForm.ExpiryYear.FillAsync(request.ExpiryYear.ToString());
            if (paymentForm.Cvv is not null && !string.IsNullOrWhiteSpace(request.Cvv))
                await paymentForm.Cvv.FillAsync(request.Cvv);
            if (paymentForm.Submit is null)
            {
                await browser.CloseAsync(); playwright.Dispose();
                return new CheckoutFillResult(false, "checkout_submit_missing");
            }
            await paymentForm.Submit.ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            var classified = await ClassifyAsync(page, request.PaymentId, request.Pan);
            if (classified.Status == "needs_customer_action")
            {
                var token = ConversationStore.NewWalletToken();
                var session = new LiveChallenge
                {
                    PaymentId = request.PaymentId,
                    ExpiresAt = DateTimeOffset.UtcNow + WalletCardVaultRules.ChallengeLifetime,
                    Playwright = playwright,
                    Browser = browser,
                    Page = page,
                    Launch = await BankChallengeCapture.FromPageAsync(page),
                    LaunchTokenHash = ConversationStore.WalletHash(token)
                };
                sessions[request.PaymentId] = session;
                return classified with { Challenge = await session.DescribeAsync(ct), LaunchToken = token };
            }
            await browser.CloseAsync(); playwright.Dispose();
            return classified;
        }
        catch
        {
            await browser.CloseAsync(); playwright.Dispose();
            throw;
        }
    }

    public static async Task<CheckoutFillResult> ClassifyAsync(IPage page, string paymentId, string? pan)
    {
        var body = await page.ContentAsync();
        if (pan is not null && body.Contains(pan, StringComparison.Ordinal))
            return new CheckoutFillResult(false, "checkout_echoed_card");
        if (await ConfirmedAsync(page, body)) return new CheckoutFillResult(true, "filled");
        if (body.Contains("declined", StringComparison.OrdinalIgnoreCase) || body.Contains("failed", StringComparison.OrdinalIgnoreCase))
            return new CheckoutFillResult(false, "failed");
        if (ChallengeDetector.LooksLikeChallenge(page.Url, body) || await HasChallengeFrameAsync(page))
            return new CheckoutFillResult(false, "needs_customer_action");
        return new CheckoutFillResult(false, "checkout_not_confirmed");
    }

    public static async Task FillIfPresent(IPage page, string[] selectors, string value)
    {
        foreach (var selector in selectors)
        {
            var field = page.Locator(selector).First;
            if (await field.CountAsync() == 0) continue;
            await field.FillAsync(value);
            return;
        }
    }

    private static readonly string[] CvvSelectors =
    [
        "input[autocomplete='cc-csc']", "input[name='cvv']", "input[name='cvc']", "input[name='csc']",
        "input[name='securityCode']", "input[name='security_code']", "#card-cvv"
    ];

    private static readonly string[] NumberSelectors =
    [
        "input[autocomplete='cc-number']", "input[name='cardnumber']", "input[name='cardNumber']", "input[name='card_number']", "#card-number", "#repay-checkout-number"
    ];
    private static readonly string[] NameSelectors =
    [
        "input[autocomplete='cc-name']", "input[name='ccname']", "input[name='cardholder']", "input[name='cardholderName']", "#cardholder-name"
    ];
    private static readonly string[] ExpirySelectors =
    [
        "input[autocomplete='cc-exp']", "input[name='exp']", "input[name='expiry']", "#card-expiry"
    ];
    private static readonly string[] ExpiryMonthSelectors =
    [
        "input[autocomplete='cc-exp-month']", "input[name='exp_month']", "input[name='expiryMonth']"
    ];
    private static readonly string[] ExpiryYearSelectors =
    [
        "input[autocomplete='cc-exp-year']", "input[name='exp_year']", "input[name='expiryYear']"
    ];
    private static readonly string[] ConfirmationSelectors =
    [
        "[data-payment-confirmation]", "[data-order-status='paid']", ".order-received", "#order-received", "#payment-confirmation"
    ];

    private sealed record PaymentForm(ILocator Number, ILocator? Name, ILocator? Expiry, ILocator? ExpiryMonth, ILocator? ExpiryYear, ILocator? Cvv, bool CvvRequired, ILocator? Submit);

    private static async Task<PaymentForm?> FindPaymentFormAsync(IPage page)
    {
        foreach (var frame in page.Frames)
        {
            var number = await VisibleFieldAsync(frame, NumberSelectors);
            if (number is null) continue;
            var scope = await FormScopeAsync(number, frame);
            var expiry = await VisibleFieldAsync(scope, ExpirySelectors);
            var month = await VisibleFieldAsync(scope, ExpiryMonthSelectors);
            var year = await VisibleFieldAsync(scope, ExpiryYearSelectors);
            if (expiry is null && (month is null || year is null)) continue;
            var cvv = await VisibleFieldAsync(scope, CvvSelectors);
            var required = cvv is not null && (await cvv.GetAttributeAsync("required") is not null
                || string.Equals(await cvv.GetAttributeAsync("aria-required"), "true", StringComparison.OrdinalIgnoreCase));
            var submit = scope.Locator("button[type='submit'], input[type='submit'], button:has-text('Pay'), button:has-text('ادفع')").First;
            return new PaymentForm(number, await VisibleFieldAsync(scope, NameSelectors), expiry, month, year, cvv, required,
                await submit.CountAsync() > 0 ? submit : null);
        }
        return null;
    }

    private static async Task<ILocator> FormScopeAsync(ILocator field, IFrame frame)
    {
        var form = field.Locator("xpath=ancestor::form[1]");
        return await form.CountAsync() > 0 ? form : frame.Locator("body");
    }

    private static async Task<ILocator?> VisibleFieldAsync(ILocator scope, string[] selectors)
    {
        foreach (var selector in selectors)
        {
            var field = scope.Locator(selector).First;
            if (await field.CountAsync() == 0) continue;
            if (!await field.IsVisibleAsync()) continue;
            return field;
        }
        return null;
    }

    private static async Task<ILocator?> VisibleFieldAsync(IFrame frame, string[] selectors) =>
        await VisibleFieldAsync(frame.Locator("body"), selectors);

    private static async Task<bool> ConfirmedAsync(IPage page, string body)
    {
        if (PathConfirmed(page.Url)) return true;
        foreach (var selector in ConfirmationSelectors)
        {
            var marker = page.Locator(selector).First;
            if (await marker.CountAsync() > 0 && await marker.IsVisibleAsync()) return true;
        }
        return GatewayConfirmed(body);
    }

    internal static bool PathConfirmed(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Equals("order-received", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("thank-you", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("thankyou", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("receipt", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("order-confirmation", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool GatewayConfirmed(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '[')) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            foreach (var name in new[] { "status", "result", "paymentStatus" })
            {
                if (!doc.RootElement.TryGetProperty(name, out var value) || value.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var status = value.GetString();
                if (status is "paid" or "succeeded" or "captured" or "approved") return true;
            }
        }
        catch (System.Text.Json.JsonException) { }
        return false;
    }

    private static async Task<bool> HasChallengeFrameAsync(IPage page)
    {
        foreach (var frame in page.Frames)
        {
            if (ChallengeDetector.LooksLikeChallenge(frame.Url, "")) return true;
        }
        return false;
    }

    private static bool HostMatches(string url, string merchantHost) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.IdnHost.Equals(merchantHost, StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith("." + merchantHost, StringComparison.OrdinalIgnoreCase)
            || uri.IsLoopback);

    internal static async Task<(bool Launched, string Detail)> ProbeAsync()
    {
        var chrome = FindChrome();
        if (chrome is null) return (false, "no usable Chrome binary");
        try
        {
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(LaunchOptions(chrome));
            var page = await browser.NewPageAsync();
            await page.GotoAsync("about:blank");
            return (true, chrome);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    internal static BrowserTypeLaunchOptions LaunchOptions(string chrome) => new()
    {
        Headless = true,
        ExecutablePath = chrome,
        Args = ["--no-sandbox", "--disable-setuid-sandbox", "--disable-dev-shm-usage", "--disable-gpu"]
    };

    internal static string? FindChrome()
    {
        foreach (var path in new[]
        {
            Environment.GetEnvironmentVariable("CHROME_PATH"),
            "/opt/google/chrome/chrome",
            "/usr/bin/google-chrome-stable",
            "/usr/bin/google-chrome",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser"
        })
        {
            var resolved = ResolveChrome(path);
            if (resolved is null) continue;
            if (IsSnapStub(resolved) || !ReportsChromeVersion(resolved)) continue;
            return resolved;
        }
        return null;
    }

    private static string? ResolveChrome(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            var target = File.ResolveLinkTarget(full, true)?.FullName ?? full;
            if (target.EndsWith("google-chrome", StringComparison.Ordinal) || target.EndsWith("google-chrome-stable", StringComparison.Ordinal))
            {
                var binary = Path.Combine(Path.GetDirectoryName(target) ?? "", "chrome");
                if (File.Exists(binary)) return binary;
            }
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsSnapStub(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[8192];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            return text.StartsWith("#!", StringComparison.Ordinal)
                && (text.Contains("/snap/", StringComparison.Ordinal)
                    || text.Contains("snap install", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool ReportsChromeVersion(string path)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            process.WaitForExit();
            var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            return process.ExitCode == 0 && output.Contains("Chrom", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or IOException
            or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal static class HtmlFormCheckoutFiller
{
    public static async Task<CheckoutFillResult> FillAsync(CheckoutFillRequest request, bool allowLoopback, ConcurrentDictionary<string, LiveChallenge> sessions, CancellationToken ct)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true, UseCookies = true };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var get = await http.GetAsync(request.CheckoutUrl, ct);
        if (!get.IsSuccessStatusCode) { http.Dispose(); return new CheckoutFillResult(false, "checkout_unreachable"); }
        var html = await get.Content.ReadAsStringAsync(ct);
        var paymentHtml = PaymentFormHtml(html);
        if (paymentHtml is null) { http.Dispose(); return new CheckoutFillResult(false, "checkout_form_not_found"); }
        html = paymentHtml;
        var cvv = FindCvv(html);
        if (cvv.Present && cvv.Required && string.IsNullOrWhiteSpace(request.Cvv))
        {
            http.Dispose();
            return new CheckoutFillResult(false, "needs_cvv");
        }
        var action = FormAction(html, request.CheckoutUrl);
        if (!WalletCardVaultRules.TryCheckoutUrl(action, request.MerchantHost, allowLoopback, out var postUrl)
            && !(allowLoopback && Uri.TryCreate(action, UriKind.Absolute, out var loop) && loop.IsLoopback))
        {
            http.Dispose();
            return new CheckoutFillResult(false, "checkout_form_rejected");
        }
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match input in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var name = Attr(input.Value, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            fields[name] = Attr(input.Value, "value") ?? "";
        }
        Assign(fields, html, request.Pan, "cc-number", "cardnumber", "cardNumber", "card_number", "pan");
        Assign(fields, html, request.CardholderName, "cc-name", "ccname", "cardholder", "cardholderName", "name");
        Assign(fields, html, $"{request.ExpiryMonth:00}/{request.ExpiryYear % 100:00}", "cc-exp", "expiry", "exp");
        Assign(fields, html, request.ExpiryMonth.ToString("00"), "cc-exp-month", "exp_month", "expiryMonth");
        Assign(fields, html, request.ExpiryYear.ToString(), "cc-exp-year", "exp_year", "expiryYear");
        if (!string.IsNullOrWhiteSpace(request.Cvv))
            Assign(fields, html, request.Cvv, "cc-csc", "cvv", "cvc", "csc", "securityCode", "security_code");
        if (!fields.Values.Any(v => v == request.Pan)) { http.Dispose(); return new CheckoutFillResult(false, "checkout_fields_missing"); }
        using var posted = await http.PostAsync(postUrl, new FormUrlEncodedContent(fields), ct);
        var body = await posted.Content.ReadAsStringAsync(ct);
        if (body.Contains(request.Pan, StringComparison.Ordinal)) { http.Dispose(); return new CheckoutFillResult(false, "checkout_echoed_card"); }
        var classified = Classify(body, request.PaymentId, posted.RequestMessage?.RequestUri?.ToString());
        if (classified.Status == "needs_customer_action")
        {
            var next = FormAction(body, postUrl);
            var token = ConversationStore.NewWalletToken();
            var session = new LiveChallenge
            {
                PaymentId = request.PaymentId,
                ExpiresAt = DateTimeOffset.UtcNow + WalletCardVaultRules.ChallengeLifetime,
                Http = http,
                HtmlAction = next,
                Html = body,
                Launch = BankChallengeCapture.FromHtml(body, next),
                LaunchTokenHash = ConversationStore.WalletHash(token)
            };
            sessions[request.PaymentId] = session;
            return classified with { Challenge = await session.DescribeAsync(ct), LaunchToken = token };
        }
        http.Dispose();
        return classified;
    }

    public static CheckoutFillResult Classify(string body, string paymentId, string? url = null)
    {
        if (ChallengeDetector.LooksLikeChallenge(url ?? "", body))
            return new CheckoutFillResult(false, "needs_customer_action");
        var completed = ChromeCheckoutFiller.PathConfirmed(url)
            || ChromeCheckoutFiller.GatewayConfirmed(body)
            || Regex.IsMatch(body, "data-payment-confirmation|data-order-status=['\"]paid['\"]|class=['\"][^'\"]*order-received|id=['\"]order-received['\"]|id=['\"]payment-confirmation['\"]", RegexOptions.IgnoreCase);
        return new CheckoutFillResult(completed, completed ? "filled" : "checkout_not_confirmed");
    }

    private static string? PaymentFormHtml(string html)
    {
        foreach (Match form in Regex.Matches(html, "<form\\b[^>]*>.*?</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var hasNumber = Regex.IsMatch(form.Value, "autocomplete=['\"]cc-number['\"]|name=['\"](?:cardnumber|cardNumber|card_number|pan)['\"]|id=['\"](?:card-number|repay-checkout-number)['\"]", RegexOptions.IgnoreCase);
            var hasExpiry = Regex.IsMatch(form.Value, "autocomplete=['\"]cc-exp['\"]|name=['\"](?:exp|expiry)['\"]|id=['\"]card-expiry['\"]", RegexOptions.IgnoreCase)
                || (Regex.IsMatch(form.Value, "autocomplete=['\"]cc-exp-month['\"]|name=['\"](?:exp_month|expiryMonth)['\"]", RegexOptions.IgnoreCase)
                    && Regex.IsMatch(form.Value, "autocomplete=['\"]cc-exp-year['\"]|name=['\"](?:exp_year|expiryYear)['\"]", RegexOptions.IgnoreCase));
            if (hasNumber && hasExpiry) return form.Value;
        }
        return null;
    }

    private static (bool Present, bool Required) FindCvv(string html)
    {
        var match = Regex.Match(html, "<input\\b[^>]*(cc-csc|cvv|cvc|security)[^>]*>", RegexOptions.IgnoreCase);
        if (!match.Success) return (false, false);
        return (true, match.Value.Contains("required", StringComparison.OrdinalIgnoreCase));
    }

    private static void Assign(Dictionary<string, string> fields, string html, string value, params string[] keys)
    {
        foreach (var key in keys)
        {
            var match = fields.Keys.FirstOrDefault(name => name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (match is not null) { fields[match] = value; return; }
            if (html.Contains($"autocomplete=\"{key}\"", StringComparison.OrdinalIgnoreCase)
                || html.Contains($"autocomplete='{key}'", StringComparison.OrdinalIgnoreCase))
            {
                var named = Regex.Match(html, $"<input\\b[^>]*autocomplete=['\"]{Regex.Escape(key)}['\"][^>]*>", RegexOptions.IgnoreCase);
                var name = named.Success ? Attr(named.Value, "name") : null;
                if (!string.IsNullOrWhiteSpace(name)) { fields[name] = value; return; }
            }
        }
    }

    private static string FormAction(string html, string fallback)
    {
        var form = Regex.Match(html, "<form\\b[^>]*>", RegexOptions.IgnoreCase);
        var action = form.Success ? Attr(form.Value, "action") : null;
        if (string.IsNullOrWhiteSpace(action)) return fallback;
        return Uri.TryCreate(new Uri(fallback), action, out var absolute) ? absolute.ToString() : fallback;
    }

    private static string? Attr(string tag, string name)
    {
        var match = Regex.Match(tag, name + "\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
}
