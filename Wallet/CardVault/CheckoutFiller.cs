using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace RePay.WhatsAppPoc.Services;

// Tries a headless browser first, then a same-origin HTML form post.
// Card values stay inside this process and are never returned to the agent.
public sealed class CompositeCheckoutFiller(IOptions<RePayOptions> options, ILogger<CompositeCheckoutFiller> log) : ICheckoutFiller
{
    public async Task<CheckoutFillResult> FillAndSubmitAsync(CheckoutFillRequest request, CancellationToken ct)
    {
        if (!WalletCardVaultRules.TryCheckoutUrl(request.CheckoutUrl, request.MerchantHost, options.Value.WalletCheckoutAllowLoopback, out _))
            return new CheckoutFillResult(false, "checkout_url_rejected");
        try
        {
            var chrome = await ChromeCheckoutFiller.FillAsync(request, ct);
            if (chrome.Completed || chrome.Status != "browser_unavailable") return chrome;
        }
        catch (Exception ex)
        {
            log.LogInformation("Headless checkout fill unavailable: {Reason}", ex.GetType().Name);
        }
        return await HtmlFormCheckoutFiller.FillAsync(request, options.Value.WalletCheckoutAllowLoopback, ct);
    }
}

internal static class ChromeCheckoutFiller
{
    public static async Task<CheckoutFillResult> FillAsync(CheckoutFillRequest request, CancellationToken ct)
    {
        var chrome = FindChrome();
        if (chrome is null) return new CheckoutFillResult(false, "browser_unavailable");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            ExecutablePath = chrome,
            Args = ["--no-sandbox", "--disable-dev-shm-usage"]
        });
        var page = await browser.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(request.CheckoutUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        if (!HostMatches(page.Url, request.MerchantHost)) return new CheckoutFillResult(false, "checkout_host_mismatch");
        await FillIfPresent(page, ["input[autocomplete='cc-number']", "input[name='cardnumber']", "input[name='cardNumber']", "input[name='card_number']", "#card-number", "#repay-checkout-number"], request.Pan);
        await FillIfPresent(page, ["input[autocomplete='cc-name']", "input[name='ccname']", "input[name='cardholder']", "input[name='cardholderName']", "#cardholder-name"], request.CardholderName);
        var expiry = $"{request.ExpiryMonth:00}/{request.ExpiryYear % 100:00}";
        await FillIfPresent(page, ["input[autocomplete='cc-exp']", "input[name='exp']", "input[name='expiry']", "#card-expiry"], expiry);
        await FillIfPresent(page, ["input[autocomplete='cc-exp-month']", "input[name='exp_month']", "input[name='expiryMonth']"], request.ExpiryMonth.ToString("00"));
        await FillIfPresent(page, ["input[autocomplete='cc-exp-year']", "input[name='exp_year']", "input[name='expiryYear']"], request.ExpiryYear.ToString());
        var submit = page.Locator("button[type='submit'], input[type='submit'], button:has-text('Pay'), button:has-text('ادفع')").First;
        if (await submit.CountAsync() == 0) return new CheckoutFillResult(false, "checkout_submit_missing");
        await submit.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        var body = await page.ContentAsync();
        if (VaultCardCrypto.ContainsCardSecret(body) && body.Contains(request.Pan, StringComparison.Ordinal))
            return new CheckoutFillResult(false, "checkout_echoed_card");
        var completed = body.Contains("paid", StringComparison.OrdinalIgnoreCase)
            || body.Contains("success", StringComparison.OrdinalIgnoreCase)
            || body.Contains("تم الدفع", StringComparison.Ordinal)
            || page.Url.Contains("success", StringComparison.OrdinalIgnoreCase)
            || page.Url.Contains("receipt", StringComparison.OrdinalIgnoreCase);
        return new CheckoutFillResult(completed, completed ? "filled" : "checkout_not_confirmed");
    }

    private static async Task FillIfPresent(IPage page, string[] selectors, string value)
    {
        foreach (var selector in selectors)
        {
            var field = page.Locator(selector).First;
            if (await field.CountAsync() == 0) continue;
            await field.FillAsync(value);
            return;
        }
    }

    private static bool HostMatches(string url, string merchantHost) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.IdnHost.Equals(merchantHost, StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith("." + merchantHost, StringComparison.OrdinalIgnoreCase)
            || uri.IsLoopback);

    private static string? FindChrome()
    {
        foreach (var path in new[]
        {
            Environment.GetEnvironmentVariable("CHROME_PATH"),
            "/usr/bin/google-chrome-stable",
            "/usr/bin/google-chrome",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser"
        })
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            if (IsSnapStub(path) || !ReportsChromeVersion(path)) continue;
            return path;
        }
        return null;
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
    public static async Task<CheckoutFillResult> FillAsync(CheckoutFillRequest request, bool allowLoopback, CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = true, UseCookies = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var get = await http.GetAsync(request.CheckoutUrl, ct);
        if (!get.IsSuccessStatusCode) return new CheckoutFillResult(false, "checkout_unreachable");
        var html = await get.Content.ReadAsStringAsync(ct);
        var action = FormAction(html, request.CheckoutUrl);
        if (!WalletCardVaultRules.TryCheckoutUrl(action, request.MerchantHost, allowLoopback, out var postUrl)
            && !(allowLoopback && Uri.TryCreate(action, UriKind.Absolute, out var loop) && loop.IsLoopback))
            return new CheckoutFillResult(false, "checkout_form_rejected");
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
        if (!fields.Values.Any(v => v == request.Pan)) return new CheckoutFillResult(false, "checkout_fields_missing");
        using var posted = await http.PostAsync(postUrl, new FormUrlEncodedContent(fields), ct);
        var body = await posted.Content.ReadAsStringAsync(ct);
        if (body.Contains(request.Pan, StringComparison.Ordinal)) return new CheckoutFillResult(false, "checkout_echoed_card");
        var completed = posted.IsSuccessStatusCode && (
            body.Contains("paid", StringComparison.OrdinalIgnoreCase)
            || body.Contains("success", StringComparison.OrdinalIgnoreCase)
            || body.Contains("تم الدفع", StringComparison.Ordinal));
        return new CheckoutFillResult(completed, completed ? "filled" : "checkout_not_confirmed");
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
