using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using RePay.Vault;
using RePay.Vault.Bridge;

internal static class VaultBridgeHttpChecks
{
    public static async Task RunAsync(VaultStore store, Action<bool,string> check)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var verifier = new VaultBridgeVerifier(key);
        try
        {
            WebApplication Build(VaultBridgeVerifier instance)
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("vault-bridge", l => {
                    l.PermitLimit=120; l.Window=TimeSpan.FromMinutes(1); l.QueueLimit=0;
                }));
                var server = builder.Build();
                server.UseRouting(); server.UseRateLimiter(); server.MapSandboxCardBridge(store, instance);
                return server;
            }
            static HttpClient Client(WebApplication server) => new()
            {
                BaseAddress = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
            };
            using var verifier2 = new VaultBridgeVerifier(key);
            await using var app = Build(verifier);
            await using var app2 = Build(verifier2);
            await app.StartAsync();
            await app2.StartAsync();
            using var client = Client(app);
            using var client2 = Client(app2);
            var owner=Guid.NewGuid(); var other=Guid.NewGuid();
            var defaultClient=client;
            byte[] Encode(VaultBridgeRequest data) => JsonSerializer.SerializeToUtf8Bytes(data, VaultBridgeProtocol.Json);
            async Task<HttpResponseMessage> Send(byte[] body, bool sign=true, string? nonce=null, bool tamper=false, long? time=null, HttpClient? target=null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, VaultBridgeProtocol.Path);
                req.Content=new ByteArrayContent(body); req.Content.Headers.ContentType=new("application/json");
                if(sign)
                {
                    var ts=(time??DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
                    nonce??=VaultBridgeProtocol.NewNonce();
                    req.Headers.Add(VaultBridgeProtocol.TimestampHeader,ts);
                    req.Headers.Add(VaultBridgeProtocol.NonceHeader,nonce);
                    req.Headers.Add(VaultBridgeProtocol.SignatureHeader,VaultBridgeProtocol.Sign(key,ts,nonce,tamper?Encode(new(owner,"remove",Card:Guid.NewGuid())):body));
                }
                return await (target??defaultClient).SendAsync(req);
            }
            async Task<VaultBridgeList> List(Guid account)
            {
                using var response=await Send(Encode(new(account,"list")));
                check(response.StatusCode==HttpStatusCode.OK,"Signed vault list accepted");
                return (await response.Content.ReadFromJsonAsync<VaultBridgeList>(VaultBridgeProtocol.Json))!;
            }
            var empty=Encode(new(owner,"list"));
            using(var unauthorized=await Send(empty,false)) check(unauthorized.StatusCode==HttpStatusCode.Unauthorized,"Unsigned bridge request rejected");
            using(var altered=await Send(empty,tamper:true)) check(altered.StatusCode==HttpStatusCode.Unauthorized,"Signed body tampering rejected");
            using(var expired=await Send(empty,time:DateTimeOffset.UtcNow.ToUnixTimeSeconds()-120)) check(expired.StatusCode==HttpStatusCode.Unauthorized,"Expired signature rejected");
            var nonce=VaultBridgeProtocol.NewNonce();
            var signedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using(var accepted=await Send(empty,nonce:nonce,time:signedAt)) check(accepted.StatusCode==HttpStatusCode.OK,"Initial signed request accepted");
            using(var replay=await Send(empty,nonce:nonce,time:signedAt)) check(replay.StatusCode==HttpStatusCode.Unauthorized,"Replay rejected");
            using(var replay=await Send(empty,nonce:nonce,time:signedAt,target:client2))
                check(replay.StatusCode==HttpStatusCode.Unauthorized,"Replay rejected by independent server sharing database");
            var racingNonce=VaultBridgeProtocol.NewNonce();
            var races=await Task.WhenAll(Send(empty,nonce:racingNonce,time:signedAt),Send(empty,nonce:racingNonce,time:signedAt,target:client2));
            try
            {
                check(races.Count(r=>r.StatusCode==HttpStatusCode.OK)==1 &&
                      races.Count(r=>r.StatusCode==HttpStatusCode.Unauthorized)==1,"Concurrent servers accept shared nonce exactly once");
            }
            finally { foreach(var response in races) response.Dispose(); }
            var unusedNonce=VaultBridgeProtocol.NewNonce();
            using(var invalid=await Send(empty,nonce:unusedNonce,tamper:true))
                check(invalid.StatusCode==HttpStatusCode.Unauthorized,"Invalid signature cannot reserve nonce");
            using(var valid=await Send(empty,nonce:unusedNonce,target:client2))
                check(valid.StatusCode==HttpStatusCode.OK,"Valid signature can claim previously unauthenticated nonce");
            await app.StopAsync();
            defaultClient=client2;
            using(var restartedVerifier = new VaultBridgeVerifier(key))
            await using(var restarted = Build(restartedVerifier))
            {
                await restarted.StartAsync();
                using var restartedClient=Client(restarted);
                using var retry=await Send(empty,nonce:nonce,time:signedAt,target:restartedClient);
                check(retry.StatusCode==HttpStatusCode.Unauthorized,"Replay rejected after original server restart");
                await restarted.StopAsync();
            }
            using(var raw=await Send(Encoding.UTF8.GetBytes("{\"owner\":\""+owner+"\",\"operation\":\"add\",\"fixture\":\"visa\",\"pan\":\"synthetic-forbidden-field\"}")))
                check(raw.StatusCode==HttpStatusCode.BadRequest,"Unknown credential fields rejected");
            using(var unknown=await Send(Encode(new(owner,"add","unknown")))) check(unknown.StatusCode==HttpStatusCode.BadRequest,"Non-fixture rejected");
            using(var add=await Send(Encode(new(owner,"add","visa")))) check(add.StatusCode==HttpStatusCode.NoContent,"Wallet bridge adds Visa");
            using(var duplicate=await Send(Encode(new(owner,"add","visa")))) check(duplicate.StatusCode==HttpStatusCode.NoContent,"Bridge retry is idempotent");
            using(var add=await Send(Encode(new(owner,"add","mada")))) check(add.StatusCode==HttpStatusCode.NoContent,"Wallet bridge adds mada");
            var cards=await List(owner); check(cards.Valid()&&cards.Cards.Length==2,"Only masked test cards persisted");
            var visa=cards.Cards.Single(c=>c.Brand=="Visa"); var mada=cards.Cards.Single(c=>c.Brand=="mada");
            var card=Guid.ParseExact(mada.Id,"N");
            check((await List(other)).Cards.Length==0,"Other owner cannot list cards");
            using(var cross=await Send(Encode(new(other,"remove",Card:card)))) check(cross.StatusCode==HttpStatusCode.NotFound,"Other owner cannot delete card");
            using(var cross=await Send(Encode(new(other,"primary",Card:card)))) check(cross.StatusCode==HttpStatusCode.NotFound,"Other owner cannot change primary");
            using(var cross=await Send(Encode(new(other,"agent",Card:card,Enabled:true)))) check(cross.StatusCode==HttpStatusCode.NotFound,"Other owner cannot change preference");
            using(var primary=await Send(Encode(new(owner,"primary",Card:card)))) check(primary.StatusCode==HttpStatusCode.NoContent,"Wallet bridge changes primary");
            using(var agent=await Send(Encode(new(owner,"agent",Card:card,Enabled:true)))) check(agent.StatusCode==HttpStatusCode.NoContent,"Wallet bridge stores test agent preference");
            cards=await List(owner);check(cards.Valid()&&cards.Cards.Single(c=>c.Id==mada.Id) is {IsPrimary:true,AgentEnabled:true},"Primary and agent preference persist");
            using(var remove=await Send(Encode(new(owner,"remove",Card:card)))) check(remove.StatusCode==HttpStatusCode.NoContent,"Wallet bridge deletes card");
            check((await List(owner)).Cards.Single() is {IsPrimary:true,Brand:"Visa"},"Deleting primary promotes remaining card");
            using(var remove=await Send(Encode(new(owner,"remove",Card:Guid.ParseExact(visa.Id,"N"))))) check(remove.StatusCode==HttpStatusCode.NoContent,"Wallet bridge deletes last card");
            check((await List(owner)).Cards.Length==0,"End-to-end sandbox lifecycle completed");
            await app2.StopAsync();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
