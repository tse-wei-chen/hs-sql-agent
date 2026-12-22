using SqlAgent.Service.Factories;
using System.Text.Json;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.SqlParsing;
using SqlAgent.Service.Core.Execution;
using Testcontainers.PostgreSql;
using Xunit;

namespace SqlAgent.Test.Strategies;

public class PostgresFixture : IDbFixture
{
    public PostgreSqlContainer Container { get; }
    public string ConnectionString => Container.GetConnectionString();

    public PostgresFixture()
    {
        Container = new PostgreSqlBuilder("postgres:15-alpine")
            .WithDatabase("test_db")
            .WithUsername("test_user")
            .WithPassword("TestPass123!")
            .WithCommand("-c", "fsync=off", "-c", "full_page_writes=off")
            .Build();
    }

    public async ValueTask InitializeAsync()
    {
        await Container.StartAsync();

        var strategy = new PostgresStrategy();

        using var conn = strategy.CreateConnection(ConnectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE SCHEMA IF NOT EXISTS custom_schema;

            CREATE TABLE IF NOT EXISTS public.users (
                id SERIAL PRIMARY KEY,
                name VARCHAR(100),
                age INTEGER,
                active BOOLEAN,
                created_date TIMESTAMP
            );
            INSERT INTO public.users (name, age, active, created_date) VALUES
            ('Alice', 30, true, '2023-01-01 10:00:00'),
            ('Bob', 25, true, '2023-02-01 10:00:00'),
            ('Charlie', 35, false, '2023-03-01 10:00:00');

            CREATE TABLE IF NOT EXISTS public.orders (
                id SERIAL PRIMARY KEY,
                user_id INTEGER,
                amount DECIMAL(10, 2),
                order_date DATE
            );
            INSERT INTO public.orders (user_id, amount, order_date) VALUES
            (1, 150.0, '2023-01-10'),
            (1, 200.0, '2023-02-15'),
            (2, 50.0, '2023-03-20');

            CREATE TABLE IF NOT EXISTS public.order_details (
                id SERIAL PRIMARY KEY,
                unit_price DOUBLE PRECISION,
                quantity INTEGER,
                discount DOUBLE PRECISION
            );
            INSERT INTO public.order_details (unit_price, quantity, discount) VALUES
            (10.123, 2, 0.1),
            (20.456, 1, 0.05);
        ";
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await Container.DisposeAsync();
}


public class PostgresStrategyTests(PostgresFixture fixture) : BaseStrategyTests<PostgresStrategy, PostgresFixture>(fixture)
{
    protected override PostgresStrategy CreateStrategy() => new();

    protected override string TestTableName => "users";
    protected override string TestOrdersTableName => "orders";
    protected override string TestSchemaName => "public";

    protected override string TableNotFoundErrorCode => "42P01";
    protected override string ColumnNotFoundErrorCode => "42703";

    [Fact]
    public override async Task GetSchemasAsync_ShouldReturnAvailableSchemas()
    {
        var schemas = await Strategy.GetSchemasAsync(Fixture.ConnectionString, TestContext.Current.CancellationToken);
        Assert.Contains("public", schemas);
        Assert.Contains("custom_schema", schemas);
    }

    [Fact]
    public override async Task GetColumnsAsync_ShouldReturnColumnTypes()
    {
        await base.GetColumnsAsync_ShouldReturnColumnTypes();
        var columns = await Strategy.GetColumnsAsync(Fixture.ConnectionString, TestSchemaName, TestTableName, TestContext.Current.CancellationToken);
        Assert.Equal("integer", columns.First(c => c.Column == "id").Type, ignoreCase: true);
        Assert.Equal("boolean", columns.First(c => c.Column == "active").Type, ignoreCase: true);
    }


    [Fact]
    public void BuildConnectionString_ShouldGenerateValidPostgresFormat()
    {
        var model = new BuildDbConnectionModel
        {
            Provider = "Postgres",
            Host = "localhost",
            Port = "5432",
            Database = "mydb",
            Username = "user",
            Password = "pw"
        };
        var connStr = Strategy.BuildConnectionString(model);

        Assert.Contains("Host=localhost", connStr);
        Assert.Contains("Port=5432", connStr);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldReturnDbError_WhenValueFormatIsInvalid()
    {
        var ex = await Assert.ThrowsAsync<ProviderExecutionException>(() => Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT * FROM {TestTableName} WHERE created_date = 'this-is-not-a-date'"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(SqlAgentToolType.Postgres, ex.ProviderType);
        Assert.Equal("query", ex.Operation);
        Assert.True(ex.Code is "22P02" or "42883", $"Result was: {ex.Message}");
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldReturnDbError_WhenOperatorOrTypeMismatch()
    {
        var ex = await Assert.ThrowsAsync<ProviderExecutionException>(() => Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT name - 1 FROM {TestTableName}"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(SqlAgentToolType.Postgres, ex.ProviderType);
        Assert.Equal("query", ex.Operation);
        Assert.Equal("42883", ex.Code);
        Assert.Contains("operator", ex.ProviderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldReturnDbError_WhenColumnIsAmbiguous()
    {
        var ex = await Assert.ThrowsAsync<ProviderExecutionException>(() => Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT id FROM {TestTableName} JOIN orders ON users.id = orders.user_id"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SqlAgentToolType.Postgres, ex.ProviderType);
        Assert.Equal("query", ex.Operation);
        Assert.Equal("42702", ex.Code);
        Assert.Contains("ambiguous", ex.ProviderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportParameterizedArithmeticConstants()
    {
        using var constantJson = JsonDocument.Parse("1");

        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT {constantJson.RootElement.GetDecimal()} - age AS delta FROM {TestTableName} WHERE name = 'Alice'"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(-29, rows[0].GetProperty("delta").GetInt32());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportNestedRoundFunctionWithConstantPrecision()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT ROUND(AVG(amount), 2) AS avg_amount FROM orders", SqlAgentToolType.MySQL),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(133.33m, rows[0].GetProperty("avg_amount").GetDecimal());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportSelectWindowFunction()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT user_id, order_date, LAG(order_date) OVER (PARTITION BY user_id ORDER BY order_date) AS previous_order_date FROM orders WHERE user_id = 1 ORDER BY order_date", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("previous_order_date").ValueKind);
        Assert.Contains("2023-01-10", rows[1].GetProperty("previous_order_date").ToString());
    }

    [Fact]
    public async Task ExecuteQueryAsync_PostgresStringAggBackslashQuoteSeparator_ExecutesAsBoundText()
    {
        const string separator = "\\'雪";
        var json = await Strategy.ExecuteRawQueryAsync(
            "SELECT STRING_AGG(name, '\\''雪') AS names FROM users",
            SqlAgentToolType.Postgres,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(json);
        var names = document.RootElement[0]
            .EnumerateObject()
            .Single()
            .Value
            .GetString();
        Assert.NotNull(names);
        Assert.Equal(
            new[] { "Alice", "Bob", "Charlie" },
            names.Split(separator, StringSplitOptions.None)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task ExecuteQueryAsync_PostgresIntervalLiteral_ExecutesAsBoundInterval()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "SELECT CURRENT_TIMESTAMP - INTERVAL '1 day' AS shifted FROM orders LIMIT 1",
            SqlAgentToolType.Postgres,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(json);
        Assert.Single(document.RootElement.EnumerateArray());
        var shifted = document.RootElement[0].GetProperty("shifted");
        Assert.NotEqual(JsonValueKind.Null, shifted.ValueKind);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldTranslatePortableDateFormat()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT DATE_FORMAT(order_date, '%Y-%m') AS order_month, COUNT(id) AS total_orders FROM orders GROUP BY DATE_FORMAT(order_date, '%Y-%m') ORDER BY order_month", SqlAgentToolType.MySQL),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(3, rows.Count);
        Assert.Equal("2023-01", rows[0].GetProperty("order_month").GetString());
        Assert.Equal(1, rows[0].GetProperty("total_orders").GetInt64());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldTranslatePortableDateDiff()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT id, DATEDIFF('2023-02-15', order_date) AS days_until FROM orders WHERE id = 1", SqlAgentToolType.MySQL),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(36, rows[0].GetProperty("days_until").GetInt32());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportExpressionHavingWithAggregateArithmetic()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT user_id, SUM(amount) AS total_amount FROM orders GROUP BY user_id HAVING SUM(amount) - 100 > 0 ORDER BY user_id", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(1, rows[0].GetProperty("user_id").GetInt32());
        Assert.Equal(350m, rows[0].GetProperty("total_amount").GetDecimal());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldTranslateDialectSpecificDateFormat()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT FORMAT(order_date, 'yyyy-MM') AS order_month, COUNT(id) AS total_orders FROM orders GROUP BY FORMAT(order_date, 'yyyy-MM') ORDER BY order_month", SqlAgentToolType.MsSqlServer),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(3, rows.Count);
        Assert.Equal("2023-01", rows[0].GetProperty("order_month").GetString());
    }
    [Fact]
    public async Task ExecuteRawQueryAsync_CtePostgresNativeSyntax_Executes()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH recent AS (" +
            "SELECT id::bigint AS item_id FROM users WHERE name ILIKE 'a%'" +
            ") SELECT item_id FROM recent",
            SqlAgentToolType.Postgres,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        Assert.NotEqual("[]", json);
    }

    [Fact]
    public async Task ExecuteRawQueryAsync_NestedInnerCte_Executes()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH outer_cte AS (" +
            "WITH inner_cte AS (SELECT id AS item_id FROM users) " +
            "SELECT item_id FROM inner_cte" +
            ") SELECT item_id FROM outer_cte",
            SqlAgentToolType.Postgres,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        Assert.NotEqual("[]", json);
    }

}
