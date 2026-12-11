using Npgsql;
using StackExchange.Redis;

namespace HsSqlAgent.Server.Extensions;

internal static class InfrastructureTransportPolicy
{
    internal static void RequireRedis(string provider, string? connectionString, string capability)
    {
        if (!string.Equals(provider, "Redis", StringComparison.OrdinalIgnoreCase)) return;
        var error = capability + " requires a valid Redis connection with TLS enabled.";
        try
        {
            if (string.IsNullOrWhiteSpace(connectionString) || !ConfigurationOptions.Parse(connectionString).Ssl)
                throw new InvalidOperationException(error);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            throw new InvalidOperationException(error);
        }
    }

    internal static string RequirePostgres(string connectionString)
    {
        const string error = "AdminStore requires PostgreSQL TLS with SSL Mode=VerifyFull and a network host.";
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connectionString);
            if (settings.SslMode != SslMode.VerifyFull || string.IsNullOrWhiteSpace(settings.Host) ||
                settings.Host.Split(',').Any(host => string.IsNullOrWhiteSpace(host) || host.TrimStart().StartsWith('/') || host.TrimStart().StartsWith('@')))
                throw new InvalidOperationException(error);
#if NET10_0_OR_GREATER
            settings.GssEncryptionMode = GssEncryptionMode.Disable;
#endif
            return settings.ConnectionString;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            throw new InvalidOperationException(error);
        }
    }
}
