using System.Data.Common;
using System.Text.Json;

namespace HsSqlAgent.Provider.Abstractions;

public abstract class SqlProviderBase :
    ISqlProvider,
    IDbConnectionFactory,
    IProviderMetadataReader,
    IProviderTableLookup,
    IProviderDmlPreviewTransactionSource
{
    private IProviderErrorMapper? _errors;
    private IDmlPreviewTransactionFactory? _previewTransactions;

    public abstract SqlAgentToolType DbType { get; }
    public SqlAgentToolType Type => DbType;
    public IDbConnectionFactory Connections => this;
    public IProviderMetadataReader Metadata => this;
    public IProviderErrorMapper Errors => _errors ??= new ProviderExecutionErrorMapper(DbType);
    public virtual IDmlPreviewTransactionFactory PreviewTransactions =>
        _previewTransactions ??= new ProviderDmlPreviewTransactionFactory();

    // PostgreSQL and MySQL share the same structured transport contract.
    // Historical SQL Server flags were stored by the UI for every provider;
    // keep them inert rather than silently reinterpreting existing credentials.
    protected static bool RequiresVerifiedTls(string? extraSettings)
    {
        if (string.IsNullOrWhiteSpace(extraSettings)) return false;
        const string error = "ExtraSettings contains an unsupported or duplicate transport option.";
        try
        {
            using var document = JsonDocument.Parse(extraSettings);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException(error, nameof(extraSettings));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var verified = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new ArgumentException(error, nameof(extraSettings));
                if (property.Name == "SslMode" && property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is "VerifyFull" or "DriverDefault")
                    verified = property.Value.GetString() == "VerifyFull";
                else if (!(property.Name is "Encrypt" or "TrustServerCertificate" &&
                           property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False))
                    throw new ArgumentException(error, nameof(extraSettings));
            }
            return verified;
        }
        catch (JsonException)
        {
            throw new ArgumentException(error, nameof(extraSettings));
        }
    }

    public abstract string BuildConnectionString(BuildDbConnectionModelBase model);
    public abstract DbConnection CreateConnection(string? connectionString);
    public abstract Task<List<string>> GetSchemasAsync(string connectionString, CancellationToken cancellationToken = default);
    public abstract Task<List<string>> GetTablesAsync(string connectionString, string schemaName, CancellationToken cancellationToken = default);

    public virtual async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        string connectionString,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var matches = new List<DatabaseTableMetadata>();
        var schemas = await GetSchemasAsync(connectionString, cancellationToken);
        foreach (var schema in schemas)
        {
            var tables = await GetTablesAsync(connectionString, schema, cancellationToken);
            foreach (var table in tables)
            {
                if (string.Equals(table, tableName, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new DatabaseTableMetadata(schema, table));
            }
        }

        return matches;
    }

    public abstract Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default);
    public abstract Task<List<DatabaseUniqueKeyMetadata>> GetUniqueKeysAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default);

    DbConnection IDbConnectionFactory.Create(string connectionString) => CreateConnection(connectionString);
    async Task<IReadOnlyList<string>> IProviderMetadataReader.GetSchemasAsync(string connectionString, CancellationToken cancellationToken) => await GetSchemasAsync(connectionString, cancellationToken);
    async Task<IReadOnlyList<string>> IProviderMetadataReader.GetTablesAsync(string connectionString, string schema, CancellationToken cancellationToken) => await GetTablesAsync(connectionString, schema, cancellationToken);

    async Task<IReadOnlyList<DatabaseColumnMetadata>> IProviderMetadataReader.GetColumnsAsync(string connectionString, string schema, string table, CancellationToken cancellationToken)
    {
        var columns = await GetColumnsAsync(connectionString, schema, table, cancellationToken);
        return columns.Select(column => new DatabaseColumnMetadata(schema, table, column.Name, column.Type, column.IsPrimaryKey, column.PrimaryKeyOrdinal)).ToArray();
    }

    async Task<IReadOnlyList<DatabaseUniqueKeyMetadata>> IProviderMetadataReader.GetUniqueKeysAsync(string connectionString, string schema, string table, CancellationToken cancellationToken) =>
        await GetUniqueKeysAsync(connectionString, schema, table, cancellationToken);
}
