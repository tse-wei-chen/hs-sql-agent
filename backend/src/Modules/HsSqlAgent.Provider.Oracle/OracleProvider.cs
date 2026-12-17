using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Oracle.ManagedDataAccess.Client;
using HsSqlAgent.Provider.Abstractions;

namespace HsSqlAgent.Provider.Oracle;

public class OracleProvider : SqlProviderBase, IProviderConnectionMetadataReader, IProviderConnectionDmlPlanningMetadataReader, IProviderTransactionDmlPlanningMetadataReader
{
    public override SqlAgentToolType DbType => SqlAgentToolType.Oracle;

    public override string BuildConnectionString(BuildDbConnectionModelBase model)
    {
        var tcps = RequiresNativeTransport(model.ExtraSettings, "OracleTls", "Tcps");
        var builder = new OracleConnectionStringBuilder
        {
            DataSource = tcps ? BuildTcpsDataSource(model) :
                $"{model.Host}:{(string.IsNullOrEmpty(model.Port) ? "1521" : model.Port)}/{model.Database}",
            UserID = model.Username,
            Password = model.Password
        };
        return builder.ConnectionString;
    }

    private static string BuildTcpsDataSource(BuildDbConnectionModelBase model)
    {
        // Never concatenate arbitrary Oracle Net syntax into a secure descriptor.
        // This structured profile accepts DNS/IPv4 hosts and simple service names.
        const string atom = @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z";
        if (string.IsNullOrEmpty(model.Host) || !Regex.IsMatch(model.Host, atom) ||
            string.IsNullOrEmpty(model.Database) || !Regex.IsMatch(model.Database, atom) ||
            !int.TryParse(string.IsNullOrEmpty(model.Port) ? "2484" : model.Port,
                NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            throw new ArgumentException("TCPS requires a simple host and service name and a valid port.");

        return $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST={model.Host})(PORT={port.ToString(CultureInfo.InvariantCulture)}))" +
               $"(CONNECT_DATA=(SERVICE_NAME={model.Database}))(SECURITY=(SSL_SERVER_DN_MATCH=YES)))";
    }

    public override DbConnection CreateConnection(string? connectionString) => new OracleConnection(connectionString);

    public override async Task<List<string>> GetSchemasAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return [.. await connection.QueryAsync<string>("SELECT USERNAME FROM ALL_USERS ORDER BY USERNAME")];
    }

    public override async Task<List<string>> GetTablesAsync(string connectionString, string schemaName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = "SELECT TABLE_NAME FROM ALL_TABLES WHERE OWNER = :schemaName ORDER BY TABLE_NAME";
        return [.. await connection.QueryAsync<string>(sql, new { schemaName = schemaName.ToUpperInvariant() })];
    }

    public override async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        string connectionString,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT OWNER, TABLE_NAME
            FROM ALL_TABLES
            WHERE UPPER(TABLE_NAME) = UPPER(:tableName)
            ORDER BY OWNER, TABLE_NAME";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.OWNER,
            (string)row.TABLE_NAME))];
    }

    public async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        DbConnection connection,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string sql = @"
            SELECT OWNER, TABLE_NAME
            FROM ALL_TABLES
            WHERE UPPER(TABLE_NAME) = UPPER(:tableName)
            ORDER BY OWNER, TABLE_NAME";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.OWNER,
            (string)row.TABLE_NAME))];
    }

    public override async Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT c.COLUMN_NAME, c.DATA_TYPE,
                   CASE WHEN pk.POSITION IS NULL THEN 0 ELSE 1 END AS IS_PRIMARY_KEY,
                   pk.POSITION AS PRIMARY_KEY_ORDINAL
            FROM ALL_TAB_COLUMNS c
            LEFT JOIN (
                SELECT acc.OWNER, acc.TABLE_NAME, acc.COLUMN_NAME, acc.POSITION
                FROM ALL_CONSTRAINTS ac
                JOIN ALL_CONS_COLUMNS acc
                  ON acc.OWNER = ac.OWNER
                 AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME
                 AND acc.TABLE_NAME = ac.TABLE_NAME
                WHERE ac.CONSTRAINT_TYPE = 'P'
            ) pk ON pk.OWNER = c.OWNER AND pk.TABLE_NAME = c.TABLE_NAME AND pk.COLUMN_NAME = c.COLUMN_NAME
            WHERE c.OWNER = :schemaName AND c.TABLE_NAME = :tableName
            ORDER BY c.COLUMN_ID";
        var rows = await connection.QueryAsync(sql, new { schemaName = schemaName.ToUpperInvariant(), tableName = tableName.ToUpperInvariant() });
        return [.. rows.Select(r => new ColumnInfo((string)r.COLUMN_NAME, (string)r.DATA_TYPE,
            Convert.ToInt32(r.IS_PRIMARY_KEY) != 0,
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
                   CASE WHEN pk.POSITION IS NULL THEN 0 ELSE 1 END AS IS_PRIMARY_KEY,
                   pk.POSITION AS PRIMARY_KEY_ORDINAL
            FROM ALL_TAB_COLUMNS c
            LEFT JOIN (
                SELECT acc.OWNER, acc.TABLE_NAME, acc.COLUMN_NAME, acc.POSITION
                FROM ALL_CONSTRAINTS ac
                JOIN ALL_CONS_COLUMNS acc
                  ON acc.OWNER = ac.OWNER
                 AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME
                 AND acc.TABLE_NAME = ac.TABLE_NAME
                WHERE ac.CONSTRAINT_TYPE = 'P'
            ) pk ON pk.OWNER = c.OWNER AND pk.TABLE_NAME = c.TABLE_NAME AND pk.COLUMN_NAME = c.COLUMN_NAME
            WHERE c.OWNER = :schemaName AND c.TABLE_NAME = :tableName
            ORDER BY c.COLUMN_ID";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName = schemaName.ToUpperInvariant(), tableName = tableName.ToUpperInvariant() },
            cancellationToken: cancellationToken));
        return [.. rows.Select(r => new DatabaseColumnMetadata(
            schemaName,
            tableName,
            (string)r.COLUMN_NAME,
            (string)r.DATA_TYPE,
            Convert.ToInt32(r.IS_PRIMARY_KEY) != 0,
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
        if (triggerOperation.HasValue)
            throw new NotSupportedException("Oracle DML planning does not expose SQL Server trigger assurance.");

        var schemaPredicate = schemaName is null
            ? string.Empty
            : " AND UPPER(t.OWNER) = UPPER(:schemaName)";

        if (!includeColumns)
        {
            var targetSql = $@"
                SELECT t.OWNER, t.TABLE_NAME
                FROM ALL_TABLES t
                WHERE UPPER(t.TABLE_NAME) = UPPER(:tableName){schemaPredicate}
                ORDER BY t.OWNER, t.TABLE_NAME";
            var targets = await connection.QueryAsync(new CommandDefinition(
                targetSql,
                new { schemaName, tableName },
                transaction: transaction, cancellationToken: cancellationToken));
            return [.. targets.Select(row => new DatabaseDmlPlanningMetadata(
                (string)row.OWNER,
                (string)row.TABLE_NAME,
                []))];
        }

        var sql = $@"
            SELECT t.OWNER, t.TABLE_NAME,
                   c.COLUMN_NAME, c.DATA_TYPE,
                   CASE WHEN pk.POSITION IS NULL THEN 0 ELSE 1 END AS IS_PRIMARY_KEY,
                   pk.POSITION AS PRIMARY_KEY_ORDINAL
            FROM ALL_TABLES t
            LEFT JOIN ALL_TAB_COLUMNS c
              ON c.OWNER = t.OWNER
             AND c.TABLE_NAME = t.TABLE_NAME
            LEFT JOIN (
                SELECT acc.OWNER, acc.TABLE_NAME, acc.COLUMN_NAME, acc.POSITION
                FROM ALL_CONSTRAINTS ac
                JOIN ALL_CONS_COLUMNS acc
                  ON acc.OWNER = ac.OWNER
                 AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME
                 AND acc.TABLE_NAME = ac.TABLE_NAME
                WHERE ac.CONSTRAINT_TYPE = 'P'
            ) pk
              ON pk.OWNER = t.OWNER
             AND pk.TABLE_NAME = t.TABLE_NAME
             AND pk.COLUMN_NAME = c.COLUMN_NAME
            WHERE UPPER(t.TABLE_NAME) = UPPER(:tableName){schemaPredicate}
            ORDER BY t.OWNER, t.TABLE_NAME, c.COLUMN_ID";
        var rows = (await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName },
            transaction: transaction, cancellationToken: cancellationToken))).ToArray();

        return [.. rows
            .GroupBy(row => ((string)row.OWNER, (string)row.TABLE_NAME))
            .Select(group => new DatabaseDmlPlanningMetadata(
                group.Key.Item1,
                group.Key.Item2,
                [.. group
                    .Where(row => row.COLUMN_NAME is not null)
                    .Select(row => new DatabaseColumnMetadata(
                        group.Key.Item1,
                        group.Key.Item2,
                        (string)row.COLUMN_NAME,
                        (string)row.DATA_TYPE,
                        Convert.ToInt32(row.IS_PRIMARY_KEY) != 0,
                        row.PRIMARY_KEY_ORDINAL is null
                            ? null
                            : Convert.ToInt32(row.PRIMARY_KEY_ORDINAL))) ]))];
    }

    public override async Task<List<DatabaseUniqueKeyMetadata>> GetUniqueKeysAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT ac.CONSTRAINT_NAME AS KEY_NAME,
                   CASE WHEN ac.CONSTRAINT_TYPE = 'P' THEN 1 ELSE 0 END AS IS_PRIMARY_KEY,
                   CASE WHEN ac.STATUS = 'ENABLED' AND ac.VALIDATED = 'VALIDATED' THEN 1 ELSE 0 END AS IS_ENFORCED,
                   0 AS HAS_EXPRESSIONS, acc.POSITION AS KEY_ORDINAL, acc.COLUMN_NAME AS COLUMN_NAME
            FROM ALL_CONSTRAINTS ac
            JOIN ALL_CONS_COLUMNS acc
              ON acc.OWNER = ac.OWNER AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME AND acc.TABLE_NAME = ac.TABLE_NAME
            WHERE ac.OWNER = :schemaName AND ac.TABLE_NAME = :tableName AND ac.CONSTRAINT_TYPE IN ('P', 'U')
            UNION ALL
            SELECT i.INDEX_NAME AS KEY_NAME, 0 AS IS_PRIMARY_KEY,
                   CASE WHEN i.STATUS = 'VALID' THEN 1 ELSE 0 END AS IS_ENFORCED,
                   CASE WHEN i.INDEX_TYPE LIKE 'FUNCTION-BASED%' THEN 1 ELSE 0 END AS HAS_EXPRESSIONS,
                   ic.COLUMN_POSITION AS KEY_ORDINAL, ic.COLUMN_NAME AS COLUMN_NAME
            FROM ALL_INDEXES i
            JOIN ALL_IND_COLUMNS ic
              ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
             AND ic.TABLE_OWNER = i.TABLE_OWNER AND ic.TABLE_NAME = i.TABLE_NAME
            WHERE i.TABLE_OWNER = :schemaName AND i.TABLE_NAME = :tableName AND i.UNIQUENESS = 'UNIQUE'
              AND NOT EXISTS (
                  SELECT 1 FROM ALL_CONSTRAINTS ac
                  WHERE ac.OWNER = i.TABLE_OWNER AND ac.TABLE_NAME = i.TABLE_NAME
                    AND ac.INDEX_NAME = i.INDEX_NAME AND ac.CONSTRAINT_TYPE IN ('P', 'U'))
            ORDER BY KEY_NAME, KEY_ORDINAL";
        var rows = (await connection.QueryAsync(new CommandDefinition(sql,
            new { schemaName = schemaName.ToUpperInvariant(), tableName = tableName.ToUpperInvariant() },
            cancellationToken: cancellationToken))).ToArray();
        return [.. rows.GroupBy(row => ((string)row.KEY_NAME, Convert.ToInt32(row.IS_PRIMARY_KEY) != 0)).Select(group =>
        {
            var ordered = group.OrderBy(row => Convert.ToInt32(row.KEY_ORDINAL)).ToArray();
            var first = ordered[0];
            return new DatabaseUniqueKeyMetadata(schemaName, tableName, group.Key.Item1, group.Key.Item2,
                ordered.Where(row => row.COLUMN_NAME is not null).Select(row => (string)row.COLUMN_NAME).ToArray(),
                HasExpressions: ordered.Any(row => Convert.ToInt32(row.HAS_EXPRESSIONS) != 0 || row.COLUMN_NAME is null),
                IsEnforced: Convert.ToInt32(first.IS_ENFORCED) != 0);
        })];
    }

    public static async Task PinSchemaAsync(
        DbConnection connection,
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        RequireTransactionConnection(connection, transaction);
        // Oracle dictionary SELECTs do not protect against concurrent ALTER
        // or DROP: obtain a transaction-held TM row-share table lock first.
        // ROW SHARE permits concurrent ordinary DML but conflicts with
        // exclusive DDL locks. NOWAIT turns contested DDL into fail-closed
        // revalidation rather than an unbounded worker wait.
        // Quote each *catalog-attested* identifier independently.
        static string Quote(string identifier) =>
            "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"LOCK TABLE {Quote(schema)}.{Quote(table)} IN ROW SHARE MODE NOWAIT";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

}
