using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed class WalletProductSearch(IOptions<RePayOptions> options, IHttpClientFactory clients)
{
    public async Task<IReadOnlyList<ProductSearchHit>> SearchAsync(string query, decimal? maxPrice, string currency, string country, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length > 120) return [];
        var cfg = options.Value;
        if (!string.IsNullOrWhiteSpace(cfg.WalletProductSearchApiKey)
            && string.Equals(cfg.WalletProductSearchProvider, "brave", StringComparison.OrdinalIgnoreCase))
            return await BraveAsync(query.Trim(), maxPrice, currency, country, cfg.WalletProductSearchApiKey, ct);
        return await StorePagesAsync(query.Trim(), maxPrice, cfg, ct);
    }

    private async Task<IReadOnlyList<ProductSearchHit>> BraveAsync(string query, decimal? maxPrice, string currency, string country, string key, CancellationToken ct)
    {
        var client = clients.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.search.brave.com/res/v1/web/search?q=" + Uri.EscapeDataString(query + " " + country) + "&count=8");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Subscription-Token", key);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return [];
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("web", out var web) || !web.TryGetProperty("results", out var results)) return [];
        var hits = new List<ProductSearchHit>();
        foreach (var item in results.EnumerateArray())
        {
            var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                continue;
            var description = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "";
            var priceMinor = MerchantCheckoutAdapters.ReadTotalMinor(title + " " + description);
            if (priceMinor is null) continue;
            var price = priceMinor.Value / 100m;
            if (maxPrice is { } cap && price > cap) continue;
            hits.Add(new ProductSearchHit(title, price, currency, uri.IdnHost, uri.IdnHost, uri.GetLeftPart(UriPartial.Path), null));
            if (hits.Count == 8) break;
        }
        return hits;
    }

    private async Task<IReadOnlyList<ProductSearchHit>> StorePagesAsync(string query, decimal? maxPrice, RePayOptions cfg, CancellationToken ct)
    {
        var stores = cfg.WalletProductSearchStores.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (stores.Length == 0) return [];
        var client = clients.CreateClient();
        var hits = new List<ProductSearchHit>();
        foreach (var store in stores)
        {
            if (!Uri.TryCreate(store, UriKind.Absolute, out var origin)) continue;
            if (origin.Scheme != Uri.UriSchemeHttps && !(cfg.WalletCheckoutAllowLoopback && origin.IsLoopback)) continue;
            var searchUrl = origin.GetLeftPart(UriPartial.Authority) + "/search?q=" + Uri.EscapeDataString(query);
            try
            {
                using var response = await client.GetAsync(searchUrl, ct);
                if (!response.IsSuccessStatusCode) continue;
                var html = await response.Content.ReadAsStringAsync(ct);
                foreach (var hit in MerchantCheckoutAdapters.ParseStoreResults(html, origin.GetLeftPart(UriPartial.Authority), origin.IdnHost))
                {
                    if (maxPrice is { } cap && hit.Price > cap) continue;
                    hits.Add(hit);
                    if (hits.Count == 8) return hits;
                }
            }
            catch (HttpRequestException) { }
        }
        return hits;
    }
}
