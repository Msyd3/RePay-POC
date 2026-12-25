using System.Security.Cryptography;
using Npgsql;
using RePay.Vault;
using RePay.Vault.Bridge;
using RePay.Vault.Host;
using Microsoft.AspNetCore.RateLimiting;

if (Environment.GetEnvironmentVariable("REPAY_VAULT_MODE") != "synthetic-only")
{
    Console.Error.WriteLine("Vault sandbox mode is required.");
    return 1;
}

// Live card enrollment remains disabled in every schema mode. Existing sandbox
// deployments retain bootstrap behavior; managed runtime is explicit and fails
// closed if a privileged database account is supplied.
var schemaMode = Environment.GetEnvironmentVariable("REPAY_VAULT_SCHEMA_MODE") ?? "sandbox-bootstrap";
if (schemaMode is not ("sandbox-bootstrap" or "managed-runtime" or "migrate-only"))
{
    Console.Error.WriteLine("Invalid vault schema mode.");
    return 1;
}
if (schemaMode == "migrate-only")
{
    try
    {
        await using var migrationDatabase = NpgsqlDataSource.Create(BuildConnectionString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await VerifyDatabaseIdentityAsync(migrationDatabase, timeout.Token);
        await VaultStore.InitializeSchemaAsync(migrationDatabase, timeout.Token);
        Console.WriteLine("Vault schema migration completed.");
        return 0;
    }
    catch
    {
        Console.Error.WriteLine("Vault migration failed.");
        return 1;
    }
}

VaultKeyRing keys;
try
{
    // Existing synthetic deployments retain their old default. Wrapped keys
    // are opt-in and require the dedicated least-privilege runtime identity.
    var keyMode = Environment.GetEnvironmentVariable("REPAY_VAULT_KEY_MODE") ?? "sandbox-env";
    if (keyMode == "gcp-kms-wrapped" && schemaMode == "managed-runtime")
    {
        using var keyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        keys = await WrappedKeyLoader.LoadFromEnvironmentAsync(new GoogleWrappedKeyProvider(), keyTimeout.Token);
    }
    else if (keyMode == "sandbox-env")
    {
        var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("REPAY_VAULT_KEY_V1") ?? "");
        try { keys = new VaultKeyRing(1, new Dictionary<int, byte[]> { [1] = key }); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    else throw new InvalidOperationException("Invalid vault key mode.");
}
catch
{
    Console.Error.WriteLine("Vault key configuration is missing or invalid.");
    return 1;
}

using (keys)
{
    NpgsqlDataSource dataSource;
    try { dataSource = NpgsqlDataSource.Create(BuildConnectionString()); }
    catch
    {
        Console.Error.WriteLine("Vault sandbox database configuration is missing or invalid.");
        return 1;
    }

    await using (dataSource)
    {
        // The sandbox database is exclusively owned by this sandbox. In production
        // the migration identity and runtime identity must be separate.
        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var startupPhase = "database connection";
        try
        {
            // Test the TLS connection before running DDL. Distinguish transport and
            // authentication errors from schema initialization without logging credentials.
            startupPhase = "database identity";
            await VerifyDatabaseIdentityAsync(dataSource, startupTimeout.Token);
            var startupStore = new VaultStore(dataSource, keys);
            if (schemaMode == "managed-runtime")
            {
                startupPhase = "runtime privilege validation";
                await startupStore.ValidateRuntimePrivilegesAsync(startupTimeout.Token);
                startupPhase = "key version coverage";
                await startupStore.ValidateKeyCoverageAsync(startupTimeout.Token);
            }
            else
            {
                startupPhase = "sandbox schema initialization";
                await startupStore.InitializeAsync(startupTimeout.Token);
            }
        }
        catch (PostgresException ex)
        {
            Console.Error.WriteLine("Vault " + startupPhase + " failed (SQLSTATE " + ex.SqlState + "; " + ClassifyDatabaseError(ex.MessageText) + ").");
            return 1;
        }
        catch
        {
            Console.Error.WriteLine("Vault " + startupPhase + " failed: unavailable or unexpected database identity.");
            return 1;
        }

        var bridgeKey = VaultBridgeProtocol.ParseKey(Environment.GetEnvironmentVariable("REPAY_VAULT_BRIDGE_KEY_V1"));
        using var verifier = bridgeKey is null ? null : new VaultBridgeVerifier(bridgeKey);
        if (bridgeKey is not null) CryptographicOperations.ZeroMemory(bridgeKey);
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddFixedWindowLimiter("vault-bridge", limiter =>
            {
                limiter.PermitLimit = 120;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 1024;
        });
        if (int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var port) && port is > 0 and <= 65535)
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.Services.AddSingleton(new ReadinessProbe(dataSource));
        builder.Services.AddHostedService<ReadinessProbe>(sp => sp.GetRequiredService<ReadinessProbe>());
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
            await next();
        });
        app.UseRouting();
        app.UseRateLimiter();
        // Authenticated server-to-server test fixtures only. The bridge does not
        // exist without an independent key; no real-card or payment API exists.
        if (verifier is not null) app.MapSandboxCardBridge(new VaultStore(dataSource, keys), verifier);
        app.MapGet("/", (ReadinessProbe probe) => probe.Ready
            ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
        app.MapGet("/health", (ReadinessProbe probe) => probe.Ready
            ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
        await app.RunAsync();
        return 0;
    }
}

static async Task VerifyDatabaseIdentityAsync(NpgsqlDataSource database, CancellationToken ct)
{
    await using var probe = await database.OpenConnectionAsync(ct);
    await using var cmd = probe.CreateCommand();
    cmd.CommandText = "SELECT current_database()";
    var actual = await cmd.ExecuteScalarAsync(ct) as string;
    var expected = Environment.GetEnvironmentVariable("REPAY_VAULT_DB_NAME");
    if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, actual, StringComparison.Ordinal))
        throw new InvalidOperationException("Database identity mismatch.");
}

static string BuildConnectionString()
{
    // Use only the dedicated database attached to the vault application.
    var uriText = Environment.GetEnvironmentVariable("DIRECT_DATABASE_URL")
        ?? Environment.GetEnvironmentVariable("DATABASE_URL");
    var cs = new NpgsqlConnectionStringBuilder
    {
        SslMode = SslMode.Require,
        // Tarout's external endpoint uses a connection pooler; keep TLS mandatory
        // while avoiding Kerberos negotiation and redundant client-side pooling.
        GssEncryptionMode = GssEncryptionMode.Disable,
        Pooling = false,
        Timeout = 10,
        CommandTimeout = 10,
        IncludeErrorDetail = false,
        PersistSecurityInfo = false
    };
    var channelBindingSpecified = false;
    if (Uri.TryCreate(uriText, UriKind.Absolute, out var uri) &&
        uri.Scheme is "postgres" or "postgresql")
    {
        var userInfo = uri.UserInfo.Split(':', 2);
        if (userInfo.Length != 2) throw new InvalidOperationException("Invalid database configuration.");
        cs.Host = uri.Host;
        cs.Port = uri.Port > 0 ? uri.Port : 5432;
        cs.Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        cs.Username = Uri.UnescapeDataString(userInfo[0]);
        cs.Password = Uri.UnescapeDataString(userInfo[1]);
        // Preserve the provider's supported connection options, as the existing
        // RePay gateway does. Never accept arbitrary startup parameters.
        foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = segment.Split('=', 2);
            var name = DecodeUriQuery(pair[0]).ToLowerInvariant();
            var value = pair.Length == 2 ? DecodeUriQuery(pair[1]) : "";
            switch (name)
            {
                case "sslmode": case "ssl_mode":
                    if (value.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant() is not ("require" or "verifyca" or "verifyfull"))
                        throw new InvalidOperationException("Insecure TLS mode rejected.");
                    break; // The pinned provider certificate always upgrades this to VerifyFull.
                case "channel_binding":
                    cs["Channel Binding"] = value;
                    channelBindingSpecified = true;
                    break;
                case "sslrootcert":
                    break; // Use the certificate packaged by the deployment, not an arbitrary path.
                case "connect_timeout":
                    if (int.TryParse(value, out var seconds)) cs.Timeout = Math.Clamp(seconds, 3, 30);
                    break;
                case "application_name":
                    break; // Do not send arbitrary startup metadata from the connection URI.
                default: throw new InvalidOperationException("Unrecognized database URI option.");
            }
        }
    }
    else
    {
        cs.Host = Environment.GetEnvironmentVariable("PGHOST") ?? "";
        cs.Port = int.TryParse(Environment.GetEnvironmentVariable("PGPORT"), out var port) ? port : 5432;
        cs.Database = Environment.GetEnvironmentVariable("PGDATABASE") ?? "";
        cs.Username = Environment.GetEnvironmentVariable("PGUSER") ?? "";
        cs.Password = Environment.GetEnvironmentVariable("PGPASSWORD") ?? "";
    }
    if (string.IsNullOrEmpty(cs.Host) || string.IsNullOrEmpty(cs.Database)
        || string.IsNullOrEmpty(cs.Username) || string.IsNullOrEmpty(cs.Password))
        throw new InvalidOperationException("Missing database configuration.");
    var expected = Environment.GetEnvironmentVariable("REPAY_VAULT_DB_NAME");
    if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, cs.Database, StringComparison.Ordinal))
        throw new InvalidOperationException("Wrong database target.");
    var caPath = Environment.GetEnvironmentVariable("REPAY_VAULT_DB_CA_PATH");
    if (string.IsNullOrWhiteSpace(caPath) || !File.Exists(caPath))
        throw new InvalidOperationException("A pinned database certificate is required.");
    cs.SslMode = SslMode.VerifyFull;
    cs.RootCertificate = caPath;
    // For Tarout's external pooler, the provider's verified TLS certificate is
    // mandatory. If no explicit SASL channel-binding setting was supplied,
    // use the pooler-compatible mode rather than negotiating SCRAM-PLUS.
    if (string.Equals(cs.Host, "db.tarout.app", StringComparison.OrdinalIgnoreCase)
        && !channelBindingSpecified) cs["Channel Binding"] = "Disable";
    return cs.ConnectionString;
}

static string DecodeUriQuery(string value) => Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));

static string ClassifyDatabaseError(string message)
{
    // Emit only a fixed category; Postgres error details may contain sensitive data.
    if (message.Contains("unsupported startup parameter", StringComparison.OrdinalIgnoreCase)) return "unsupported startup parameter";
    if (message.Contains("unsupported protocol", StringComparison.OrdinalIgnoreCase)) return "unsupported protocol";
    if (message.Contains("password authentication", StringComparison.OrdinalIgnoreCase) || message.Contains("server login failed", StringComparison.OrdinalIgnoreCase)) return "authentication rejected";
    if (message.Contains("no such database", StringComparison.OrdinalIgnoreCase) || message.Contains("database does not exist", StringComparison.OrdinalIgnoreCase)) return "database rejected";
    if (message.Contains("prepared statement", StringComparison.OrdinalIgnoreCase)) return "prepared statement protocol";
    if (message.Contains("TLS", StringComparison.OrdinalIgnoreCase) || message.Contains("SSL", StringComparison.OrdinalIgnoreCase)) return "TLS negotiation";
    if (message.Contains("permission denied", StringComparison.OrdinalIgnoreCase)) return "insufficient permissions";
    // A fixed allowlist of diagnostic words, never the raw error, user, host, or credential.
    string[] tags = ["startup", "parameter", "auth", "login", "sasl", "scram", "channel binding", "unknown", "invalid", "packet", "protocol", "pool", "user", "database", "server", "client", "tls", "ssl", "permission", "closed", "connection", "not allowed", "not found", "not exist"];
    return "server protocol or database error [" + string.Join(",", tags.Where(tag => message.Contains(tag, StringComparison.OrdinalIgnoreCase))) + "]";
}

sealed class ReadinessProbe(NpgsqlDataSource database) : BackgroundService
{
    private volatile bool ready = true;
    public bool Ready => ready;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await using var cmd = database.CreateCommand("SELECT 1");
                cmd.CommandTimeout = 3;
                ready = await cmd.ExecuteScalarAsync(timeout.Token) is 1;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { ready = false; }
        }
    }
}
