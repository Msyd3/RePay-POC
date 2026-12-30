using System.Net;
using System.Text.Json;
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
        check(MerchantCheckoutAdapters.DetectPlatform("https://woo.example/product/mug", woo) == "woocommerce", "WooCommerce product pages are detected");
        check(MerchantCheckoutAdapters.WooCartPath("https://woo.example/product/mug", woo, 1)?.Contains("add-to-cart=91") == true, "WooCommerce cart path uses add-to-cart");
        check(MerchantCheckoutAdapters.DetectPlatform("https://store.example/p/mug", salla) == "salla", "Salla product pages are detected");
        check(MerchantCheckoutAdapters.LooksLikeLoginWall("https://store.example/checkout", salla), "A store login wall is detected");
        check(MerchantCheckoutAdapters.DetectPlatform("https://zid.example/product/mug", zid) == "zid", "Zid product pages are detected");
        check(MerchantCheckoutAdapters.LooksOutOfStock(zid), "An out-of-stock product page is detected");
        check(MerchantCheckoutAdapters.ReadTotalMinor(shopify) == 12000, "Checkout total is read in halalas");
        check(MerchantCheckoutAdapters.AmountAllowed(10000, 12000, 7500) && !MerchantCheckoutAdapters.AmountAllowed(10000, 18000, 7500), "Amount guard allows shipping within the cap and rejects a higher total");
        check(!MerchantCheckoutAdapters.HostAllowed("https://evil.example/login", "shop.example"), "Handoff navigation is limited to the merchant host");
        check(MerchantCheckoutAdapters.HostAllowed("https://checkout.shop.example/pay", "shop.example"), "Handoff allows the merchant host and its subdomains");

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
        app.MapWalletAddressApi();
        app.MapWalletHandoffApi();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        using (var create = WalletPost("/api/wallet/addresses", session, csrf, new { fullName = "نورة العتيبي", phone = "0500000277", city = "الرياض", district = "العليا", street = "شارع التحلية", details = "شقة 4", postalCode = "12211", isDefault = true }))
        using (var response = await client.SendAsync(create))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("الرياض") && body.Contains("\"isDefault\":true"), "Owner can save a default delivery address");
        }
        using (var list = WalletGet("/api/wallet/addresses", session))
        using (var response = await client.SendAsync(list))
        {
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("شارع التحلية"), "Owner can list saved addresses");
        }
        using (var anonymous = new HttpRequestMessage(HttpMethod.Get, "/api/wallet/handoff/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"))
        {
            anonymous.Headers.Host = "wallet.repay.sa";
            using var response = await client.SendAsync(anonymous);
            check(response.StatusCode == HttpStatusCode.Unauthorized, "Handoff view requires a wallet session");
        }
        using (var missing = WalletGet("/api/wallet/handoff/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", session))
        using (var response = await client.SendAsync(missing))
            check(response.StatusCode == HttpStatusCode.NotFound, "Handoff view returns 404 when the session is not the owner's live checkout");
        await app.StopAsync();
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
