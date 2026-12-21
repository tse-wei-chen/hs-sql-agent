namespace HsSqlAgent.Provider.Abstractions;

public sealed class ColumnInfo
{
    public ColumnInfo() { }

    public ColumnInfo(string name, string typeName, bool isPrimaryKey = false, int? primaryKeyOrdinal = null)
    {
        Name = name;
        Type = typeName;
        IsPrimaryKey = isPrimaryKey;
        PrimaryKeyOrdinal = primaryKeyOrdinal;
    }

    public string Name { get; set; } = string.Empty;
    public string Column { get => Name; set => Name = value; }
    public string Type { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsPrimaryKey { get; set; }
    public int? PrimaryKeyOrdinal { get; set; }
}