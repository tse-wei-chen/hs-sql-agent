using System.Data.Common;
using Dapper;
using Npgsql;
using HsSqlAgent.Provider.Abstractions;

namespace HsSqlAgent.Provider.PostgreSql;

public class PostgresProvider : SqlProviderBase, IProviderConnectionMetadataReader, IProviderConnectionDmlPlanningMetadataReader, IProviderTransactionDmlPlanningMetadataReader
{
    public override SqlAgentToolType DbType => SqlAgentToolType.Postgres;

    public override string BuildConnectionString(BuildDbConnectionModelBase model)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = model.Host,
            Port = string.IsNullOrEmpty(model.Port) ? 5432 : int.Parse(model.Port),
            Username = model.Username,
            Password = model.Password,
            Database = model.Database
        };
        if (RequiresVerifiedTls(model.ExtraSettings))
        {
            if (string.IsNullOrWhiteSpace(model.Host) || model.Host.Split(',').Any(host => host.TrimStart().StartsWith('/') || host.TrimStart().StartsWith('@')))
                throw new ArgumentException("VerifyFull requires a network host, not a Unix socket.");
            builder.SslMode = SslMode.VerifyFull;
#if NET10_0_OR_GREATER
            builder.GssEncryptionMode = GssEncryptionMode.Disable;
#endif
        }
        return builder.ConnectionString;
    }

    public override DbConnection CreateConnection(string? connectionString) => new NpgsqlConnection(connectionString);

    public override async Task<List<string>> GetSchemasAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = CreateConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return [.. await connection.QueryAsync<string>(new CommandDefinition("SELECT schema_name FROM information_schema.schemata;", cancellationToken: cancellationToken))];
        }
        catch (Exception ex)
        {
            throw new Exception($"Error getting schemas: {ex.Message}, please try again !!");
        }
    }

    public override async Task<List<string>> GetTablesAsync(string connectionString, string schemaName, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = CreateConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return [.. await connection.QueryAsync<string>(new CommandDefinition("SELECT table_name FROM information_schema.tables WHERE table_schema = @schemaName;", new { schemaName }, cancellationToken: cancellationToken))];
        }
        catch (Exception ex)
        {
            throw new Exception($"Error getting tables: {ex.Message}, please try again !!");
        }
    }

    public override async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        string connectionString,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
            SELECT table_schema, table_name
            FROM information_schema.tables
            WHERE lower(table_name) = lower(@tableName);";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.table_schema,
            (string)row.table_name))];
    }

    public async Task<IReadOnlyList<DatabaseTableMetadata>> FindTablesAsync(
        DbConnection connection,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string sql = @"
            SELECT table_schema, table_name
            FROM information_schema.tables
            WHERE lower(table_name) = lower(@tableName);";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(row => new DatabaseTableMetadata(
            (string)row.table_schema,
            (string)row.table_name))];
    }

    public override async Task<List<ColumnInfo>> GetColumnsAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            SELECT c.column_name, c.data_type,
                   (pk.ordinal_position IS NOT NULL) AS is_primary_key,
                   pk.ordinal_position AS primary_key_ordinal
            FROM information_schema.columns c
            LEFT JOIN (
                SELECT kcu.column_name, kcu.ordinal_position
                FROM information_schema.table_constraints tc
                JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name
                 AND tc.constraint_schema = kcu.constraint_schema
                 AND tc.table_schema = kcu.table_schema
                 AND tc.table_name = kcu.table_name
                WHERE tc.constraint_type = 'PRIMARY KEY'
                  AND tc.table_schema = @schemaName
                  AND tc.table_name = @tableName
            ) pk ON pk.column_name = c.column_name
            WHERE c.table_schema = @schemaName AND c.table_name = @tableName
            ORDER BY c.ordinal_position;";
        try
        {
            using var connection = CreateConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            var rows = await connection.QueryAsync(new CommandDefinition(sql, new { schemaName, tableName }, cancellationToken: cancellationToken));
            return [.. rows.Select(r => new ColumnInfo((string)r.column_name, (string)r.data_type, (bool)r.is_primary_key, r.primary_key_ordinal is null ? null : Convert.ToInt32(r.primary_key_ordinal)))];
        }
        catch (Exception ex)
        {
            throw new Exception($"Error getting columns: {ex.Message}, please try again !!");
        }
    }

    public async Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
        DbConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string sql = @"
            SELECT c.column_name, c.data_type,
                   (pk.ordinal_position IS NOT NULL) AS is_primary_key,
                   pk.ordinal_position AS primary_key_ordinal
            FROM information_schema.columns c
            LEFT JOIN (
                SELECT kcu.column_name, kcu.ordinal_position
                FROM information_schema.table_constraints tc
                JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name
                 AND tc.constraint_schema = kcu.constraint_schema
                 AND tc.table_schema = kcu.table_schema
                 AND tc.table_name = kcu.table_name
                WHERE tc.constraint_type = 'PRIMARY KEY'
                  AND tc.table_schema = @schemaName
                  AND tc.table_name = @tableName
            ) pk ON pk.column_name = c.column_name
            WHERE c.table_schema = @schemaName AND c.table_name = @tableName
            ORDER BY c.ordinal_position;";
        var rows = await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName },
            cancellationToken: cancellationToken));
        return [.. rows.Select(r => new DatabaseColumnMetadata(
            schemaName,
            tableName,
            (string)r.column_name,
            (string)r.data_type,
            (bool)r.is_primary_key,
            r.primary_key_ordinal is null ? null : Convert.ToInt32(r.primary_key_ordinal)))];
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
            throw new NotSupportedException("PostgreSQL DML planning does not expose SQL Server trigger assurance.");

        var schemaPredicate = schemaName is null
            ? string.Empty
            : " AND lower(t.table_schema) = lower(@schemaName)";

        if (!includeColumns)
        {
            var targetSql = $@"
                SELECT t.table_schema, t.table_name
                FROM information_schema.tables t
                WHERE lower(t.table_name) = lower(@tableName){schemaPredicate}
                ORDER BY t.table_schema, t.table_name;";
            var targets = await connection.QueryAsync(new CommandDefinition(
                targetSql,
                new { schemaName, tableName },
                transaction: transaction, cancellationToken: cancellationToken));
            return [.. targets.Select(row => new DatabaseDmlPlanningMetadata(
                (string)row.table_schema,
                (string)row.table_name,
                []))];
        }

        var sql = $@"
            SELECT t.table_schema, t.table_name,
                   c.column_name, c.data_type,
                   (pk.ordinal_position IS NOT NULL) AS is_primary_key,
                   pk.ordinal_position AS primary_key_ordinal
            FROM information_schema.tables t
            LEFT JOIN information_schema.columns c
              ON c.table_schema = t.table_schema
             AND c.table_name = t.table_name
            LEFT JOIN (
                SELECT tc.table_schema, tc.table_name, kcu.column_name, kcu.ordinal_position
                FROM information_schema.table_constraints tc
                JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name
                 AND tc.constraint_schema = kcu.constraint_schema
                 AND tc.table_schema = kcu.table_schema
                 AND tc.table_name = kcu.table_name
                WHERE tc.constraint_type = 'PRIMARY KEY'
            ) pk
              ON pk.table_schema = t.table_schema
             AND pk.table_name = t.table_name
             AND pk.column_name = c.column_name
            WHERE lower(t.table_name) = lower(@tableName){schemaPredicate}
            ORDER BY t.table_schema, t.table_name, c.ordinal_position;";
        var rows = (await connection.QueryAsync(new CommandDefinition(
            sql,
            new { schemaName, tableName },
            transaction: transaction, cancellationToken: cancellationToken))).ToArray();

        return [.. rows
            .GroupBy(row => ((string)row.table_schema, (string)row.table_name))
            .Select(group => new DatabaseDmlPlanningMetadata(
                group.Key.Item1,
                group.Key.Item2,
                [.. group
                    .Where(row => row.column_name is not null)
                    .Select(row => new DatabaseColumnMetadata(
                        group.Key.Item1,
                        group.Key.Item2,
                        (string)row.column_name,
                        (string)row.data_type,
                        (bool)row.is_primary_key,
                        row.primary_key_ordinal is null
                            ? null
                            : Convert.ToInt32(row.primary_key_ordinal))) ]))];
    }

    public override async Task<List<DatabaseUniqueKeyMetadata>> GetUniqueKeysAsync(string connectionString, string schemaName, string tableName, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            SELECT idx.relname AS index_name, i.indisprimary AS is_primary_key,
                   (i.indisvalid AND i.indisready AND i.indislive) AS is_enforced,
                   (i.indpred IS NOT NULL) AS is_partial,
                   key_part.ordinality AS key_ordinal, key_part.attnum AS attribute_number,
                   a.attname AS column_name
            FROM pg_class tbl
            JOIN pg_namespace ns ON ns.oid = tbl.relnamespace
            JOIN pg_index i ON i.indrelid = tbl.oid
            JOIN pg_class idx ON idx.oid = i.indexrelid
            JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS key_part(attnum, ordinality)
              ON key_part.ordinality <= i.indnkeyatts
            LEFT JOIN pg_attribute a ON a.attrelid = tbl.oid AND a.attnum = key_part.attnum
            WHERE ns.nspname = @schemaName AND tbl.relname = @tableName AND i.indisunique
            ORDER BY idx.relname, key_part.ordinality;";
        try
        {
            using var connection = CreateConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            var rows = (await connection.QueryAsync(new CommandDefinition(sql, new { schemaName, tableName }, cancellationToken: cancellationToken))).ToArray();
            return [.. rows.GroupBy(row => (string)row.index_name, StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                var ordered = group.OrderBy(row => Convert.ToInt32(row.key_ordinal)).ToArray();
                var columns = ordered.Where(row => row.column_name is not null).Select(row => (string)row.column_name).ToArray();
                var first = ordered[0];
                return new DatabaseUniqueKeyMetadata(schemaName, tableName, group.Key, (bool)first.is_primary_key, columns,
                    IsPartial: (bool)first.is_partial,
                    HasExpressions: ordered.Any(row => Convert.ToInt32(row.attribute_number) == 0 || row.column_name is null),
                    IsEnforced: (bool)first.is_enforced);
            })];
        }
        catch (Exception ex)
        {
            throw new Exception($"Error getting unique keys: {ex.Message}, please try again !!");
        }
    }

    public static async Task PinInsertSelectAsync(
        DbConnection connection, DbTransaction transaction, string source, string target,
        CancellationToken token)
    {
        RequireTransactionConnection(connection, transaction);
        static string QuoteQualified(string physical)
        {
            var parts = physical.Split('.');
            if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("Unproven PostgreSQL physical table.");
            return string.Join(".", parts.Select(part =>
                "\"" + part.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
        }
        await using var lockSource = connection.CreateCommand();
        lockSource.Transaction = transaction;
        lockSource.CommandText =
            $"LOCK TABLE ONLY {QuoteQualified(source)} IN SHARE ROW EXCLUSIVE MODE NOWAIT";
        await lockSource.ExecuteNonQueryAsync(token);

        // One physical table is one lock, not two round trips or two proof
        // identities. The source lock already excludes DDL on that table.
        if (string.Equals(source, target, StringComparison.Ordinal))
            return;

        await using var lockTarget = connection.CreateCommand();
        lockTarget.Transaction = transaction;
        lockTarget.CommandText =
            $"LOCK TABLE ONLY {QuoteQualified(target)} IN ACCESS SHARE MODE NOWAIT";
        await lockTarget.ExecuteNonQueryAsync(token);
    }

    public static async Task PinSchemaAsync(
        DbConnection connection,
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        RequireTransactionConnection(connection, transaction);
        // Each identifier is a *single catalog-returned name*, never SQL text.
        // Dot/empty names are already rejected by BuildSnapshot and the caller.
        static string Quote(string identifier) =>
            "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"LOCK TABLE {Quote(schema)}.{Quote(table)} IN ACCESS SHARE MODE";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

}
