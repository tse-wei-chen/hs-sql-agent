using System.Diagnostics;
using HsSqlAgent.Server.Models;

/// <summary>Standalone readiness snapshot; HTTP probes never open connections.</summary>
internal sealed class DeploymentReadiness(
    HsSqlAgentAdminStoreOptions admin,
    HsSqlAgentRuntimeOptions runtime,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(25);
    private long _lastSuccess;
    private readonly (string ConnectionString, string Area)[] _redis = DeploymentDependencyProbes.RedisTargets(runtime);

    internal bool IsReady
    {
        get
        {
            var observed = Volatile.Read(ref _lastSuccess);
            return observed != 0 && !lifetime.ApplicationStopping.IsCancellationRequested &&
                Stopwatch.GetElapsedTime(observed) < MaxAge;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    // Dependencies run in parallel; only one round is in flight.
                    // All selected Redis connections must pass, even when an
                    // individual consumer permits degraded operation.
                    await Task.WhenAll(_redis.Select(target =>
                        DeploymentDependencyProbes.ProbeRedisAsync(target.ConnectionString, stoppingToken))
                        .Prepend(DeploymentDependencyProbes.ProbeAdminAsync(admin, requireInitialized: true, stoppingToken)));
                    Volatile.Write(ref _lastSuccess, Stopwatch.GetTimestamp());
                }
                catch (Exception)
                {
                    // No provider exception/connection detail in health responses.
                    Volatile.Write(ref _lastSuccess, 0);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { Volatile.Write(ref _lastSuccess, 0); }
    }
}
