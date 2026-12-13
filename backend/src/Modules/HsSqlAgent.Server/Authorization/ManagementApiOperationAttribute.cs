namespace HsSqlAgent.Server.Authorization;

/// <summary>Explicitly opts a permission-protected controller action into the machine API surface.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true)]
public sealed class ManagementApiOperationAttribute : Attribute
{
    // Only explicitly annotated paths accept a bounded key. A missing
    // declaration requires global access, not an inferred route ID.
    public string? DatabaseRouteParameter { get; set; }
    public bool DatabaseCollection { get; set; }
    // GitOps plan/apply validate the actual draft and published revision inside
    // the reconciliation action; a tool ID is not a database ID.
    public bool ScopedGitOps { get; set; }
    // Only the guarded MCP credential actions may use an explicit delegation envelope.
    public bool ScopedMcpDelegation { get; set; }
}
