using System.Reflection;
using System.Text.Json.Nodes;
using Admin.Service.Models;
using Common.Services;
using HsSqlAgent.Approvals.Webhook;
using HsSqlAgent.Server.Models;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class ConfigurationSchemaContractTests
{
    [Fact]
    public void Schema_ExposesCurrentTypedConfigurationProperties()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "backend", "Directory.Build.props")))
            root = root.Parent;
        Assert.NotNull(root);
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(root.FullName, "deploy", "appsettings.schema.json")))!;
        var sections = schema["properties"]!;
        var definitions = schema["definitions"]!;
        var contracts = new (JsonNode Schema, Type Options, string? Extra, string? Override)[]
        {
            (sections["SecretProtection"]!, typeof(SecretProtectionSettings), null, null),
            (definitions["keyRing"]!, typeof(SecretKeyRing), null, null),
            (sections["Mcp"]!, typeof(McpOptions), null, null),
            (sections["McpKeySettings"]!, typeof(McpKeySettings), null, null),
            (sections["JwtSettings"]!, typeof(HsSqlAgentJwtOptions), null, null),
            (sections["PasswordReset"]!, typeof(HsSqlAgentPasswordResetOptions), null, null),
            (sections["EnterpriseIdentity"]!, typeof(EnterpriseIdentityOptions), null, null),
            (sections["Bootstrap"]!, typeof(BootstrapOptions), null, "Databases"),
            (definitions["namedDatabase"]!, typeof(BootstrapDatabaseOptions), null, "McpKeys"),
            (definitions["legacyDatabase"]!, typeof(BootstrapDatabaseOptions), null, null),
            (definitions["namedKey"]!, typeof(BootstrapMcpKeyOptions), null, "AllowedTools"),
            (definitions["legacyKey"]!, typeof(BootstrapMcpKeyOptions), null, null),
            (definitions["adminDatabase"]!, typeof(HsSqlAgentAdminStoreOptions), "Connection", null),
            (definitions["cache"]!, typeof(CacheOptions), "Connection", null),
            (definitions["rateLimiter"]!, typeof(RateLimiterOptions), "Connection", null),
            (definitions["securityPolicy"]!, typeof(SecurityPolicySyncOptions), "Connection", null),
            (definitions["outboundDelivery"]!, typeof(OutboundDeliverySyncOptions), "Connection", null),
            (definitions["sqlConcurrency"]!, typeof(SqlConcurrencyOptions), "Connection", null),
            (definitions["approvalStore"]!, typeof(DmlApprovalStoreOptions), "Connection", null),
            (definitions["webhook"]!, typeof(WebhookApprovalOptions), null, null),
            (sections["Operability"]!, typeof(OperabilityOptions), null, null),
            (sections["Telemetry"]!, typeof(TelemetryOptions), null, null)
        };

        foreach (var (shape, type, extra, overridden) in contracts)
        {
            var properties = shape["properties"]!.AsObject();
            var options = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            var names = options.Select(property => property.Name);
            if (extra is not null) names = names.Append(extra);
            Assert.Equal(names.OrderBy(name => name, StringComparer.Ordinal),
                properties.Select(property => property.Key).OrderBy(name => name, StringComparer.Ordinal));

            foreach (var property in options.Where(property => property.Name != overridden))
            {
                var propertyShape = properties[property.Name]!;
                if (propertyShape["$ref"]?.GetValue<string>() is { } reference)
                    propertyShape = definitions[reference.Split('/').Last()]!;
                var nullableType = Nullable.GetUnderlyingType(property.PropertyType);
                if (nullableType == typeof(DateTimeOffset))
                {
                    Assert.Equal(new[] { "string", "null" },
                        propertyShape["type"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray());
                    Assert.Equal("date-time", propertyShape["format"]!.GetValue<string>());
                    continue;
                }
                var expectedType = property.PropertyType == typeof(bool) ? "boolean"
                    : property.PropertyType == typeof(int) ? "integer"
                    : property.PropertyType == typeof(string) || property.PropertyType == typeof(Uri) ||
                      property.PropertyType == typeof(TimeSpan) ? "string"
                    : property.PropertyType.IsGenericType &&
                      property.PropertyType.GetGenericTypeDefinition() == typeof(List<>) ? "array" : "object";
                Assert.Equal(expectedType, propertyShape["type"]!.GetValue<string>());
            }
        }

        Assert.Equal("array", definitions["namedKey"]!["properties"]!["AllowedTools"]!["type"]!.GetValue<string>());
        Assert.Equal("object", definitions["namedDatabase"]!["properties"]!["McpKeys"]!["type"]!.GetValue<string>());
        Assert.Equal("object", sections["Bootstrap"]!["properties"]!["Databases"]!["oneOf"]![0]!["type"]!.GetValue<string>());
    }
}
