using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public sealed record WalletSubscriptionSearchResult(string Name,string Domain,string Url);
public sealed record WalletSubscriptionSearchResponse(bool Available,IReadOnlyList<WalletSubscriptionSearchResult> Results);

// Dedicated opt-in server-side Firecrawl search. The only user-derived
// provider field is the validated company name; no profile or subscription
// data, no scrape, arbitrary URL fetch, or remote logo requests.
public sealed class WalletSubscriptionSearchClient(HttpClient http,IOptions<RePayOptions> options)
{
    private static readonly Uri Endpoint=new("https://api.firecrawl.dev/v2/search");
    private static readonly WalletSubscriptionSearchResponse Unavailable=new(false,[]);
    public static bool IsConfigured(RePayOptions o)=>o.WalletSubscriptionSearchEnabled&&
        Regex.IsMatch(o.WalletSubscriptionSearchApiKey??"", @"\Afc-[A-Za-z0-9_-]{12,509}\z");
    public async Task<WalletSubscriptionSearchResponse> SearchAsync(string input,CancellationToken ct)
    {
        if(!IsConfigured(options.Value)||!WalletSubscriptionValidator.TryCompanyQuery(input,out var query))return Unavailable;
        using var req=new HttpRequestMessage(HttpMethod.Post,Endpoint);
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",options.Value.WalletSubscriptionSearchApiKey);
        req.Content=JsonContent.Create(new{query=query+" official service subscription",limit=5,sources=new[]{"web"}});
        try
        {
            // ResponseContentRead enforces the configured response buffer and timeout.
            using var response=await http.SendAsync(req,HttpCompletionOption.ResponseContentRead,ct);
            if(!response.IsSuccessStatusCode)return Unavailable;
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct),new JsonDocumentOptions{MaxDepth=16});
            return Parse(json.RootElement);
        }
        catch(HttpRequestException){return Unavailable;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Unavailable;}
        catch(JsonException){return Unavailable;}
        catch(InvalidOperationException){return Unavailable;}
    }

    public static WalletSubscriptionSearchResponse Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("success",out var success)||success.ValueKind!=JsonValueKind.True
            ||!root.TryGetProperty("data",out var data)||data.ValueKind!=JsonValueKind.Object
            ||!data.TryGetProperty("web",out var web)||web.ValueKind!=JsonValueKind.Array)return Unavailable;
        var results=new List<WalletSubscriptionSearchResult>();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in web.EnumerateArray().Take(20))
        {
            if(row.ValueKind!=JsonValueKind.Object||!row.TryGetProperty("url",out var u)||u.ValueKind!=JsonValueKind.String
                ||!row.TryGetProperty("title",out var t)||t.ValueKind!=JsonValueKind.String)continue;
            var raw=u.GetString();
            if(raw is not {Length:>0 and <=2048}||!Uri.TryCreate(raw,UriKind.Absolute,out var uri)||uri.Scheme!="https"
                ||!uri.IsDefaultPort||uri.UserInfo.Length!=0||uri.HostNameType!=UriHostNameType.Dns)continue;
            var host=uri.IdnHost.ToLowerInvariant();
            if(host.Length>253||!Regex.IsMatch(host,@"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}\z")
                ||host.EndsWith(".local")||host.EndsWith(".localhost")||host.EndsWith(".internal")||host.EndsWith(".test")
                ||host.EndsWith(".invalid")||host.EndsWith(".example")||host.EndsWith(".home")||host.EndsWith(".onion"))continue;
            var title=t.GetString()?.Trim()??"";
            if(title.Length>100)title=title[..100].TrimEnd();
            if(!WalletSubscriptionValidator.ValidName(title)||!seen.Add(host))continue;
            // Domain/root only; never surface credentials, query string,
            // tracking fragments or URL-supplied labels. Not a verified logo
            // or merchant identity: an unverified web search suggestion.
            results.Add(new(title,host,"https://"+host+"/"));
            if(results.Count==5)break;
        }
        return new(true,results);
    }
}
