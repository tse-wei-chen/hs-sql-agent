using HsSqlAgent.Provider.Abstractions;

namespace SqlAgent.Service.Factories;

public sealed class BuildDbConnectionModel : BuildDbConnectionModelBase
{
    public string Provider { get; set; } = string.Empty;
}

public sealed class TestDbConnectionBase : BuildDbConnectionModelBase
{
    public SqlAgentToolType? SqlProvider { get; set; }
}

public sealed class TestDbConnectionVM
{
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
}