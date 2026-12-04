using Tokueue.Data.Postgres;

namespace Tokueue.Api;

public delegate Task<int> PurgeRetentionBatch(
    DateTimeOffset fulfilledCutoff, DateTimeOffset exhaustedCutoff, int batchSize, CancellationToken cancellationToken);

public sealed class RetentionWorker(
    PurgeRetentionBatch purge, RetentionOptions options, TimeProvider clock, ILogger<RetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.PollInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var now = clock.GetUtcNow();
                    var count = await purge(now - options.FulfilledAge, now - options.ExhaustedAge, options.BatchSize, stoppingToken);
                    if (count > 0)
                    {
                        logger.LogInformation("Submission retention purged {SubmissionCount} submissions", count);
                    }
                }
                catch (Exception error) when (DispatchStore.IsStorageFailure(error))
                {
                    logger.LogWarning("Submission retention storage failed ({ErrorType}). The next tick will retry.", error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
