using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using HsSqlAgent.Provider.Abstractions;

namespace HsSqlAgent.Provider.SqlServer;

public class MsSqlServerProvider :
    SqlProviderBase,
    IProviderDmlResultRowMetadataReader,
    IProviderConnectionMetadataReader,
    IProviderConnectionDmlResultRowMetadataReader,
    IProviderConnectionDmlPlanningMetadataReader, IProviderTransactionDmlPlanningMetadataReader
{
    public override SqlAgentToolType DbType => SqlAgentToolType.MsSqlServer;

    public override string BuildConnectionString(BuildDbConnectionModelBase model)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = model.Host,
            UserID = model.Username,
            Password = model.Password,
            InitialCatalog = model.Database,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false
        };
        if (!string.IsNullOrEmpty(model.Port)) builder.DataSource += $",{model.Port}";
        if (!string.IsNullOrWhiteSpace(model.ExtraSettings))
        {
            const string error = "ExtraSettings accepts only unique Encrypt and TrustServerCertificate boolean values.";
            try
            {
                using var settings = JsonDocument.Parse(model.ExtraSettings);
                if (settings.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException(error, nameof(model.ExtraSettings));

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in settings.RootElement.EnumerateObject())
                {
                    if (!seen.Add(property.Name) ||
                        property.Name is not ("Encrypt" or "TrustServerCertificate") ||
                        property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException(error, nameof(model.ExtraSettings));

                    if (property.Name == "Encrypt")
                        builder.Encrypt = property.Value.GetBoolean();
                    else
                        builder.TrustServerCertificate = property.Value.GetBoolean();
                }
            }
            catch (JsonException)
            {
                throw new ArgumentException(error, nameof(model.ExtraSettings));
            }
        }
        return builder.ConnectionString;
    }

    public override DbConnection CreateConnection(string? connectionString) => new SqlConnection(connectionString);

    public override async Task<List<string>> GetSchemasAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT name FROM sys.schemas WHERE principal_id = 1 OR name = 'dbo';";
        using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return [.. await connection.QueryAsync<string>(new CommandDefinition(sql, cancellationToken: cancellationToken))];
    }

    public override async Task<List<string>> GetTablesAsync(string connectionString, string schemaName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT TABLE_NAME
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = @schemaName
              AND TABLE_TYPE = 'BASE TABLE';";
        return [.. await connection.QueryAsync<string>(new CommandDefinition(sql, new { schemaName }, cancellationToken: cancellationToken))];
    }

    public override async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        string connectionString,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT s.name AS SCHEMA_NAME, t.name AS TABLE_NAME
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE (s.principal_id = 1 OR s.name = 'dbo')
              AND LOWER(t.name) = LOWER(@tableName);";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.SCHEMA_NAME,
            (string)row.TABLE_NAME))];
    }

    public async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        DbConnection connection,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string sql = @"
            SELECT s.name AS SCHEMA_NAME, t.name AS TABLE_NAME
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE (s.principal_id = 1 OR s.name = 'dbo')
              AND LOWER(t.name) = LOWER(@tableName);";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.SCHEMA_NAME,
            (string)row.TABLE_NAME))];
    }

    public override async Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT c.COLUMN_NAME, c.DATA_TYPE,
                   CASE WHEN ic.column_id IS NULL THEN CAST(0 AS bit) ELSE CAST(1 AS bit) END AS IS_PRIMARY_KEY,
                   ic.key_ordinal AS PRIMARY_KEY_ORDINAL
            FROM INFORMATION_SCHEMA.COLUMNS c
            LEFT JOIN sys.schemas s ON s.name = c.TABLE_SCHEMA
            LEFT JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = c.TABLE_NAME
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
            LEFT JOIN sys.columns sc ON sc.object_id = t.object_id AND sc.name = c.COLUMN_NAME
            LEFT JOIN sys.index_columns ic ON ic.object_id = t.object_id AND ic.index_id = i.index_id AND ic.column_id = sc.column_id
            WHERE c.TABLE_SCHEMA = @schemaName AND c.TABLE_NAME = @tableName
            ORDER BY c.ORDINAL_POSITION";
        var rows = await connection.QueryAsync(new CommandDefinition(sql, new { schemaName, tableName }, cancellationToken: cancellationToken));
        return [.. rows.Select(r => new ColumnInfo((string)r.COLUMN_NAME, (string)r.DATA_TYPE, (bool)r.IS_PRIMARY_KEY,
            r.PRIMARY_KEY_ORDINAL is null ? null : Convert.ToInt32(r.PRIMARY_KEY_ORDINAL)))];
    }

    public async Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
        DbConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string sql = @"
            SELECT c.COLUMN_NAME, c.DATA_TYPE,
                   CASE WHEN ic.column_id IS NULL THEN CAST(0 AS bit) ELSE CAST(1 AS bit) END AS IS_PRIMARY_KEY,
                   ic.key_ordinal AS PRIMARY_KEY_ORDINAL
            FROM INFORMATION_SCHEMA.COLUMNS c
            LEFT JOIN sys.schemas s ON s.name = c.TABLE_SCHEMA
            LEFT JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = c.TABLE_NAME
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
            LEFT JOIN sys.columns sc ON sc.object_id = t.object_id AND sc.name = c.COLUMN_NAME
            LEFT JOIN sys.index_columns ic ON ic.object_id = t.object_id AND ic.index_id = i.index_id AND ic.column_id = sc.column_id
            WHERE c.TABLE_SCHEMA = @schemaName AND c.TABLE_NAME = @tableName
            ORDER BY c.ORDINAL_POSITION";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(r => new DatabaseColumnMetadata(
            schemaName,
            tableName,
            (string)r.COLUMN_NAME,
            (string)r.DATA_TYPE,
            (bool)r.IS_PRIMARY_KEY,
            r.PRIMARY_KEY_ORDINAL is null ? null : Convert.ToInt32(r.PRIMARY_KEY_ORDINAL)))];
    }

    public Task<IReadOnlyList<DatabaseDmlPlanningMetadata>> GetDmlPlanningMetadataAsync(
        DbConnection connection,
        string? schemaName,
        string tableName,
        bool includeColumns,
        DmlOperation? triggerOperation = null,
        CancellationToken cancellationToken = default) =>
        ReadPlanningMetadataAsync(
            connection, null, schemaName, tableName, includeColumns, triggerOperation, cancellationToken);

    public Task<IReadOnlyList<DatabaseDmlPlanningMetadata>> GetDmlPlanningMetadataInTransactionAsync(
        DbConnection connection,
        DbTransaction transaction,
        string? schemaName,
        string tableName,
        bool includeColumns,
        DmlOperation? triggerOperation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("Schema metadata transaction does not belong to its connection.");
        return ReadPlanningMetadataAsync(
            connection, transaction, schemaName, tableName, includeColumns, triggerOperation, cancellationToken);
    }

    private async Task<IReadOnlyList<DatabaseDmlPlanningMetadata>> ReadPlanningMetadataAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string? schemaName,
        string tableName,
        bool includeColumns,
        DmlOperation? triggerOperation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var eventType = triggerOperation switch
        {
            null => null,
            DmlOperation.Insert => "INSERT",
            DmlOperation.Update => "UPDATE",
            DmlOperation.Delete => "DELETE",
            _ => throw new ArgumentOutOfRangeException(
                nameof(triggerOperation),
                triggerOperation,
                "SQL Server DML trigger metadata supports INSERT, UPDATE, and DELETE only.")
        };

        const string sql = @"
            SELECT
                s.name AS SCHEMA_NAME,
                t.name AS TABLE_NAME,
                CASE WHEN @includeColumns = 1 THEN c.name ELSE NULL END AS COLUMN_NAME,
                CASE WHEN @includeColumns = 1 THEN ty.name ELSE NULL END AS DATA_TYPE,
                CAST(CASE
                    WHEN @includeColumns = 1 AND ic.column_id IS NOT NULL THEN 1
                    ELSE 0
                END AS bit) AS IS_PRIMARY_KEY,
                CASE WHEN @includeColumns = 1 THEN ic.key_ordinal ELSE NULL END AS PRIMARY_KEY_ORDINAL,
                CASE
                    WHEN @eventType IS NULL THEN NULL
                    ELSE HAS_PERMS_BY_NAME(
                        QUOTENAME(s.name) + N'.' + QUOTENAME(t.name),
                        'OBJECT',
                        'VIEW DEFINITION')
                END AS CAN_VIEW_DEFINITION,
                CASE
                    WHEN @eventType IS NULL THEN NULL
                    ELSE CAST(CASE WHEN EXISTS (
                        SELECT 1
                        FROM sys.triggers tr
                        JOIN sys.trigger_events te ON te.object_id = tr.object_id
                        WHERE tr.parent_id = t.object_id
                          AND tr.is_disabled = 0
                          AND te.type_desc = @eventType
                    ) THEN 1 ELSE 0 END AS bit)
                END AS HAS_ENABLED_TRIGGER
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            LEFT JOIN sys.columns c
              ON c.object_id = t.object_id
             AND @includeColumns = 1
            LEFT JOIN sys.types ty
              ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.indexes i
              ON i.object_id = t.object_id
             AND i.is_primary_key = 1
            LEFT JOIN sys.index_columns ic
              ON ic.object_id = t.object_id
             AND ic.index_id = i.index_id
             AND ic.column_id = c.column_id
            WHERE LOWER(t.name) = LOWER(@tableName)
              AND (
                  (@schemaName IS NULL AND (s.principal_id = 1 OR s.name = 'dbo'))
                  OR (@schemaName IS NOT NULL AND LOWER(s.name) = LOWER(@schemaName))
              )
            ORDER BY s.name, t.name, c.column_id;";

        var rows = (await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName, includeColumns, eventType },
            transaction: transaction, cancellationToken: cancellationToken))).ToArray();

        return [.. rows
            .GroupBy(row => ((string)row.SCHEMA_NAME, (string)row.TABLE_NAME))
            .Select(group =>
            {
                bool? hasEnabledTrigger = null;
                if (triggerOperation.HasValue)
                {
                    var first = group.First();
                    if (first.CAN_VIEW_DEFINITION is not null
                        && Convert.ToInt32(first.CAN_VIEW_DEFINITION) == 1)
                    {
                        hasEnabledTrigger = (bool)first.HAS_ENABLED_TRIGGER;
                    }
                }

                return new DatabaseDmlPlanningMetadata(
                    group.Key.Item1,
                    group.Key.Item2,
                    [.. group
                        .Where(row => row.COLUMN_NAME is not null)
                        .Select(row => new DatabaseColumnMetadata(
                            group.Key.Item1,
                            group.Key.Item2,
                            (string)row.COLUMN_NAME,
                            (string)row.DATA_TYPE,
                            (bool)row.IS_PRIMARY_KEY,
                            row.PRIMARY_KEY_ORDINAL is null
                                ? null
                                : Convert.ToInt32(row.PRIMARY_KEY_ORDINAL))) ],
                    hasEnabledTrigger);
            })];
    }

    public async Task<bool> HasEnabledDmlTriggerAsync(
        string connectionString,
        string schemaName,
        string tableName,
        DmlOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var eventType = operation switch
        {
            DmlOperation.Insert => "INSERT",
            DmlOperation.Update => "UPDATE",
            DmlOperation.Delete => "DELETE",
            _ => throw new ArgumentOutOfRangeException(
                nameof(operation),
                operation,
                "SQL Server DML trigger metadata supports INSERT, UPDATE, and DELETE only.")
        };

        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            DECLARE @qualified nvarchar(517) =
                QUOTENAME(@schemaName) + N'.' + QUOTENAME(@tableName);
            DECLARE @objectId int = OBJECT_ID(@qualified, N'U');

            SELECT
                @objectId AS OBJECT_ID,
                HAS_PERMS_BY_NAME(@qualified, 'OBJECT', 'VIEW DEFINITION') AS CAN_VIEW_DEFINITION,
                CAST(CASE WHEN @objectId IS NOT NULL AND EXISTS (
                    SELECT 1
                    FROM sys.triggers tr
                    JOIN sys.trigger_events te ON te.object_id = tr.object_id
                    WHERE tr.parent_id = @objectId
                      AND tr.is_disabled = 0
                      AND te.type_desc = @eventType
                ) THEN 1 ELSE 0 END AS bit) AS HAS_ENABLED_TRIGGER;";

        var row = await connection.QuerySingleAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName, eventType },
            cancellationToken: cancellationToken));

        if (row.OBJECT_ID is null)
        {
            throw new InvalidOperationException(
                $"SQL Server trigger metadata could not resolve target table '{schemaName}.{tableName}'.");
        }

        if (row.CAN_VIEW_DEFINITION is null || Convert.ToInt32(row.CAN_VIEW_DEFINITION) != 1)
        {
            throw new InvalidOperationException(
                $"SQL Server OUTPUT trigger assurance for '{schemaName}.{tableName}' requires VIEW DEFINITION metadata visibility; Core remains fail-closed when trigger metadata completeness cannot be proven.");
        }

        return (bool)row.HAS_ENABLED_TRIGGER;
    }

    public async Task<bool> HasEnabledDmlTriggerAsync(
        DbConnection connection,
        string schemaName,
        string tableName,
        DmlOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var eventType = operation switch
        {
            DmlOperation.Insert => "INSERT",
            DmlOperation.Update => "UPDATE",
            DmlOperation.Delete => "DELETE",
            _ => throw new ArgumentOutOfRangeException(
                nameof(operation),
                operation,
                "SQL Server DML trigger metadata supports INSERT, UPDATE, and DELETE only.")
        };

        const string sql = @"
            DECLARE @qualified nvarchar(517) =
                QUOTENAME(@schemaName) + N'.' + QUOTENAME(@tableName);
            DECLARE @objectId int = OBJECT_ID(@qualified, N'U');

            SELECT
                @objectId AS OBJECT_ID,
                HAS_PERMS_BY_NAME(@qualified, 'OBJECT', 'VIEW DEFINITION') AS CAN_VIEW_DEFINITION,
                CAST(CASE WHEN @objectId IS NOT NULL AND EXISTS (
                    SELECT 1
                    FROM sys.triggers tr
                    JOIN sys.trigger_events te ON te.object_id = tr.object_id
                    WHERE tr.parent_id = @objectId
                      AND tr.is_disabled = 0
                      AND te.type_desc = @eventType
                ) THEN 1 ELSE 0 END AS bit) AS HAS_ENABLED_TRIGGER;";

        var row = await connection.QuerySingleAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName, eventType },
            cancellationToken: cancellationToken));

        if (row.OBJECT_ID is null)
        {
            throw new InvalidOperationException(
                $"SQL Server trigger metadata could not resolve target table '{schemaName}.{tableName}'.");
        }

        if (row.CAN_VIEW_DEFINITION is null || Convert.ToInt32(row.CAN_VIEW_DEFINITION) != 1)
        {
            throw new InvalidOperationException(
                $"SQL Server OUTPUT trigger assurance for '{schemaName}.{tableName}' requires VIEW DEFINITION metadata visibility; Core remains fail-closed when trigger metadata completeness cannot be proven.");
        }

        return (bool)row.HAS_ENABLED_TRIGGER;
    }

    public override async Task<List<DatabaseUniqueKeyMetadata>> GetUniqueKeysAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT i.name AS INDEX_NAME, i.is_primary_key AS IS_PRIMARY_KEY, i.has_filter AS IS_PARTIAL,
                   i.is_disabled AS IS_DISABLED, i.is_hypothetical AS IS_HYPOTHETICAL,
                   ic.key_ordinal AS KEY_ORDINAL, c.name AS COLUMN_NAME, c.is_computed AS IS_COMPUTED
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_unique = 1
            LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = @schemaName AND t.name = @tableName
            ORDER BY i.name, ic.key_ordinal";
        var rows = (await connection.QueryAsync(new CommandDefinition(sql, new { schemaName, tableName }, cancellationToken: cancellationToken))).ToArray();
        return [.. rows.GroupBy(row => (string)row.INDEX_NAME, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var ordered = group.OrderBy(row => row.KEY_ORDINAL is null ? int.MaxValue : Convert.ToInt32(row.KEY_ORDINAL)).ToArray();
            var first = ordered[0];
            return new DatabaseUniqueKeyMetadata(schemaName, tableName, group.Key, (bool)first.IS_PRIMARY_KEY,
                ordered.Where(row => row.COLUMN_NAME is not null).Select(row => (string)row.COLUMN_NAME).ToArray(),
                IsPartial: (bool)first.IS_PARTIAL,
                HasExpressions: ordered.Any(row => row.IS_COMPUTED is not null && (bool)row.IS_COMPUTED),
                IsEnforced: !(bool)first.IS_DISABLED && !(bool)first.IS_HYPOTHETICAL);
        })];
    }

    public static async Task PinSourceExclusiveAsync(
        DbConnection connection, DbTransaction transaction, string schema, string table,
        CancellationToken cancellationToken)
    {
        RequireTransactionConnection(connection, transaction);
        static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = 10;
        cmd.CommandText = $"SELECT TOP (1) 1 FROM {Quote(schema)}.{Quote(table)} WITH (TABLOCKX, HOLDLOCK)";
        await cmd.ExecuteScalarAsync(cancellationToken);
    }

    public static async Task PinSchemaAsync(
        DbConnection connection,
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        RequireTransactionConnection(connection, transaction);
        // SQL Server Sch-S locks used during statement execution are not enough:
        // they are released at statement completion. TABLOCK + HOLDLOCK retains
        // a TABLE S lock until commit/rollback, conflicting with DDL's Sch-M.
        // This may also block other sessions' DML. Strict mode is opt-in.
        static string Quote(string identifier) =>
            "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"SELECT TOP (1) 1 FROM {Quote(schema)}.{Quote(table)} WITH (TABLOCK, HOLDLOCK)";
        await command.ExecuteScalarAsync(cancellationToken);
    }

}
