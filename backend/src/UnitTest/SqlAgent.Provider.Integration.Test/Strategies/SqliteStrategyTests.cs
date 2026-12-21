using SqlAgent.Service.Factories;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SqlAgent.Test.Strategies;

public class SqliteFixture : IDbFixture
{
    private SqliteConnection? _masterConnection;
    public string ConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var dbName = Guid.NewGuid().ToString();
        ConnectionString = $"Data Source={dbName};Mode=Memory;Cache=Shared";

        _masterConnection = new SqliteConnection(ConnectionString);
        await _masterConnection.OpenAsync();

        await _masterConnection.ExecuteAsync("CREATE TABLE Users (Id INTEGER PRIMARY KEY, Name TEXT, Age INTEGER, Active BOOLEAN, CreatedDate TEXT);");
        await _masterConnection.ExecuteAsync("INSERT INTO Users (Id, Name, Age, Active, CreatedDate) VALUES " +
                                  "(1, 'Alice', 30, 1, '2023-01-01'), " +
                                  "(2, 'Bob', 25, 1, '2023-02-01'), " +
                                  "(3, 'Charlie', 35, 0, '2023-03-01');");

        await _masterConnection.ExecuteAsync("CREATE TABLE Orders (Id INTEGER PRIMARY KEY, UserId INTEGER, Amount DECIMAL, OrderDate TEXT);");
        await _masterConnection.ExecuteAsync("INSERT INTO Orders (Id, UserId, Amount, OrderDate) VALUES " +
                                  "(101, 1, 150.0, '2023-01-10'), " +
                                  "(102, 1, 200.0, '2023-02-15'), " +
                                  "(103, 2, 50.0, '2023-03-20');");

        await _masterConnection.ExecuteAsync("CREATE TABLE OrderDetails (Id INTEGER PRIMARY KEY, UnitPrice REAL, Quantity INTEGER, Discount REAL);");
        await _masterConnection.ExecuteAsync("INSERT INTO OrderDetails (Id, UnitPrice, Quantity, Discount) VALUES " +
                                  "(1, 10.123, 2, 0.1), " +
                                  "(2, 20.456, 1, 0.05);");
    }

    public async ValueTask DisposeAsync()
    {
        _masterConnection?.Close();
        _masterConnection?.Dispose();
        await ValueTask.CompletedTask;
    }
}


public class SqliteStrategyTests(SqliteFixture fixture) : BaseStrategyTests<SqliteStrategy, SqliteFixture>(fixture)
{
    protected override bool SupportsFormattedDateParsing => false;
    protected override SqliteStrategy CreateStrategy() => new();

    protected override string TestTableName => "Users";
    protected override string TestOrdersTableName => "Orders";
    protected override string TestOrderDetailsTableName => "OrderDetails";
    protected override string TestOrderDetailsUnitPriceColumn => "UnitPrice";
    protected override string TestOrderDetailsQuantityColumn => "Quantity";
    protected override string TestOrderDetailsDiscountColumn => "Discount";
    protected override string TestSchemaName => "";
    protected override string TestOrdersUserIdColumn => "UserId";
    protected override string TestOrdersIdColumn => "Id";
    protected override string TestOrderDateColumn => "OrderDate";
    protected override int TestFirstOrderId => 101;

    protected override string TableNotFoundErrorCode => "SQLITE_1";
    protected override string ColumnNotFoundErrorCode => "SQLITE_1";

    [Fact]
    public async Task ExecuteQueryAsync_ShouldEnforcePolicyRowLimit()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT * FROM {TestTableName}"), Strategy.DbType),
            Fixture.ConnectionString,
            new SqlExecutionPlanPolicy(1),
            TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Single(rows);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldPreserveRequestedLimitBelowPolicyMaximum()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT * FROM {TestTableName} LIMIT 1"), SqlAgentToolType.Postgres),
            Fixture.ConnectionString,
            new SqlExecutionPlanPolicy(1000),
            TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Single(rows);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldUsePolicyMaximumWhenRequestedLimitIsHigher()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT * FROM {TestTableName} LIMIT 1000"), Strategy.DbType),
            Fixture.ConnectionString,
            new SqlExecutionPlanPolicy(2),
            TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldPreserveParsedModuloComparisonAndBooleanOperators()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "SELECT Age % 10 AS remainder, Age >= 30 AS is_senior, " +
            "Age >= 30 AND Active = TRUE AS matches FROM Users ORDER BY Id LIMIT 1",
            SqlAgentToolType.Sqlite,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        var row = Assert.Single(rows!);
        Assert.Equal(0, row.GetProperty("remainder").GetInt32());
        Assert.Equal(1, row.GetProperty("is_senior").GetInt32());
        Assert.Equal(1, row.GetProperty("matches").GetInt32());
    }

    [Fact]
    public override async Task GetSchemasAsync_ShouldReturnAvailableSchemas()
    {
        var schemas = await Strategy.GetSchemasAsync(Fixture.ConnectionString, TestContext.Current.CancellationToken);
        Assert.Single(schemas);
        Assert.Equal(["main"], schemas);
    }

    [Fact]
    public override async Task GetColumnsAsync_ShouldReturnColumnTypes()
    {
        await base.GetColumnsAsync_ShouldReturnColumnTypes();
        var columns = await Strategy.GetColumnsAsync(Fixture.ConnectionString, TestSchemaName, TestTableName, TestContext.Current.CancellationToken);
        Assert.Equal("INTEGER", columns.First(c => c.Column == "Id").Type, ignoreCase: true);
        Assert.Equal("TEXT", columns.First(c => c.Column == "Name").Type, ignoreCase: true);
    }


    [Fact]
    public void BuildConnectionString_ShouldGenerateValidSqliteFormat()
    {
        var model = new BuildDbConnectionModel { Provider = "Sqlite", Database = "TestDB.sqlite", Password = "mypassword" };
        var connStr = Strategy.BuildConnectionString(model);

        Assert.Contains("Data Source=TestDB.sqlite", connStr);
        Assert.Contains("Password=mypassword", connStr);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldWrapInSubquery_WhenCombiningAndLimitIsSet()
    {

        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT Name FROM Users UNION SELECT Amount FROM Orders ORDER BY Name DESC LIMIT 2", Strategy.DbType), Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var res = JsonSerializer.Deserialize<List<JsonElement>>(json);
        Assert.NotNull(res);
        Assert.Equal(2, res.Count);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportParameterizedArithmeticConstants()
    {
        using var constantJson = JsonDocument.Parse("1");

        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT {constantJson.RootElement.GetDecimal()} - Age AS Delta FROM {TestTableName} WHERE Name = 'Alice'"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(-29, rows[0].GetProperty("Delta").GetInt32());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportFunctionExpressionsInGrouping()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery(FormattableString.Invariant($"SELECT SUBSTR(CreatedDate, 1, 4) AS YearPart, COUNT(Id) AS UserCount FROM {TestTableName} WHERE Name IN ('Alice','Bob','Charlie') GROUP BY SUBSTR(CreatedDate, 1, 4) ORDER BY SUBSTR(CreatedDate, 1, 4)"), Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal("2023", rows[0].GetProperty("YearPart").GetString());
        Assert.Equal(3, rows[0].GetProperty("UserCount").GetInt32());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportNestedRoundWithNumericConstantArgument()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT ROUND(AVG(Amount), 2) AS RoundedAverage FROM orders", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(133.33m, rows[0].GetProperty("RoundedAverage").GetDecimal());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportAggregatedNestedArithmeticExpression()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT UserId AS UserId, SUM(Orders.Amount * 1 * (1 - 0.1)) AS Revenue FROM orders GROUP BY UserId ORDER BY UserId", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0].GetProperty("UserId").GetInt32());
        Assert.Equal(315m, rows[0].GetProperty("Revenue").GetDecimal());
        Assert.Equal(2, rows[1].GetProperty("UserId").GetInt32());
        Assert.Equal(45m, rows[1].GetProperty("Revenue").GetDecimal());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportTopLevelAndJoinAliases()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT u.Name AS CustomerName, SUM(o.Amount) AS TotalAmount FROM Orders o JOIN Users u ON o.UserId = u.Id GROUP BY u.Name ORDER BY TotalAmount DESC", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal("Alice", rows[0].GetProperty("CustomerName").GetString());
        Assert.Equal(350m, rows[0].GetProperty("TotalAmount").GetDecimal());
        Assert.Equal("Bob", rows[1].GetProperty("CustomerName").GetString());
        Assert.Equal(50m, rows[1].GetProperty("TotalAmount").GetDecimal());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportCrossJoinWithoutOnConditions()
    {
        var qd = SqlDocument.ParseQuery("WITH SystemMax AS (SELECT MAX(OrderDate) AS MaxOrderDate FROM Orders) SELECT u.Name AS Name, sm.MaxOrderDate AS MaxOrderDate FROM Users u CROSS JOIN SystemMax sm ORDER BY u.Id", Strategy.DbType);


        var json = await Strategy.ExecuteQueryAsync(
            qd,
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Equal(3, rows.Count);
        Assert.Equal("Alice", rows[0].GetProperty("Name").GetString());
        Assert.Equal("2023-03-20", rows[0].GetProperty("MaxOrderDate").GetString());
    }

    [Fact]
    public async Task ExecuteQueryAsync_ShouldSupportArithmeticInFunctionArguments()
    {
        var json = await Strategy.ExecuteQueryAsync(
            SqlDocument.ParseQuery("SELECT SUM(Amount * 1.05) AS TotalWithTax FROM orders", Strategy.DbType),
            Fixture.ConnectionString,
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);

        Assert.NotNull(rows);
        Assert.Single(rows);
        Assert.Equal(420m, rows[0].GetProperty("TotalWithTax").GetDecimal());
    }
    [Fact]
    public async Task ExecuteRawQueryAsync_CteSqliteNativeSyntax_Executes()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH recent AS (" +
            "SELECT GROUP_CONCAT(Name) AS names FROM Users" +
            ") SELECT names FROM recent",
            SqlAgentToolType.Sqlite,
            Fixture.ConnectionString,
            TestContext.Current.CancellationToken);

        Assert.NotEqual("[]", json);
    }

    [Fact]
    public async Task ExecuteRawQueryAsync_RecursiveCte_UsesVerifiedSourceVersion()
    {
        var json = await Strategy.ExecuteRawQueryAsync(
            "WITH RECURSIVE x(n) AS (" +
            "SELECT 1 UNION ALL SELECT n + 1 FROM x WHERE n < 3" +
            ") SELECT n FROM x ORDER BY n",
            SqlAgentToolType.Sqlite,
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
