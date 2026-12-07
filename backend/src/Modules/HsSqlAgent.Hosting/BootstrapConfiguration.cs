using System.Text.RegularExpressions;
using HsSqlAgent.Server.Models;
using Microsoft.Extensions.Configuration;

namespace HsSqlAgent.Hosting;

/// <summary>Translate named configuration into the existing public runtime contract.</summary>
internal static class BootstrapConfiguration
{
    private static readonly Regex ResourceName = new(
        @"\A[a-z][a-z0-9]*(?:[-_][a-z0-9]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArrayIndex = new(@"\A[0-9]+\z", RegexOptions.CultureInvariant);

    internal static void Bind(IConfiguration configuration, BootstrapOptions options)
    {
        var section = configuration.GetSection("Bootstrap");
        var databases = section.GetSection("Databases");
        RequireObject(section);
        RequireObject(databases);
        var entries = databases.GetChildren().ToArray();

        // Keep the existing indexed contract for old deployments. Do not let
        // IConfiguration's case-insensitive merged view silently combine both.
        if (entries.All(entry => ArrayIndex.IsMatch(entry.Key)))
        {
            foreach (var database in entries)
            {
                RequireObject(database);
                var keys = database.GetSection("McpKeys");
                RequireObject(keys);
                if (keys.GetChildren().Any(key => !ArrayIndex.IsMatch(key.Key)))
                    throw InvalidShape(keys.Path);
            }
            BindStrict(section, options);
            return;
        }

        // Reject a stale indexed secret overlay as well as a mixed JSON shape.
        var keyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren().Where(child =>
                     !child.Key.Equals("Databases", StringComparison.OrdinalIgnoreCase)))
            Copy(child, "Bootstrap:" + child.Key, normalized);

        for (var index = 0; index < entries.Length; index++)
        {
            var database = entries[index];
            RequireName(database);
            var target = $"Bootstrap:Databases:{index}";
            CopyResource(database, target, "McpKeys", normalized);
            var keys = database.GetSection("McpKeys");
            RequireObject(keys);
            var keyIndex = 0;
            foreach (var key in keys.GetChildren())
            {
                RequireName(key);
                if (!keyIds.Add(key.Key))
                    throw new InvalidOperationException(
                        $"Configuration section '{keys.Path}' contains a duplicate global MCP key identifier.");
                var keyTarget = $"{target}:McpKeys:{keyIndex++}";
                CopyResource(key, keyTarget, "AllowedTools", normalized);
                var tools = key.GetSection("AllowedTools");
                var values = tools.GetChildren().ToArray();
                if (values.Length == 0)
                {
                    // An omitted/empty collection has the same meaning as an
                    // omitted legacy grant; it never creates a wildcard key.
                    if (!string.IsNullOrEmpty(tools.Value))
                        throw InvalidShape(tools.Path);
                    continue;
                }

                if (!string.IsNullOrEmpty(tools.Value) ||
                    values.Any(value => !ArrayIndex.IsMatch(value.Key) ||
                        value.GetChildren().Any() || string.IsNullOrWhiteSpace(value.Value) ||
                        value.Value!.Contains(',')))
                    throw InvalidShape(tools.Path);

                normalized[keyTarget + ":AllowedTools"] =
                    string.Join(",", values.Select(value => value.Value!.Trim()));
            }
        }

        // Only this transient adapter uses numeric indices. The operator's
        // configuration is addressed solely by resource name, including secrets.
        var effective = new ConfigurationBuilder().AddInMemoryCollection(normalized).Build();
        BindStrict(effective.GetSection("Bootstrap"), options);
        if (options.Enabled && options.Databases.Any(database => string.IsNullOrWhiteSpace(database.Provider)))
            throw new InvalidOperationException("Each named Bootstrap database requires Provider.");
    }

    private static void CopyResource(IConfigurationSection resource, string target, string excluded,
        Dictionary<string, string?> normalized)
    {
        RequireObject(resource);
        var id = resource.GetSection("BootstrapId");
        if (id.GetChildren().Any() ||
            (id.Value is not null && !string.Equals(id.Value, resource.Key, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                $"Configuration setting '{id.Path}' must match its resource name.");

        normalized[target + ":BootstrapId"] = resource.Key;
        foreach (var child in resource.GetChildren().Where(child =>
                     !child.Key.Equals(excluded, StringComparison.OrdinalIgnoreCase) &&
                     !child.Key.Equals("BootstrapId", StringComparison.OrdinalIgnoreCase)))
        {
            // Runtime resource fields are scalar. Do not ignore nested values
            // that the framework might otherwise bind as an empty string.
            if (child.GetChildren().Any())
                throw InvalidShape(child.Path);
            normalized[target + ":" + child.Key] = child.Value;
        }
    }

    private static void Copy(IConfigurationSection source, string target,
        Dictionary<string, string?> normalized)
    {
        normalized[target] = source.Value;
        foreach (var child in source.GetChildren())
            Copy(child, target + ":" + child.Key, normalized);
    }

    private static void RequireName(IConfigurationSection section)
    {
        if (section.Key.Length > 100 || !ResourceName.IsMatch(section.Key))
            throw new InvalidOperationException(
                $"Configuration section '{section.ParentPath()}' requires named resources (lowercase letters, digits, single hyphens or underscores; start with a letter). Do not mix named and indexed configuration.");
    }

    private static void RequireObject(IConfigurationSection section)
    {
        if (!string.IsNullOrEmpty(section.Value))
            throw InvalidShape(section.Path);
    }

    private static InvalidOperationException InvalidShape(string path) =>
        new($"Configuration section '{path}' has an invalid resource shape.");

    private static void BindStrict(IConfigurationSection section, BootstrapOptions options)
    {
        try
        {
            section.Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("Configuration section 'Bootstrap' contains an invalid value or unknown setting.");
        }
    }

    private static string ParentPath(this IConfigurationSection section) =>
        section.Path[..section.Path.LastIndexOf(':')];
}
