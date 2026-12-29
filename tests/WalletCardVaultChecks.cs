using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RePay.WhatsAppPoc.Services;

internal static class WalletCardVaultChecks
{
    public static async Task RunAsync(ConversationStore db, string pg, Action<bool, string> check)
    {
        var logs = new ListLoggerProvider();
        var options = new RePayOptions
        {
            WalletAuthEnabled = true,
            WalletCardVaultEnabled = true,
            WalletSplitFrontendEnabled = true,
            DatabaseConnectionString = pg
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IOptions<RePayOptions>>(Options.Create(options));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("wallet-auth", ctx => WalletSecurity.IpLimit(ctx, 120));
        });
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapWalletCardVaultApi();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        using (var status = new HttpRequestMessage(HttpMethod.Get, "/api/wallet/vault/status"))
        {
            status.Headers.Host = "wallet.repay.sa";
            using var response = await client.SendAsync(status);
            var body = await response.Content.ReadAsStringAsync();
            check(response.IsSuccessStatusCode && body.Contains("\"deviceVault\":true") && body.Contains("\"storesCvv\":false"), "Vault status advertises on-device storage and no CVV");
            check(!body.Contains("4000000000000002") && !body.Contains("cvv\":\""), "Vault status contains no card data");
        }

        using (var pan = new HttpRequestMessage(HttpMethod.Post, "/api/wallet/vault/cards"))
        {
            pan.Headers.Host = "wallet.repay.sa";
            pan.Headers.TryAddWithoutValidation("Origin", "https://wallet.repay.sa");
            pan.Content = new StringContent("{\"number\":\"4000000000000002\",\"cvv\":\"123\"}", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(pan);
            var body = await response.Content.ReadAsStringAsync();
            check(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, "No server route accepts a card number");
            check(!body.Contains("4000000000000002") && !body.Contains("123"), "Rejected card POST does not echo PAN or CVV");
        }

        using (var direct = new HttpRequestMessage(HttpMethod.Post, "/v1/repay-direct/pay"))
        {
            direct.Content = JsonContent.Create(new { merchantHost = "shop.example", amountMinor = 1000, currency = "SAR" });
            using var response = await client.SendAsync(direct);
            check(response.StatusCode == HttpStatusCode.NotFound, "Agent pay API is not part of the vault");
        }

        using (var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
        {
            mcp.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"id\":1}", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(mcp);
            check(response.StatusCode == HttpStatusCode.NotFound, "MCP payment tools are not exposed by the vault");
        }

        var joined = string.Join('\n', logs.Lines);
        check(!joined.Contains("4000000000000002") && !joined.Contains("\"cvv\""), "Server logs never contain PAN or CVV");
        await app.StopAsync();
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new ListLogger(Lines);
        public void Dispose() { }
    }

    private sealed class ListLogger(List<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }
}
