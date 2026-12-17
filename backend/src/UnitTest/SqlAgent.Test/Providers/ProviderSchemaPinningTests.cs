using HsSqlAgent.Provider.PostgreSql;
using HsSqlAgent.Provider.MySql;
using HsSqlAgent.Provider.Oracle;
using HsSqlAgent.Provider.SqlServer;
using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class ProviderSchemaPinningTests
{
    [Fact]
    public async Task NativePins_RejectForeignTransactionBeforeIssuingSql()
    {
        var token = TestContext.Current.CancellationToken;
        await using var owner = new SqliteConnection("Data Source=:memory:");
        await using var other = new SqliteConnection("Data Source=:memory:");
        await owner.OpenAsync(token);
        await other.OpenAsync(token);
        await using var transaction = await owner.BeginTransactionAsync(token);

        Func<Task>[] operations =
        [
            () => PostgresProvider.PinSchemaAsync(other, transaction, "s", "t", token),
            () => PostgresProvider.PinInsertSelectAsync(other, transaction, "s.a", "s.b", token),
            () => OracleProvider.PinSchemaAsync(other, transaction, "s", "t", token),
            () => MySqlProvider.PinSchemaAsync(other, transaction, "s", "t", token),
            () => MsSqlServerProvider.PinSchemaAsync(other, transaction, "s", "t", token),
            () => MsSqlServerProvider.PinSourceExclusiveAsync(other, transaction, "s", "t", token)
        ];

        foreach (var operation in operations)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(operation);
            Assert.Contains("active transaction", error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(ConnectionState.Open, owner.State);
        Assert.Same(owner, transaction.Connection);
        await transaction.RollbackAsync(token);
    }
}
