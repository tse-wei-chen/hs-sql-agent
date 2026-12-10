namespace HsSqlAgent.Server.Authorization;

/// <summary>Explicitly opts a permission-protected controller action into the machine API surface.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true)]
public sealed class ManagementApiOperationAttribute : Attribute
{
    // Only these explicitly annotated database read paths accept a bounded key.
    // A missing declaration requires global access, not an inferred route ID.
    public string? DatabaseRouteParameter { get; set; }
    public bool DatabaseCollection { get; set; }
}
