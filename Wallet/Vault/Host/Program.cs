using System.Security.Cryptography;
using Npgsql;
using RePay.Vault;

if (Environment.GetEnvironmentVariable("REPAY_VAULT_MODE") != "synthetic-only")
{
    Console.Error.WriteLine("Vault sandbox mode is required.");
    return 1;
}

VaultKeyRing keys;
try
{
    var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("REPAY_VAULT_KEY_V1") ?? "");
    try { keys = new VaultKeyRing(1, new Dictionary<int, byte[]> { [1] = key }); }
    finally { CryptographicOperations.ZeroMemory(key); }
}
catch
{
    Console.Error.WriteLine("Vault sandbox key configuration is missing or invalid.");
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
            await using (var probe = await dataSource.OpenConnectionAsync(startupTimeout.Token))
            {
                startupPhase = "database identity";
                await using var cmd = probe.CreateCommand();
                cmd.CommandText = "SELECT current_database()";
                var database = await cmd.ExecuteScalarAsync(startupTimeout.Token) as string;
                var expected = Environment.GetEnvironmentVariable("REPAY_VAULT_DB_NAME");
                if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, database, StringComparison.Ordinal))
                    throw new InvalidOperationException("Database identity mismatch.");
            }
            startupPhase = "schema initialization";
            await new VaultStore(dataSource, keys).InitializeAsync(startupTimeout.Token);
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

        var builder = WebApplication.CreateBuilder(args);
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
        // Health only. No enrollment, list, mutation, plaintext, or payment routes.
        app.MapGet("/", (ReadinessProbe probe) => probe.Ready
            ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
        app.MapGet("/health", (ReadinessProbe probe) => probe.Ready
            ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
        await app.RunAsync();
        return 0;
    }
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
    var caPath = Environment.GetEnvironmentVariable("REPAY_VAULT_DB_CA_PATH");
    if (!string.IsNullOrEmpty(caPath))
    {
        cs.SslMode = SslMode.VerifyFull;
        cs.RootCertificate = caPath;
    }
    // Require encrypted transport even in the sandbox. Without the private CA,
    // certificate/hostname verification is not guaranteed: production blocked.
    return cs.ConnectionString;
}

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
    return "server protocol or database error";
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
