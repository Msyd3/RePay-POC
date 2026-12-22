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
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("vault-bridge", l => {
                l.PermitLimit=120; l.Window=TimeSpan.FromMinutes(1); l.QueueLimit=0;
            }));
            await using var app = builder.Build();
            app.UseRouting(); app.UseRateLimiter(); app.MapSandboxCardBridge(store, verifier);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            var owner=Guid.NewGuid(); var other=Guid.NewGuid();
            byte[] Encode(VaultBridgeRequest data) => JsonSerializer.SerializeToUtf8Bytes(data, VaultBridgeProtocol.Json);
            async Task<HttpResponseMessage> Send(byte[] body, bool sign=true, string? nonce=null, bool tamper=false, long? time=null)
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
                return await client.SendAsync(req);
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
            using(var accepted=await Send(empty,nonce:nonce)) check(accepted.StatusCode==HttpStatusCode.OK,"Initial signed request accepted");
            using(var replay=await Send(empty,nonce:nonce)) check(replay.StatusCode==HttpStatusCode.Unauthorized,"Replay rejected");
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
            await app.StopAsync();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
