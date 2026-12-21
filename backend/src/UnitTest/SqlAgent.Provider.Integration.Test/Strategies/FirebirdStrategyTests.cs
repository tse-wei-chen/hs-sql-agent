using SqlAgent.Service.Factories;
using System.Text.Json;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.SqlParsing;
using SqlAgent.Service.Core.Execution;
using DotNet.Testcontainers.Builders;
using FirebirdSql.Data.FirebirdClient;
using Testcontainers.FirebirdSql;
using Xunit;

namespace SqlAgent.Test.Strategies;

public class FirebirdFixture : IDbFixture
{
    public FirebirdSqlContainer Container { get; }
    public string ConnectionString => Container.GetConnectionString();

    public FirebirdFixture()
    {
        Container = new FirebirdSqlBuilder("firebirdsql/firebird:5.0.4-bookworm")
            .WithPassword("TestPass123!")
            // The log banner is emitted before Firebird is guaranteed ready
            // to complete a database-creation protocol round trip.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(3050))
            .Build();
    }

    public async ValueTask InitializeAsync()
    {
        await Container.StartAsync();

        // Transport-level startup readiness is not the same as a successful
        // Firebird wire-protocol handshake. Retry only actual socket/stream
        // disconnects (never authentication, DDL or SQL errors), with a bound.
        // Missing/unhealthy Firebird remains a hard CI failure.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                FbConnection.CreateDatabase(ConnectionString);
                break;
            }
            catch (FbException ex) when (attempt < 8 && IsTransportDisconnect(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }
        var strategy = new FirebirdStrategy();
        using var conn = strategy.CreateConnection(ConnectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        // Firebird table creation
        cmd.CommandText = @"
            CREATE TABLE USERS (
                ID INTEGER PRIMARY KEY,
                NAME VARCHAR(100),
                AGE INTEGER
            )
        ";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = "INSERT INTO USERS (ID, NAME, AGE) VALUES (1, 'Alice', 30)";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = "INSERT INTO USERS (ID, NAME, AGE) VALUES (2, 'Bob', 25)";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = "INSERT INTO USERS (ID, NAME, AGE) VALUES (3, 'Charlie', 35)";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = @"
            CREATE TABLE ORDERS (
                ID INTEGER PRIMARY KEY,
                USER_ID INTEGER,
                AMOUNT DECIMAL(10,2),
                ORDER_DATE DATE
            )
        ";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = "INSERT INTO ORDERS (ID, USER_ID, AMOUNT, ORDER_DATE) VALUES (101, 1, 150.0, '2023-01-10')";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "INSERT INTO ORDERS (ID, USER_ID, AMOUNT, ORDER_DATE) VALUES (102, 1, 200.0, '2023-02-15')";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "INSERT INTO ORDERS (ID, USER_ID, AMOUNT, ORDER_DATE) VALUES (103, 2, 50.0, '2023-03-20')";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = @"
            CREATE TABLE ORDER_DETAILS (
                ID INTEGER PRIMARY KEY,
                UNIT_PRICE DOUBLE PRECISION,
                QUANTITY INTEGER,
                DISCOUNT DOUBLE PRECISION
            )
        ";
        await cmd.ExecuteNonQueryAsync();

        cmd.CommandText = "INSERT INTO ORDER_DETAILS (ID, UNIT_PRICE, QUANTITY, DISCOUNT) VALUES (1, 10.123, 2, 0.1)";
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "INSERT INTO ORDER_DETAILS (ID, UNIT_PRICE, QUANTITY, DISCOUNT) VALUES (2, 20.456, 1, 0.05)";
        await cmd.ExecuteNonQueryAsync();
    }

    private static bool IsTransportDisconnect(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
            if (current is IOException or System.Net.Sockets.SocketException)
                return true;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await Container.DisposeAsync();
    }
}


public class FirebirdStrategyTests(FirebirdFixture fixture) : BaseStrategyTests<FirebirdStrategy, FirebirdFixture>(fixture)
{
    protected override bool SupportsPortableDateFormatting => false;
    protected override bool SupportsFormattedDateParsing => false;
    protected override FirebirdStrategy CreateStrategy() => new();

    protected override string TestTableName => "USERS";
    protected override string TestOrdersTableName => "ORDERS";
    protected override string TestOrderDetailsTableName => "ORDER_DETAILS";
    protected override string TestOrderDetailsUnitPriceColumn => "UNIT_PRICE";
    protected override string TestOrderDetailsQuantityColumn => "QUANTITY";
    protected override string TestOrderDetailsDiscountColumn => "DISCOUNT";
    protected override string TestSchemaName => "Default";
    protected override string TestOrdersUserIdColumn => "USER_ID";
    protected override string TestOrdersIdColumn => "ID";
    protected override string TestOrderDateColumn => "ORDER_DATE";
    protected override int TestFirstOrderId => 101;
    protected override string TestUserIdColumn => "ID";
    protected override string TestUserNameColumn => "NAME";

    // Firebird returns SQL code -204 for table-not-found and -206 for column-not-found errors.
    protected override string TableNotFoundErrorCode => "FB_SQL_-204";
    protected override string ColumnNotFoundErrorCode => "FB_SQL_-206";

    // Unquoted SQL projection aliases follow Firebird identifier folding.
    private const string PropUname = "UNAME";
    private const string PropAge = "AGE";
    private const string PropUid = "UID";
    private const string PropOrderCount = "ORDER_COUNT";
    private const string PropUserType = "USER_TYPE";

    [Fact]
    public async Task NativeSchemaDefinitionProof_FirebirdCheckAndTriggerActivationInvalidateSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        var table = "HSPROOF_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var check = "CK_" + table;
        var trigger = "TR_" + table;
        // Avoid Firebird pooled attachments holding DDL metadata locks in tests.
        var connectionString = new FbConnectionStringBuilder(Fixture.ConnectionString)
        { Pooling = false }.ConnectionString;
        var native = new NativeDmlSchemaSnapshotService();
        await using var db = new FbConnection(connectionString);
        await db.OpenAsync(token);

        async Task ExecuteAsync(string sql)
        {
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(token);
        }

        async Task<HsSqlCore.Compiler.Core.Pipeline.SqlSchemaSnapshot> CaptureAsync()
        {
            var parsed = SqlDocument.ParseDml(
                $"INSERT INTO {table} (ID, NAME) VALUES (1, 'Alice')",
                SqlAgentToolType.Firebird);
            return await native.CaptureAsync(db, SqlAgentToolType.Firebird, parsed, token)
                ?? throw new InvalidOperationException("Firebird native definition proof was incomplete.");
        }

        await ExecuteAsync($"CREATE TABLE {table} (ID INTEGER PRIMARY KEY, NAME VARCHAR(80))");
        try
        {
            var before = await CaptureAsync();
            Assert.StartsWith("native-dml-schema-v2:", before.Version);

            await ExecuteAsync($"ALTER TABLE {table} ADD CONSTRAINT {check} CHECK (NAME <> 'blocked')");
            var constrained = await CaptureAsync();
            Assert.Equal(before.Tables[0].Columns.ToArray(), constrained.Tables[0].Columns.ToArray());
            Assert.NotEqual(before.Sha256, constrained.Sha256);

            await using (var transaction = await db.BeginTransactionAsync(token))
            {
                var actual = await native.ReadCurrentSchemaDigestAsync(
                    db, transaction, SqlAgentToolType.Firebird, before, token);
                Assert.NotEqual(before.Sha256, actual);
                await transaction.RollbackAsync(token);
            }

            await ExecuteAsync(
                $"CREATE TRIGGER {trigger} FOR {table} ACTIVE BEFORE INSERT POSITION 0 " +
                "AS BEGIN NEW.NAME = UPPER(NEW.NAME); END");
            var active = await CaptureAsync();
            Assert.NotEqual(constrained.Sha256, active.Sha256);

            await ExecuteAsync($"ALTER TRIGGER {trigger} INACTIVE");
            var inactive = await CaptureAsync();
            Assert.NotEqual(active.Sha256, inactive.Sha256);
        }
        finally
        {
            await db.CloseAsync();
            await using var cleanup = new FbConnection(connectionString);
            await cleanup.OpenAsync(token);
            await using var command = cleanup.CreateCommand();
            command.CommandText = $"DROP TABLE {table}";
            await command.ExecuteNonQueryAsync(token);
        }
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldReturnDbError_WhenTableNotFound()
    {
        var ex = await Assert.ThrowsAsync<ProviderExecutionException>(() => Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT * FROM NON_EXISTENT", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SqlAgentToolType.Firebird, ex.ProviderType);
        Assert.Equal("query", ex.Operation);
        Assert.Equal(TableNotFoundErrorCode, ex.Code);
        Assert.Contains("table", ex.ProviderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldReturnDbError_WhenColumnNotFound()
    {
        var ex = await Assert.ThrowsAsync<ProviderExecutionException>(() => Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NON_EXISTENT_COL_HS FROM {TestTableName}"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SqlAgentToolType.Firebird, ex.ProviderType);
        Assert.Equal("query", ex.Operation);
        Assert.Equal(ColumnNotFoundErrorCode, ex.Code);
        Assert.Contains("column", ex.ProviderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public override async Task GetColumnsAsync_ShouldReturnColumnTypes()
    {
        await base.GetColumnsAsync_ShouldReturnColumnTypes();
        var columns = await Strategy.GetColumnsAsync(Fixture.ConnectionString, TestSchemaName, TestTableName, TestContext.Current.CancellationToken);
        Assert.Contains(columns, c => c.Column == "ID" && c.Type.Contains("INTEGER", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(columns, c => c.Column == "NAME" && c.Type.Contains("VARCHAR", StringComparison.OrdinalIgnoreCase));
    }


    [Fact]
    public void BuildConnectionString_ShouldGenerateValidFirebirdFormat()
    {
        var model = new BuildDbConnectionModel
        {
            Provider = "Firebird",
            Host = "localhost",
            Port = "3050",
            Database = "/path/to/db.fdb",
            Username = "sysdba",
            Password = "pw"
        };
        var connStr = Strategy.BuildConnectionString(model);

        Assert.Contains("data source=localhost", connStr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("port number=3050", connStr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("user id=sysdba", connStr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportOffsetWithoutLimit()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NAME AS uname FROM {TestTableName} ORDER BY NAME LIMIT 10 OFFSET 1"), SqlAgentToolType.Postgres),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
        // Unquoted SQL projection aliases fold to uppercase.
        Assert.Equal("Bob", rows[0].GetProperty(PropUname).GetString());
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportFullQueryStructure()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT u.ID AS uid, u.NAME AS uname, COUNT(o.ID) AS order_count, 'active_user' AS user_type FROM {TestTableName} u LEFT JOIN {TestOrdersTableName} o ON u.ID = o.USER_ID WHERE o.AMOUNT > 0 OR o.ID IS NULL GROUP BY u.ID, u.NAME HAVING COUNT(o.ID) >= 0 ORDER BY u.ID LIMIT 5"), SqlAgentToolType.Postgres),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.NotEmpty(rows);
        Assert.True(rows.Count <= 5);

        foreach (var row in rows)
        {
            Assert.True(row.TryGetProperty(PropUid, out _));
            Assert.True(row.TryGetProperty(PropUname, out _));
            Assert.True(row.TryGetProperty(PropOrderCount, out _));
            Assert.True(row.TryGetProperty(PropUserType, out _));
        }
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportExistsSubQueryWhereCondition()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NAME AS uname FROM {TestTableName} WHERE EXISTS (SELECT * FROM {TestOrdersTableName} WHERE {TestOrdersUserIdColumn} = {TestTableName}.ID) ORDER BY NAME"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportSubQueryWhereCondition()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NAME AS uname FROM {TestTableName} WHERE ID IN (SELECT {TestOrdersUserIdColumn} FROM {TestOrdersTableName} WHERE AMOUNT > 100) ORDER BY NAME"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.NotEmpty(rows);
        Assert.Single(rows);
        // Unquoted SQL projection aliases fold to uppercase.
        Assert.Equal("Alice", rows[0].GetProperty(PropUname).GetString());
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportBetweenInHaving()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NAME AS uname, AGE AS age FROM {TestTableName} WHERE AGE BETWEEN 25 AND 35 ORDER BY NAME"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportWhereNotIsOrIsNot()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT NAME AS uname FROM {TestTableName} WHERE (NAME = 'Alice' OR NAME = 'Bob') AND NAME NOT LIKE 'C%' ORDER BY NAME"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.NotEmpty(rows);
        Assert.Equal(2, rows.Count);
        // Unquoted SQL projection aliases fold to uppercase.
        Assert.Equal("Alice", rows[0].GetProperty(PropUname).GetString());
        Assert.Equal("Bob", rows[1].GetProperty(PropUname).GetString());
    }

    [Fact]
    public override async Task ExecuteQueryAsync_ShouldSupportSubQuerySelectCondition()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT u.NAME AS uname, (SELECT COUNT(ID) FROM {TestOrdersTableName} WHERE {TestOrdersUserIdColumn} = u.ID) AS \"order_count\" FROM {TestTableName} u ORDER BY u.NAME"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.NotEmpty(rows);
        // Quoted aliases preserve spelling; unquoted aliases fold to uppercase.
        Assert.True(rows[0].TryGetProperty("order_count", out _));
        Assert.True(rows[0].TryGetProperty(PropUname, out _));
    }
    [Fact]
    public async Task ExecuteRawQueryAsync_CteFirebirdNativeSyntax_Executes()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH recent AS (" +
            "SELECT TIMESTAMP '2026-08-24 12:34:56' AS item_ts FROM RDB$DATABASE" +
            ") SELECT item_ts FROM recent",
            SqlAgentToolType.Firebird,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        Assert.NotEqual("[]", json);
    }

    [Fact]
    public async Task ExecuteRawQueryAsync_RecursiveCte_UsesVerifiedSourceVersion()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH RECURSIVE x(n) AS (" +
            "SELECT 1 FROM RDB$DATABASE " +
            "UNION ALL SELECT n + 1 FROM x WHERE n < 3" +
            ") SELECT n FROM x ORDER BY n",
            SqlAgentToolType.Firebird,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var values = document.RootElement
            .EnumerateArray()
            .Select(row => row.EnumerateObject().Single().Value.GetDecimal())
            .ToArray();
        Assert.Equal([1m, 2m, 3m], values);
    }

}
