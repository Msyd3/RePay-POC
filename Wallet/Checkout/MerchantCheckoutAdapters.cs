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

    public static string? ShopifyCartPath(string html, int quantity, string? productUrl = null)
    {
        var id = QueryVariant(productUrl) ?? HtmlVariant(html) ?? FirstAvailableVariant(html);
        if (id is null) return null;
        var qty = quantity < 1 ? 1 : quantity;
        return "/cart/" + id + ":" + qty;
    }

    private static string? QueryVariant(string? productUrl)
    {
        if (!Uri.TryCreate(productUrl, UriKind.Absolute, out var uri)) return null;
        var match = Regex.Match(uri.Query, "[?&]variant=(\\d+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? HtmlVariant(string html)
    {
        var variant = Regex.Match(html, "name=[\"']id[\"'][^>]*value=[\"'](\\d+)[\"']|\"variantId\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);
        return variant.Groups.Cast<Group>().Skip(1).Select(g => g.Value).FirstOrDefault(v => v.Length > 0);
    }

    private static string? FirstAvailableVariant(string html)
    {
        foreach (Match variant in Regex.Matches(html, "\\{\\s*\"id\"\\s*:\\s*(\\d+)[^{}]{0,400}\\}", RegexOptions.IgnoreCase))
        {
            if (Regex.IsMatch(variant.Value, "\"available\"\\s*:\\s*false", RegexOptions.IgnoreCase)) continue;
            return variant.Groups[1].Value;
        }
        var fallback = Regex.Match(html, "\"variants\"\\s*:\\s*\\[\\s*\\{[^\\]]*?\"id\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return fallback.Success ? fallback.Groups[1].Value : null;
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

    public static bool LooksLikeVerificationWall(string html)
    {
        var visible = VisibleText(html);
        return Regex.IsMatch(visible, "captcha|recaptcha|hcaptcha|رمز التحقق|one-time|otp", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(html, "autocomplete=[\"']cc-number[\"']|name=[\"']cardnumber[\"']", RegexOptions.IgnoreCase);
    }

    public static bool NeedsShipping(string html)
    {
        var clean = StripScripts(html);
        return Regex.IsMatch(VisibleText(html), "shipping address|عنوان الشحن|عنوان التوصيل", RegexOptions.IgnoreCase)
            || Regex.IsMatch(clean, "name=[\"'](address|street|city|district)[\"']|autocomplete=[\"'](street-address|address-line1|postal-code)[\"']", RegexOptions.IgnoreCase);
    }

    public static string VisibleText(string html)
    {
        var stripped = StripScripts(html);
        stripped = Regex.Replace(stripped, "<[^>]+>", " ");
        return Regex.Replace(stripped, "\\s+", " ").Trim();
    }

    public static string StripScripts(string html) =>
        Regex.Replace(html, "<(script|style)\\b[^>]*>.*?</\\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    public static bool LooksBlocked(int? status, string html)
    {
        if (status is 401 or 403 or 429 or 503) return true;
        var text = VisibleText(html);
        return Regex.IsMatch(text, "coming soon|access denied|forbidden|غير متاح حاليا|قريبا", RegexOptions.IgnoreCase)
            && !HasCardFields(html)
            && !Regex.IsMatch(StripScripts(html), "add to (?:cart|bag|basket)|أضف إلى السلة|إضافة إلى السلة|options\\[", RegexOptions.IgnoreCase);
    }

    public static bool LooksEmptyCart(string url, string html)
    {
        var text = VisibleText(html);
        return Regex.IsMatch(text, "cart is empty|empty cart|السلة فارغة|سلة التسوق فارغة|your cart is empty", RegexOptions.IgnoreCase)
            || (Regex.IsMatch(url, "/cart", RegexOptions.IgnoreCase) && CartCount(html) == 0 && !Regex.IsMatch(StripScripts(html), "cart-item|product-name|اسم المنتج", RegexOptions.IgnoreCase));
    }

    public static int? CartCount(string html)
    {
        var match = Regex.Match(StripScripts(html), "(?:cart-count|cart_count|data-cart-count|سلة)[^0-9]{0,24}([0-9]+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var count)) return count;
        match = Regex.Match(StripScripts(html), "([0-9]+)\\s*(?:items?|منتجات|قطع)", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out count) ? count : null;
    }

    public static CheckoutOption[] RequiredOptions(string html)
    {
        var options = new List<CheckoutOption>();
        var clean = StripScripts(html);
        foreach (Match select in Regex.Matches(clean, "<select\\b[^>]*>.*?</select>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var tag = select.Value;
            if (IsHiddenControl(tag)) continue;
            if (!Regex.IsMatch(tag, "required|options\\[", RegexOptions.IgnoreCase)) continue;
            var name = Attr(tag, "name") ?? Attr(tag, "aria-label") ?? "option";
            var label = OptionLabel(clean, select.Index, name);
            var values = Regex.Matches(tag, "<option\\b[^>]*>(.*?)</option>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Select(m => Regex.Replace(m.Groups[1].Value, "<[^>]+>", "").Trim())
                .Where(v => v.Length > 0 && !Regex.IsMatch(v, "اختر|select|choose", RegexOptions.IgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (values.Length > 0) options.Add(new CheckoutOption(label, values));
        }
        foreach (var group in Regex.Matches(clean, "name=[\"'](options\\[[^\"']+\\])[\"']", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value).Distinct())
        {
            if (options.Any(o => o.Name == group)) continue;
            var values = Regex.Matches(clean, "<input\\b[^>]*name=[\"']" + Regex.Escape(group) + "[\"'][^>]*>", RegexOptions.IgnoreCase)
                .Where(m => !IsHiddenControl(m.Value) && Regex.IsMatch(m.Value, "type=[\"'](radio|checkbox)[\"']", RegexOptions.IgnoreCase))
                .Select(m => Attr(m.Value, "value") ?? "")
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var labels = Regex.Matches(clean, "<label\\b[^>]*>\\s*([^<]{1,40})\\s*</label>", RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value.Trim())
                .Where(v => values.Contains(v, StringComparer.OrdinalIgnoreCase) || v is "أسود" or "أبيض" or "Black" or "White")
                .ToArray();
            var shown = labels.Length > 0 ? labels : values;
            if (shown.Length > 0) options.Add(new CheckoutOption(OptionLabel(clean, clean.IndexOf(group, StringComparison.Ordinal), group), shown));
        }
        return options.ToArray();
    }

    public static string? MatchVariant(CheckoutOption[] options, string? variant)
    {
        if (string.IsNullOrWhiteSpace(variant) || options.Length == 0) return null;
        var wanted = variant.Trim();
        var hits = options.SelectMany(o => o.Values.Select(v => (o.Name, Value: v)))
            .Where(v => v.Value.Equals(wanted, StringComparison.OrdinalIgnoreCase) || v.Value.Contains(wanted, StringComparison.OrdinalIgnoreCase) || wanted.Contains(v.Value, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return hits.Length == 1 ? hits[0].Value : null;
    }

    private static string OptionLabel(string html, int index, string fallback)
    {
        var start = Math.Max(0, index - 180);
        var window = html.Substring(start, index - start);
        var label = Regex.Match(window, "(?:اللون|المقاس|الخيار|color|size|option)[^<]{0,20}", RegexOptions.IgnoreCase);
        return label.Success ? label.Value.Trim() : fallback;
    }

    private static bool IsHiddenControl(string tag) =>
        Regex.IsMatch(tag, "\\bhidden\\b|type=[\"']hidden[\"']|aria-hidden=[\"']true[\"']|style=[\"'][^\"']*display\\s*:\\s*none", RegexOptions.IgnoreCase);

    private static string? Attr(string tag, string name)
    {
        var match = Regex.Match(tag, name + "\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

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

    public static bool HasCardFields(string html)
    {
        var clean = StripScripts(html);
        var number = Regex.IsMatch(clean, "<input\\b[^>]*(?:autocomplete=['\"]cc-number['\"]|(?:name|id)=['\"](?:cardnumber|card_number|card-number|cardNumber|pan)['\"])[^>]*>", RegexOptions.IgnoreCase);
        var expiry = Regex.IsMatch(clean, "<input\\b[^>]*(?:autocomplete=['\"]cc-exp['\"]|(?:name|id)=['\"](?:expiry|exp|expiration|card-expiry|cardExpiry)['\"])[^>]*>", RegexOptions.IgnoreCase);
        var month = Regex.IsMatch(clean, "<(?:input|select)\\b[^>]*(?:autocomplete=['\"]cc-exp-month['\"]|(?:name|id)=['\"](?:exp_month|expiryMonth|expiry_month)['\"])[^>]*>", RegexOptions.IgnoreCase);
        var year = Regex.IsMatch(clean, "<(?:input|select)\\b[^>]*(?:autocomplete=['\"]cc-exp-year['\"]|(?:name|id)=['\"](?:exp_year|expiryYear|expiry_year)['\"])[^>]*>", RegexOptions.IgnoreCase);
        return number && (expiry || month && year);
    }

    public static bool IsCartPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && Regex.IsMatch(uri.AbsolutePath, "/(?:cart|basket|bag)/?$", RegexOptions.IgnoreCase);

    public static bool AlreadyInCheckout(string url, string html) =>
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) && Regex.IsMatch(uri.AbsolutePath, "/(?:checkouts?|payment|pay|billing)(?:/|$)", RegexOptions.IgnoreCase))
        || NeedsShipping(html)
        || HasCardFields(html);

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

    // Unlike product-price discovery, an approval must use an explicitly labeled
    // final SAR checkout total, not a subtotal or an arbitrary product price.
    public static long? ReadVerifiedCheckoutTotalMinor(string html)
    {
        var visible = VisibleText(html);
        var labeled = Regex.Matches(visible, @"(?:\b(?:grand total|order total|total due|amount due|total payable|total)\b|الإجمالي(?: النهائي)?|المجموع الكلي|المبلغ المستحق)\s*[:：]?\s*(?:(?:SAR|ر\.?س|﷼)\s*(?<amount>[0-9]+(?:,[0-9]{3})*(?:\.[0-9]{1,2})?)|(?<amount>[0-9]+(?:,[0-9]{3})*(?:\.[0-9]{1,2})?)\s*(?:SAR|ر\.?س|﷼))", RegexOptions.IgnoreCase);
        if (labeled.Count == 0) return null;
        var totals = labeled.Select(m => decimal.TryParse(m.Groups["amount"].Value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && n > 0 && n <= 90071992547409m
            ? (long?)Math.Round(n * 100m, MidpointRounding.AwayFromZero) : null).Distinct().ToArray();
        return totals.Length == 1 ? totals[0] : null;
    }

    public static bool AmountAllowed(long approvedMinor, long totalMinor, long capMinor) =>
        totalMinor > 0 && totalMinor <= approvedMinor + Math.Max(0, capMinor);

    public static bool HostAllowed(string url, string merchantHost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.IdnHost;
        return (uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))
            && (host.Equals(merchantHost, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + merchantHost, StringComparison.OrdinalIgnoreCase));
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
