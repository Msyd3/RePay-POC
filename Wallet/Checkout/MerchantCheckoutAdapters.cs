using System.Globalization;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

public static class MerchantCheckoutAdapters
{
    public static string DetectPlatform(string url, string html)
    {
        var text = url + "\n" + html;
        if (Regex.IsMatch(text, "cdn\\.shopify\\.com|Shopify\\.theme|shopify-section|/cart\\.js", RegexOptions.IgnoreCase))
            return "shopify";
        if (Regex.IsMatch(text, "salla\\.sa|salla\\.network|s-add-to-cart|salla-add", RegexOptions.IgnoreCase))
            return "salla";
        if (Regex.IsMatch(text, "zid\\.store|zid\\.sa|zid-add-to-cart", RegexOptions.IgnoreCase))
            return "zid";
        if (Regex.IsMatch(text, "woocommerce|add-to-cart|wp-content/plugins/woocommerce", RegexOptions.IgnoreCase))
            return "woocommerce";
        return "generic";
    }

    public static string? ShopifyCartPath(string html, int quantity)
    {
        var variant = Regex.Match(html, "name=[\"']id[\"'][^>]*value=[\"'](\\d+)[\"']|\"variantId\"\\s*:\\s*(\\d+)|variant=(\\d+)", RegexOptions.IgnoreCase);
        var id = variant.Groups.Cast<Group>().Skip(1).Select(g => g.Value).FirstOrDefault(v => v.Length > 0);
        if (id is null) return null;
        var qty = quantity < 1 ? 1 : quantity;
        return "/cart/" + id + ":" + qty;
    }

    public static string? WooCartPath(string url, string html, int quantity)
    {
        var id = Regex.Match(html, "add-to-cart=(\\d+)|name=[\"']add-to-cart[\"'][^>]*value=[\"'](\\d+)[\"']|data-product_id=[\"'](\\d+)[\"']", RegexOptions.IgnoreCase);
        var productId = id.Groups.Cast<Group>().Skip(1).Select(g => g.Value).FirstOrDefault(v => v.Length > 0);
        if (productId is null) return null;
        var qty = quantity < 1 ? 1 : quantity;
        var join = url.Contains('?') ? "&" : "?";
        return url.Split('#')[0] + join + "add-to-cart=" + productId + "&quantity=" + qty;
    }

    public static bool LooksOutOfStock(string html) =>
        Regex.IsMatch(html, "out of stock|sold out|نفدت الكمية|غير متوفر|غير متاح", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(html, "add to cart|أضف إلى السلة|اضافة للسلة", RegexOptions.IgnoreCase);

    public static bool LooksLikeLoginWall(string url, string html) =>
        Regex.IsMatch(url, "/login|/signin|/account/login|/auth", RegexOptions.IgnoreCase)
        || (Regex.IsMatch(html, "type=[\"']password[\"']", RegexOptions.IgnoreCase)
            && Regex.IsMatch(html, "تسجيل الدخول|sign in|log in|login", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(html, "autocomplete=[\"']cc-number[\"']", RegexOptions.IgnoreCase));

    public static bool LooksLikeSignupWall(string url, string html) =>
        Regex.IsMatch(url, "/register|/signup|/account/register", RegexOptions.IgnoreCase)
        || Regex.IsMatch(html, "إنشاء حساب|create account|sign up|register", RegexOptions.IgnoreCase)
           && Regex.IsMatch(html, "type=[\"']password[\"']", RegexOptions.IgnoreCase);

    public static bool LooksLikeVerificationWall(string html) =>
        Regex.IsMatch(html, "captcha|recaptcha|hcaptcha|رمز التحقق|one-time|otp", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(html, "autocomplete=[\"']cc-number[\"']|name=[\"']cardnumber[\"']", RegexOptions.IgnoreCase);

    public static bool NeedsShipping(string html) =>
        Regex.IsMatch(html, "shipping address|عنوان الشحن|عنوان التوصيل|name=[\"'](address|street|city|district)[\"']|autocomplete=[\"'](street-address|address-line1|postal-code)[\"']", RegexOptions.IgnoreCase);

    public static bool NeedsUnfilledCheckoutDetails(string html)
    {
        foreach (Match input in Regex.Matches(html, "<(input|textarea)\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var tag = input.Value;
            if (Regex.IsMatch(tag, "type=[\"'](hidden|submit|button|checkbox|radio|password)[\"']", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(tag, "autocomplete=[\"']cc-", RegexOptions.IgnoreCase)) continue;
            var identity = tag;
            if (!Regex.IsMatch(identity, "email|phone|mobile|tel|address|street|city|district|postal|postcode|zip|full.?name|first.?name|last.?name|عنوان|جوال", RegexOptions.IgnoreCase))
                continue;
            var value = Regex.Match(tag, "value=[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase);
            if (!value.Success || string.IsNullOrWhiteSpace(value.Groups[1].Value)) return true;
        }
        return false;
    }

    public static bool AlreadyInCheckout(string url, string html) =>
        Regex.IsMatch(url, "/checkout|/cart", RegexOptions.IgnoreCase)
        || NeedsShipping(html)
        || Regex.IsMatch(html, "autocomplete=[\"']cc-number[\"']|name=[\"']cardnumber[\"']", RegexOptions.IgnoreCase);

    public static bool VariantMissing(string html, string? variant)
    {
        if (string.IsNullOrWhiteSpace(variant)) return false;
        return !html.Contains(variant.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static long? ReadTotalMinor(string html)
    {
        var labeled = Regex.Match(html, "(?:grand total|order total|الإجمالي|المجموع الكلي|total)[^0-9]{0,40}([0-9]+(?:[\\.,][0-9]{1,2})?)", RegexOptions.IgnoreCase);
        if (!labeled.Success)
            labeled = Regex.Match(html, "([0-9]+(?:[\\.,][0-9]{1,2})?)\\s*(?:ر\\.?س|SAR|﷼)", RegexOptions.IgnoreCase);
        if (!labeled.Success) return null;
        var raw = labeled.Groups[1].Value.Replace(",", "");
        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)) return null;
        return (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }

    public static bool AmountAllowed(long approvedMinor, long totalMinor, long capMinor) =>
        totalMinor > 0 && totalMinor <= approvedMinor + Math.Max(0, capMinor);

    public static bool HostAllowed(string url, string merchantHost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.IdnHost;
        return host.Equals(merchantHost, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + merchantHost, StringComparison.OrdinalIgnoreCase)
            || uri.IsLoopback;
    }

    public static IReadOnlyList<ProductSearchHit> ParseStoreResults(string html, string storeBase, string merchantName)
    {
        var hits = new List<ProductSearchHit>();
        if (!Uri.TryCreate(storeBase, UriKind.Absolute, out var origin)) return hits;
        foreach (Match link in Regex.Matches(html, "<a\\b[^>]*href=[\"']([^\"']+)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            if (!Uri.TryCreate(origin, link.Groups[1].Value, out var product) || !HostAllowed(product.ToString(), origin.IdnHost))
                continue;
            var path = product.AbsolutePath;
            if (!Regex.IsMatch(path, "/product|/products/|/p/", RegexOptions.IgnoreCase)) continue;
            var title = Regex.Replace(link.Groups[2].Value, "<[^>]+>", " ");
            title = Regex.Replace(title, "\\s+", " ").Trim();
            if (title.Length < 2) continue;
            var windowStart = Math.Max(0, link.Index - 80);
            var window = html.Substring(windowStart, Math.Min(html.Length - windowStart, link.Length + 240));
            var price = ReadTotalMinor(window);
            if (price is null) continue;
            var image = Regex.Match(window, "<img\\b[^>]*src=[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase);
            hits.Add(new ProductSearchHit(title, price.Value / 100m, "SAR", merchantName, origin.IdnHost, product.GetLeftPart(UriPartial.Path),
                image.Success && Uri.TryCreate(origin, image.Groups[1].Value, out var img) ? img.ToString() : null));
            if (hits.Count == 8) break;
        }
        return hits;
    }
}

public sealed record ProductSearchHit(string Title, decimal Price, string Currency, string MerchantName, string MerchantHost, string ProductUrl, string? ImageUrl);
