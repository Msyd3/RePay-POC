using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;

namespace RePay.WhatsAppPoc.Services;

// Noon Saudi's public storefront uses a locale-scoped cart and a sign-in dialog
// on the cart itself. This adapter only prepares a cart; it never signs in,
// collects credentials, fills card data, or submits payment.
internal static class NoonCheckoutNavigation
{
    internal const string LoginInput = "input#emailInput:is([type='text'],[type='email'],[type='tel'])";
    internal const string QuantityInput = "input[data-qa='item-quantity-input']";
    private static readonly Regex ProductPath = new(@"^/(saudi-en|saudi-ar)/[^/]+/(?<sku>[A-Za-z0-9]+)\/p/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (string Market, string Sku, string Offer)? Identity(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port != 443 || uri.UserInfo.Length != 0 || uri.IdnHost is not ("noon.com" or "www.noon.com")) return null;
        var path = ProductPath.Match(uri.AbsolutePath);
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (!path.Success || !query.TryGetValue("o", out var offers) || offers.Count != 1
            || offers[0] is not { } offer || !Regex.IsMatch(offer, @"^[A-Za-z0-9_-]{1,128}$")) return null;
        return (path.Groups[1].Value.ToLowerInvariant(), path.Groups["sku"].Value.ToUpperInvariant(), offer);
    }

    public static bool MatchesProduct(string requested, string candidate)
        => Identity(requested) is { } expected && Identity(candidate) is { } found && expected == found;

    public static string? CartUrl(string productUrl)
        => Identity(productUrl) is { } item ? $"{new Uri(productUrl).GetLeftPart(UriPartial.Authority)}/{item.Market}/cart/" : null;

    public static bool IsSaudiProductPage(string url) => Identity(url) is not null;

    public static bool IsCart(string url, string productUrl)
        => CartUrl(productUrl) is { } cart && Uri.TryCreate(url, UriKind.Absolute, out var current)
            && current.GetLeftPart(UriPartial.Path).TrimEnd('/').Equals(cart.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public static async Task<bool> IsLoginDialogAsync(IPage page)
    {
        var fields = page.Locator(LoginInput);
        foreach (var field in await fields.AllAsync())
            if (await field.IsVisibleAsync() && await field.IsEnabledAsync()) return true;
        return false;
    }

    // The product slug can change between PDP and cart; bind to the same Saudi
    // market, SKU and seller offer, not the title or a similarly priced item.
    public static async Task<bool> VerifyCartAsync(IPage page, CheckoutPrepareRequest request)
    {
        if (!IsCart(page.Url, request.ProductUrl)) return false;
        var inputs = page.Locator(QuantityInput + ":visible");
        try { await inputs.First.WaitForAsync(new LocatorWaitForOptions { Timeout = 7000 }); }
        catch (TimeoutException) { return false; }
        if (await inputs.CountAsync() != 1 || !int.TryParse(await inputs.First.InputValueAsync(), out var quantity)
            || quantity != request.Quantity) return false;
        // Noon exposes image and title links for the cart line, as well as
        // recommendation links elsewhere. Require the matching link in the
        // same ancestor that contains the quantity input and remove control.
        var line = inputs.First.Locator("xpath=ancestor::*[.//button[@aria-label='Remove item'] and .//a[contains(@href, '/p/')]][1]");
        if (await line.CountAsync() != 1) return false;
        var products = new HashSet<(string Market, string Sku, string Offer)>();
        foreach (var link in await line.Locator("a[href]").AllAsync())
        {
            var href = await link.GetAttributeAsync("href");
            if (href is not null && Uri.TryCreate(new Uri(page.Url), href, out var target) && Identity(target.AbsoluteUri) is { } item)
                products.Add(item);
        }
        return products.Count == 1 && Identity(request.ProductUrl) is { } wanted && products.Contains(wanted);
    }
}
