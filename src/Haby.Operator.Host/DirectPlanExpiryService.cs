using Haby.Persistence.PostgreSql;
using Npgsql;

namespace Haby.Operator.Host;

internal sealed partial class DirectPlanExpiryService(
    PostgreSqlDurableDeploymentPlanner planner, ILogger<DirectPlanExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await planner.CollectExpiredDirectPlansAsync(stoppingToken);
                }
                catch (NpgsqlException) when (!stoppingToken.IsCancellationRequested)
                {
                    LogSweepUnavailable(logger);
                }
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    [LoggerMessage(2292, LogLevel.Warning, "Expired deployment plan collection could not access the catalog")]
    private static partial void LogSweepUnavailable(ILogger logger);
}
