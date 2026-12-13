using System.Text.Json.Serialization;

namespace HsSqlAgent.Server.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CustomToolGitOpsRequest
{
    public required int DbManagementId { get; init; }
    public required PortableCustomToolDefinition Definition { get; init; }
    public string? PlanToken { get; init; }
}

public sealed record CustomToolGitOpsPlan(
    int ToolId,
    int DbManagementId,
    string Action,
    string PlanToken,
    PortableCustomToolDefinition Current,
    PortableCustomToolDefinition Desired,
    string Status,
    int? PublishedRevisionId);
