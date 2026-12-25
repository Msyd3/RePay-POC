using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using RePay.Vault;

int count = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    count++;
    Console.WriteLine("PASS: " + message);
}
void Reject(Action work, string message)
{
    try { work(); }
    catch (CryptographicException) { Check(true, message); return; }
    throw new InvalidOperationException(message);
}

if (args.Contains("--card-vault-only", StringComparer.Ordinal))
{
    CardVaultPrototypeChecks.Run(Check);
    Console.WriteLine($"RePay card vault prototype: {count} checks passed. Fixtures only.");
    return;
}

await WrappedKeyChecks.RunAsync(Check);
if (args.Contains("--key-checks-only", StringComparer.Ordinal))
{
    Console.WriteLine($"RePay vault wrapped-key unit tests: {count} checks passed.");
    return;
}

CardVaultPrototypeChecks.Run(Check);

var owner = Guid.NewGuid();
var other = Guid.NewGuid();
var cardId = Guid.NewGuid();
var oldKey = RandomNumberGenerator.GetBytes(32);
var nextKey = RandomNumberGenerator.GetBytes(32);
using var keys = new VaultKeyRing(1, new Dictionary<int, byte[]> { [1] = oldKey });
using var rotatingKeys = new VaultKeyRing(2, new Dictionary<int, byte[]> { [1] = oldKey, [2] = nextKey });
using var newKeyOnly = new VaultKeyRing(2, new Dictionary<int, byte[]> { [2] = nextKey });
CryptographicOperations.ZeroMemory(oldKey);
CryptographicOperations.ZeroMemory(nextKey);
var sample = RandomNumberGenerator.GetBytes(32);
var envelope = VaultCryptography.Encrypt(keys, owner, cardId, VaultFixture.Visa, sample);
byte[] decoded = VaultCryptography.Decrypt(keys, owner, cardId, VaultFixture.Visa, envelope);
Check(CryptographicOperations.FixedTimeEquals(sample, decoded), "AES-GCM round trip");
CryptographicOperations.ZeroMemory(decoded);
Check(!envelope.Ciphertext.SequenceEqual(sample), "No clear synthetic credential at rest");
var second = VaultCryptography.Encrypt(keys, owner, cardId, VaultFixture.Visa, sample);
Check(!second.Nonce.SequenceEqual(envelope.Nonce), "Fresh nonce per encryption");
CryptographicOperations.ZeroMemory(sample);
Reject(() => VaultCryptography.Decrypt(keys, other, cardId, VaultFixture.Visa, envelope), "Changed owner fails authentication");
Reject(() => VaultCryptography.Decrypt(keys, owner, Guid.NewGuid(), VaultFixture.Visa, envelope), "Changed card ID fails authentication");
Reject(() => VaultCryptography.Decrypt(keys, owner, cardId, VaultFixture.Mada, envelope), "Changed fixture fails authentication");
Reject(() => VaultCryptography.Decrypt(newKeyOnly, owner, cardId, VaultFixture.Visa, envelope), "Missing key fails closed");
var corrupt = envelope.Tag.ToArray();
corrupt[0] ^= 1;
Reject(() => VaultCryptography.Decrypt(keys, owner, cardId, VaultFixture.Visa, envelope with { Tag = corrupt }), "Tampered tag fails authentication");
var changed = envelope.Ciphertext.ToArray();
changed[0] ^= 1;
Reject(() => VaultCryptography.Decrypt(keys, owner, cardId, VaultFixture.Visa, envelope with { Ciphertext = changed }), "Tampered ciphertext fails authentication");

var cs = Environment.GetEnvironmentVariable("REPAY_VAULT_TEST_POSTGRES");
if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("Dedicated vault test database required.");
var builder = new NpgsqlConnectionStringBuilder(cs);
if (builder.Database != "repay_vault_ci") throw new InvalidOperationException("Refusing to run integration checks against any database other than repay_vault_ci.");
await using var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
var store = new VaultStore(dataSource, keys);
await VaultStore.InitializeSchemaAsync(dataSource);
await store.InitializeAsync();
Check((await store.ListAsync(owner)).Count == 0, "New owner has no cards");
try
{
    await store.AddFixtureAsync(owner, (VaultFixture)999);
    throw new InvalidOperationException("Arbitrary fixture accepted.");
}
catch (ArgumentOutOfRangeException) { Check(true, "Arbitrary card input rejected"); }
try
{
    await store.AddFixtureAsync(Guid.Empty, VaultFixture.Visa);
    throw new InvalidOperationException("Empty owner accepted.");
}
catch (ArgumentException) { Check(true, "Empty owner rejected"); }

var parallel = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => store.AddFixtureAsync(owner, VaultFixture.Visa)));
var visa = parallel[0];
Check(parallel.All(x => x.Id == visa.Id), "Concurrent additions are idempotent");
Check(visa.IsPrimary && !visa.AgentEnabled && visa.IsTest && visa.Last4 == "4242", "First card primary and agent disabled by default");
var mc = await store.AddFixtureAsync(owner, VaultFixture.Mastercard);
var mada = await store.AddFixtureAsync(other, VaultFixture.Mada);
Check(!mc.IsPrimary && mada.IsPrimary, "Primary scoped to each owner");
Check((await store.ListAsync(owner)).Count == 2 && (await store.ListAsync(other)).Single().Id == mada.Id, "Owner-scoped list");
Check(!await store.SetPrimaryAsync(other, visa.Id), "Cross-owner primary rejected");
Check(!await store.SetAgentEnabledAsync(other, visa.Id, true), "Cross-owner agent preference rejected");
Check(!await store.DeleteAsync(other, visa.Id), "Cross-owner deletion rejected");
var switches = await Task.WhenAll(store.SetPrimaryAsync(owner, visa.Id), store.SetPrimaryAsync(owner, mc.Id));
Check(switches.All(x => x) && (await store.ListAsync(owner)).Count(x => x.IsPrimary) == 1, "Concurrent primary changes preserve exactly one primary");
Check(await store.SetPrimaryAsync(owner, mc.Id) && (await store.ListAsync(owner)).First().Id == mc.Id, "Primary card changed");
Check(await store.SetAgentEnabledAsync(owner, mc.Id, true) && (await store.ListAsync(owner)).Single(x => x.Id == mc.Id).AgentEnabled, "Agent preference enabled");
Check(await store.SetAgentEnabledAsync(owner, mc.Id, false) && !(await store.ListAsync(owner)).Single(x => x.Id == mc.Id).AgentEnabled, "Agent preference revoked");

var dto = JsonSerializer.Serialize(await store.ListAsync(owner));
using (var doc = JsonDocument.Parse(dto))
    Check(doc.RootElement[0].EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(
        new[]{"Id","Brand","Last4","IsPrimary","AgentEnabled","IsTest"}), "Public card contract contains only masked metadata and preferences");

try
{
    await new VaultStore(dataSource, newKeyOnly).ValidateKeyCoverageAsync();
    throw new Exception("Missing historical key was accepted.");
}
catch (InvalidOperationException) { Check(true, "Managed startup rejects missing persisted historical key"); }
await store.ValidateKeyCoverageAsync();
Check(true, "Managed startup accepts all persisted key versions");
var rotating = new VaultStore(dataSource, rotatingKeys);
Check(await rotating.RotateOwnerKeysAsync(owner) == 2, "Both cards moved to new key version");
Check(await rotating.RotateOwnerKeysAsync(owner) == 0, "Rotation retry is idempotent");
await using (var read = dataSource.CreateCommand("""
    SELECT id, fixture, key_version, nonce, ciphertext, tag FROM repay_vault.cards WHERE owner_id=@owner
    """))
{
    read.Parameters.AddWithValue("owner", owner);
    await using var reader = await read.ExecuteReaderAsync();
    int rows = 0;
    while (await reader.ReadAsync())
    {
        var rotated = new VaultEnvelope(reader.GetInt32(2), reader.GetFieldValue<byte[]>(3),
            reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<byte[]>(5));
        var plaintext = VaultCryptography.Decrypt(newKeyOnly, owner, reader.GetGuid(0), (VaultFixture)reader.GetInt32(1), rotated);
        Check(rotated.Version == 2 && plaintext.Length == 32, "Rotated record authenticated with new key only");
        CryptographicOperations.ZeroMemory(plaintext);
        rows++;
    }
    Check(rows == 2, "Rotation preserved both encrypted records");
}
var reopened = new VaultStore(dataSource, newKeyOnly);
Check((await reopened.ListAsync(owner)).Count == 2, "Persisted cards survive reopening");
Check(await reopened.DeleteAsync(owner, mc.Id) && (await reopened.ListAsync(owner)).Single().IsPrimary, "Primary deletion promotes remaining card");
Check(!await reopened.DeleteAsync(owner, mc.Id), "Removed card cannot be deleted twice");
Check(await reopened.DeleteAsync(owner, visa.Id) && (await reopened.ListAsync(owner)).Count == 0, "Last card removed");
Check((await reopened.ListAsync(other)).Single().Id == mada.Id, "Other account unaffected");
await using (var countAudit = dataSource.CreateCommand("SELECT count(*) FROM repay_vault.audit WHERE owner_id=@owner AND action='created'"))
{
    countAudit.Parameters.AddWithValue("owner", owner);
    Check((long)(await countAudit.ExecuteScalarAsync())! == 2, "Audit does not duplicate idempotent adds");
}
await using (var checkDeleted = dataSource.CreateCommand("SELECT count(*) FROM repay_vault.cards WHERE owner_id=@owner"))
{
    checkDeleted.Parameters.AddWithValue("owner", owner);
    Check((long)(await checkDeleted.ExecuteScalarAsync())! == 0, "Deleted live database records absent");
}
// PostgreSQL, not the process clock/cache, is the durable nonce authority.
var claimedNonce=Guid.NewGuid();
var signedSeconds=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
Check(await reopened.TryClaimBridgeNonceAsync(claimedNonce,signedSeconds), "Database claims first nonce");
Check(!await new VaultStore(dataSource,newKeyOnly).TryClaimBridgeNonceAsync(claimedNonce,signedSeconds), "Database claim survives store reconstruction");
Check(!await reopened.TryClaimBridgeNonceAsync(Guid.NewGuid(),signedSeconds-120), "Database rejects stale signature time");
Check(!await reopened.TryClaimBridgeNonceAsync(Guid.NewGuid(),signedSeconds+120), "Database rejects future signature time");
Check(!await reopened.TryClaimBridgeNonceAsync(Guid.Empty,signedSeconds), "Database rejects empty nonce");
var oldNonce=Guid.NewGuid();
await using (var expiredNonce=dataSource.CreateCommand("INSERT INTO repay_vault.bridge_nonces(nonce,expires_at) VALUES(@nonce,statement_timestamp()-interval '10 minutes')"))
{
    expiredNonce.Parameters.AddWithValue("nonce",oldNonce);
    await expiredNonce.ExecuteNonQueryAsync();
}
Check(await reopened.TryClaimBridgeNonceAsync(Guid.NewGuid(),DateTimeOffset.UtcNow.ToUnixTimeSeconds()), "Nonce claim succeeds during expiry cleanup");
await using (var expiredCheck=dataSource.CreateCommand("SELECT EXISTS(SELECT 1 FROM repay_vault.bridge_nonces WHERE nonce=@nonce)"))
{
    expiredCheck.Parameters.AddWithValue("nonce",oldNonce);
    Check(await expiredCheck.ExecuteScalarAsync() is false, "Expired nonce is bounded-cleaned");
}

async Task RejectRuntimeAsync(VaultStore candidate, string label)
{
    try { await candidate.ValidateRuntimePrivilegesAsync(); }
    catch (InvalidOperationException) { Check(true,label); return; }
    throw new InvalidOperationException(label);
}
await RejectRuntimeAsync(reopened,"Managed runtime rejects privileged migration identity");

// The above DB-name guard confines this disposable role to the CI database.
var runtimeRole="repay_vault_ci_runtime_"+Guid.NewGuid().ToString("N");
var runtimePassword=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
await using (var setup=dataSource.CreateCommand($"""
    CREATE ROLE "{runtimeRole}" LOGIN PASSWORD '{runtimePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
    GRANT CONNECT ON DATABASE repay_vault_ci TO "{runtimeRole}";
    GRANT USAGE ON SCHEMA repay_vault TO "{runtimeRole}";
    GRANT SELECT,INSERT,UPDATE ON repay_vault.owners TO "{runtimeRole}";
    GRANT SELECT,INSERT,UPDATE,DELETE ON repay_vault.cards TO "{runtimeRole}";
    GRANT INSERT ON repay_vault.audit TO "{runtimeRole}";
    GRANT SELECT,INSERT,DELETE ON repay_vault.bridge_nonces TO "{runtimeRole}";
    """))
await setup.ExecuteNonQueryAsync();
var runtimeBuilder=new NpgsqlConnectionStringBuilder(builder.ConnectionString)
{
    Username=runtimeRole, Password=runtimePassword, Pooling=false
};
await using (var runtimeDataSource=NpgsqlDataSource.Create(runtimeBuilder.ConnectionString))
{
    var runtimeStore=new VaultStore(runtimeDataSource,newKeyOnly);
    await runtimeStore.ValidateRuntimePrivilegesAsync();
    Check(true,"Managed runtime accepts dedicated least-privilege DB role");
    var runtimeOwner=Guid.NewGuid();
    var runtimeCard=await runtimeStore.AddFixtureAsync(runtimeOwner,VaultFixture.Visa);
    Check(runtimeCard.IsPrimary && (await runtimeStore.ListAsync(runtimeOwner)).Count==1,"Least-privilege runtime writes cards and audit");
    Check(await runtimeStore.TryClaimBridgeNonceAsync(Guid.NewGuid(),DateTimeOffset.UtcNow.ToUnixTimeSeconds()),"Least-privilege runtime claims nonce");
    Check(await runtimeStore.DeleteAsync(runtimeOwner,runtimeCard.Id),"Least-privilege runtime deletes scoped fixture");
    async Task RejectSqlAsync(string sql,string label)
    {
        try
        {
            await using var denied=runtimeDataSource.CreateCommand(sql);
            await denied.ExecuteNonQueryAsync();
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege)
        { Check(true,label); return; }
        throw new InvalidOperationException(label);
    }
    await RejectSqlAsync("UPDATE repay_vault.audit SET action='deleted' WHERE false","Runtime cannot edit audit");
    await RejectSqlAsync("DELETE FROM repay_vault.audit WHERE false","Runtime cannot remove audit");
    await RejectSqlAsync("CREATE TABLE repay_vault.runtime_forbidden(id int)","Runtime cannot change schema");
    await using (var broad=dataSource.CreateCommand($"GRANT UPDATE(action) ON repay_vault.audit TO \"{runtimeRole}\""))
        await broad.ExecuteNonQueryAsync();
    await RejectRuntimeAsync(runtimeStore,"Managed runtime rejects even column-level audit update privileges");
    await using (var revoke=dataSource.CreateCommand($"REVOKE UPDATE(action) ON repay_vault.audit FROM \"{runtimeRole}\""))
        await revoke.ExecuteNonQueryAsync();
    await runtimeStore.ValidateRuntimePrivilegesAsync();
}

await VaultBridgeHttpChecks.RunAsync(reopened, Check);
Console.WriteLine($"RePay vault sandbox: {count} checks passed. No real-card or payment capability.");
