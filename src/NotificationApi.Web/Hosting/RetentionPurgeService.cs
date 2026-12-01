using NotificationApi.Application.Retention;

namespace NotificationApi.Web.Hosting;

/// <summary>
/// The daily retention purge (spec §7, AC73): a thin loop around <see cref="PurgeExpiredLogs"/>, one scope per run.
/// It runs <see cref="StartupDelay"/> after the add-on starts (so startup work such as delivery recovery goes first),
/// then every <see cref="Interval"/>. A failed run (e.g. the database is busy) is logged and tried again after
/// <see cref="RetryAfterFailure"/>. All waits use <see cref="TimeProvider"/>, so tests run it on fake time.
/// </summary>
internal sealed partial class RetentionPurgeService(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<RetentionPurgeService> logger) : BackgroundService
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = await PurgeAsync(stoppingToken) ? Interval : RetryAfterFailure;
                await Task.Delay(wait, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: the next start purges again shortly after it starts.
        }
    }

    /// <returns>False if the run failed.</returns>
    private async Task<bool> PurgeAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PurgeExpiredLogs>().HandleAsync(stoppingToken);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The service must keep running; the next run tries again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(logger, (int)RetryAfterFailure.TotalMinutes, ex);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The retention purge failed; trying again in {Minutes} minutes.")]
    private static partial void LogFailed(ILogger logger, int minutes, Exception exception);
}
