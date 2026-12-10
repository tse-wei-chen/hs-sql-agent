namespace HsSqlAgent.Server.Authorization;

/// <summary>Explicitly opts a permission-protected controller action into the machine API surface.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true)]
public sealed class ManagementApiOperationAttribute : Attribute { }
