using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Admin.Service.Data.Entites;
using Common.Models;
using HsSqlAgent.Server.Services;

namespace HsSqlAgent.Server.Models;

// Explicit portable contract, independent of persistence and lifecycle entities.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ImportCustomToolRequest
{
    [JsonPropertyName("dbManagementId")]
    public required int DbManagementId { get; init; }
    [JsonPropertyName("definition")]
    public required PortableCustomToolDefinition Definition { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PortableCustomToolDefinition
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }
    [JsonPropertyName("name")]
    public required string Name { get; init; }
    [JsonPropertyName("description")]
    public required string Description { get; init; }
    [JsonPropertyName("type")]
    public required string Type { get; init; }
    [JsonPropertyName("sqlTemplate")]
    public required string SqlTemplate { get; init; }
    [JsonPropertyName("parameters")]
    public required IReadOnlyList<PortableCustomToolParameter> Parameters { get; init; }

    internal CustomSqlTool ToDraft(int dbManagementId)
    {
        if (Format != "hs-sql-agent.custom-tool" || SchemaVersion != 1 ||
            string.IsNullOrWhiteSpace(Name) || !Regex.IsMatch(Name, @"\A[A-Za-z][A-Za-z0-9_-]{0,99}\z") || McpBuiltInTools.Names.Contains(Name) ||
            Description == null || Description.Length > 500 ||
            Type is not ("Query" or "DML") ||
            string.IsNullOrWhiteSpace(SqlTemplate) || SqlTemplate.Length > 128 * 1024 ||
            Parameters == null || Parameters.Count > 100 ||
            Parameters.Any(p => p == null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 ||
                p.Type is not ("string" or "number" or "boolean") || p.Description?.Length > 500))
            throw new InvalidOperationException("Invalid portable definition.");

        var parametersJson = JsonSerializer.Serialize(Parameters, JsonOptions);
        CustomToolSqlTemplate.ParseParameters(parametersJson);
        return new CustomSqlTool
        {
            Name = Name, Description = Description, Type = Type,
            SqlTemplate = SqlTemplate, ParametersJson = parametersJson,
            DbManagementId = dbManagementId, Status = CustomSqlToolStatuses.Draft
        };
    }

    internal static PortableCustomToolDefinition FromTool(CustomSqlTool tool)
    {
        var parameters = CustomToolSqlTemplate.ParseParameters(tool.ParametersJson);
        var definition = new PortableCustomToolDefinition
        {
            Format = "hs-sql-agent.custom-tool", SchemaVersion = 1,
            Name = tool.Name, Description = tool.Description,
            Type = string.Equals(tool.Type, "Query", StringComparison.OrdinalIgnoreCase) ? "Query" :
                string.Equals(tool.Type, "DML", StringComparison.OrdinalIgnoreCase) ? "DML" : tool.Type,
            SqlTemplate = tool.SqlTemplate,
            Parameters = parameters.Select(p => new PortableCustomToolParameter
            {
                Name = p.Name, Type = p.Type, Description = p.Description
            }).ToArray()
        };
        _ = definition.ToDraft(0);
        return definition;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PortableCustomToolParameter
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }
    [JsonPropertyName("type")]
    public required string Type { get; init; }
    [JsonPropertyName("description")]
    public string? Description { get; init; }
}
