using System.Data.Common;
using HsSqlAgent.Server.Models;
using Microsoft.Data.Sqlite;
using Npgsql;
using StackExchange.Redis;

internal static class DeploymentDependencyProbes
{
    internal static (string ConnectionString, string Area)[] RedisTargets(HsSqlAgentRuntimeOptions runtime) =>
        new[]
        {
            (runtime.Cache.Provider, runtime.Cache.ConnectionString, "CacheConfig"),
            (runtime.RateLimiter.Provider, runtime.RateLimiter.ConnectionString, "RateLimiter"),
            (runtime.SecurityPolicySync.Provider, runtime.SecurityPolicySync.ConnectionString, "SecurityPolicySync"),
            (runtime.OutboundDeliverySync.Provider, runtime.OutboundDeliverySync.ConnectionString, "OutboundDeliverySync"),
            (runtime.SqlConcurrency.Provider, runtime.SqlConcurrency.ConnectionString, "SqlConcurrency"),
            (runtime.DmlApprovalStore.Provider, runtime.DmlApprovalStore.ConnectionString, "DmlApprovalStore")
        }.Where(item => item.Provider.Equals("Redis", StringComparison.OrdinalIgnoreCase))
         .GroupBy(item => item.ConnectionString, StringComparer.Ordinal)
         .Select(group => (ConnectionString: group.Key, Area: string.Join(", ", group.Select(item => item.Item3))))
         .ToArray();

    internal static DbConnection CreateAdminProbe(HsSqlAgentAdminStoreOptions admin)
    {
        if (admin.Provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var options = new SqliteConnectionStringBuilder(admin.ConnectionString)
            {
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 3
            };
            return new SqliteConnection(options.ConnectionString);
        }

        var postgres = new NpgsqlConnectionStringBuilder(admin.ConnectionString)
        {
            Pooling = false,
            Timeout = 3,
            CommandTimeout = 3
        };
        return new NpgsqlConnection(postgres.ConnectionString);
    }

    internal static async Task ProbeAdminAsync(HsSqlAgentAdminStoreOptions admin, bool requireInitialized,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await using var connection = CreateAdminProbe(admin);
        await connection.OpenAsync(timeout.Token);
        await using var command = connection.CreateCommand();
        // A successful TCP connection is not sufficient for runtime readiness.
        // The security-policy row is required by normal host initialization.
        command.CommandText = requireInitialized
            ? """SELECT 1 FROM "SecurityPolicySettings" WHERE "Id" = 1"""
            : "SELECT 1";
        command.CommandTimeout = 3;
        if (await command.ExecuteScalarAsync(timeout.Token) is not (1 or 1L))
            throw new InvalidOperationException("Required Admin Store probe result is missing.");
    }

    internal static async Task ProbeRedisAsync(string connectionString, CancellationToken cancellationToken)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = true;
        options.ConnectRetry = 0;
        options.ConnectTimeout = 3000;
        options.AsyncTimeout = 3000;
        options.SyncTimeout = 3000;

        // If cancellation wins during connection establishment, still dispose
        // the eventual connection. A failed probe must not leak multiplexers.
        var connecting = ConnectionMultiplexer.ConnectAsync(options);
        ConnectionMultiplexer connection;
        try
        {
            connection = await connecting.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch
        {
            _ = DisposeWhenConnectedAsync(connecting);
            throw;
        }
        using (connection)
            await connection.GetDatabase().PingAsync().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    }

    private static async Task DisposeWhenConnectedAsync(Task<ConnectionMultiplexer> connecting)
    {
        try { (await connecting).Dispose(); }
        catch { /* No connection to dispose; observe the failed task. */ }
    }
}
