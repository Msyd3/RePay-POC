using Npgsql;

namespace RePay.WhatsAppPoc.Services;

public static class PostgresConnectionStrings
{
    // Accept provider PostgreSQL URIs and native Npgsql strings. Never log inputs.
    public static NpgsqlConnectionStringBuilder Parse(string value)
    {
        if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return new NpgsqlConnectionStringBuilder(value);

        try
        {
            var uri = new Uri(value, UriKind.Absolute);
            var credentials = uri.UserInfo.Split(':', 2);
            if (string.IsNullOrEmpty(uri.Host) || credentials.Length != 2
                || string.IsNullOrEmpty(credentials[0]) || uri.AbsolutePath.Length < 2
                || !string.IsNullOrEmpty(uri.Fragment))
                throw new FormatException();

            var result = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.Port <= 0 ? 5432 : uri.Port,
                Username = Uri.UnescapeDataString(credentials[0]),
                Password = Uri.UnescapeDataString(credentials[1]),
                Database = Uri.UnescapeDataString(uri.AbsolutePath[1..]),
                SslMode = SslMode.Require
            };
            foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = segment.Split('=', 2);
                var name = Decode(pair[0]).ToLowerInvariant();
                var setting = name switch
                {
                    "sslmode" or "ssl_mode" => "SSL Mode",
                    "channel_binding" => "Channel Binding",
                    "sslrootcert" => "Root Certificate",
                    "connect_timeout" => "Timeout",
                    "application_name" => "Application Name",
                    _ => throw new FormatException()
                };
                result[setting] = pair.Length == 2 ? Decode(pair[1]) : "";
            }
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new InvalidOperationException("Invalid PostgreSQL URI configuration.");
        }
    }

    private static string Decode(string value) =>
        Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));
}
