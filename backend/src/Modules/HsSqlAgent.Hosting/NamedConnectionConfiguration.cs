using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Npgsql;
using StackExchange.Redis;

namespace HsSqlAgent.Hosting;

/// <summary>Resolve explicit named connection references before capability registration.</summary>
internal static class NamedConnectionConfiguration
{
    private static readonly Regex Name = new(@"\A[a-z][a-z0-9]*(?:[-_][a-z0-9]+)*\z",
        RegexOptions.CultureInvariant);

    internal static bool Bind(IConfiguration configuration, string path, object options, bool admin = false)
    {
        var section = configuration.GetSection(path);
        var reference = section.GetSection("Connection");
        if (!reference.Exists())
        {
            HsSqlAgentStandardHostExtensions.BindSection(configuration, path, options);
            return false;
        }

        var name = reference.Value;
        if (name is null || name.Length > 100 || !Name.IsMatch(name) || reference.GetChildren().Any())
            throw new InvalidOperationException($"Configuration setting '{path}:Connection' must name a connection.");
        if (section.GetSection("Provider").Exists() || section.GetSection("ConnectionString").Exists() ||
            (admin && configuration.GetSection("AppConnectionString").Exists()))
            throw new InvalidOperationException(
                $"Configuration section '{path}' cannot combine Connection with legacy Provider or ConnectionString settings.");

        var definitionPath = "Connections:" + name;
        var definition = configuration.GetSection(definitionPath);
        if (!definition.Exists())
            throw new InvalidOperationException($"Configuration setting '{path}:Connection' references a missing named connection.");

        var fields = definition.GetChildren().ToArray();
        if (!string.IsNullOrEmpty(definition.Value) || fields.Any(field => field.GetChildren().Any()) ||
            fields.Any(field => !new[] { "Provider", "ConnectionString", "Password" }
                .Contains(field.Key, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Configuration section '{definitionPath}' has an invalid connection definition.");

        var provider = definition["Provider"];
        var connectionString = definition["ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString) ||
            (admin
                ? !string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase)
                : !string.Equals(provider, "Redis", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                $"Configuration section '{definitionPath}' requires a compatible Provider and ConnectionString for '{path}'.");

        var resolved = Resolve(definitionPath, provider!, connectionString, definition["Password"]);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren().Where(child =>
                     !child.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)))
        {
            if (child.GetChildren().Any())
                throw new InvalidOperationException($"Configuration section '{path}' requires scalar capability options.");
            values[path + ":" + child.Key] = child.Value;
        }
        values[path + ":Provider"] = provider;
        values[path + ":ConnectionString"] = resolved;
        var projected = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var lifetime = projected as IDisposable;
        HsSqlAgentStandardHostExtensions.BindSection(projected, path, options);
        return true;
    }

    private static string Resolve(string path, string provider, string connectionString, string? password)
    {
        try
        {
            if (provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
            {
                var postgres = new NpgsqlConnectionStringBuilder(connectionString);
                if (password is not null)
                {
                    if (!string.IsNullOrEmpty(postgres.Password) || string.IsNullOrEmpty(password))
                        throw new FormatException();
                    postgres.Password = password;
                }
                return postgres.ConnectionString;
            }

            if (provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                if (password is not null)
                    throw new FormatException();
                return new SqliteConnectionStringBuilder(connectionString).ConnectionString;
            }

            var redis = ConfigurationOptions.Parse(connectionString);
            if (password is null)
                return connectionString;
            if (!string.IsNullOrEmpty(redis.Password) || string.IsNullOrEmpty(password))
                throw new FormatException();
            redis.Password = password;
            var resolved = redis.ToString(includePassword: true);
            // Redis uses comma-separated options. Reject a password that the
            // driver cannot round-trip rather than silently changing credentials
            // or interpreting part of them as another connection option.
            if (!string.Equals(ConfigurationOptions.Parse(resolved).Password, password, StringComparison.Ordinal))
                throw new FormatException();
            return resolved;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            // Connection parser errors may contain the supplied password.
            throw new InvalidOperationException(
                $"Configuration section '{path}' has an invalid ConnectionString or Password; supply a separate password only once.");
        }
    }
}
