using System.Threading.Channels;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

public sealed class CallbackDeliveryWorker(
    ICallbackDeliveryStore store,
    Func<DueCallback, CancellationToken, Task<CallbackSendResult>> send,
    CallbackDeliveryOptions options,
    TimeProvider clock,
    ILogger<CallbackDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var cancellationToken = shutdown.Token;
        var active = new Dictionary<string, Task>(StringComparer.Ordinal);
        var wake = Channel.CreateBounded<bool>(1);
        using var poll = clock.CreateTimer(_ => wake.Writer.TryWrite(true), null, options.PollInterval, options.PollInterval);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                foreach (var (destination, attempt) in active.Where(entry => entry.Value.IsCompleted).ToArray())
                {
                    active.Remove(destination);
                    await attempt;
                }

                if (active.Count < options.MaxConcurrentReceivers)
                {
                    var busyDestinations = active.Keys.ToArray();
                    var due = await RetryStorageAsync("read", () => store.ReadDueAsync(
                        clock.GetUtcNow(), busyDestinations, options.MaxAttempts, cancellationToken), cancellationToken);
                    if (due is not null)
                    {
                        var attempt = DeliverAsync(due, cancellationToken);
                        active.Add(due.Destination, attempt);
                        attempt.GetAwaiter().OnCompleted(() => wake.Writer.TryWrite(true));
                        continue;
                    }
                }

                await wake.Reader.ReadAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await shutdown.CancelAsync();
            await Task.WhenAll(active.Values);
        }
    }

    private async Task DeliverAsync(DueCallback callback, CancellationToken cancellationToken)
    {
        try
        {
            var attemptNumber = callback.AttemptCount + 1;
            var startedAt = clock.GetUtcNow();
            if (!await RetryStorageAsync("claim", () => store.ClaimAsync(
                    callback.Id, attemptNumber, startedAt, cancellationToken), cancellationToken))
            {
                return;
            }

            logger.LogInformation("Sending callback {DeliveryId} for submission {SubmissionId}, attempt {AttemptNumber}",
                callback.Id, callback.SubmissionId, attemptNumber);
            var result = await send(callback, cancellationToken);
            var update = options.Resolve(result, attemptNumber, clock.GetUtcNow());
            // Retry storage with the known HTTP result. Only a later durable attempt may send another POST.
            await RetryStorageAsync("complete", () => store.CompleteAsync(
                callback.Id, attemptNumber, update, cancellationToken), cancellationToken);
            logger.LogInformation(
                "Callback {DeliveryId} for submission {SubmissionId}, attempt {AttemptNumber}, completed as {Status} ({HttpStatus}, {Error})",
                callback.Id, callback.SubmissionId, attemptNumber, update.Status, (int?)result.StatusCode, update.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Startup recovers the durable claim after an interrupted send or result write.
        }
    }

    private async Task<T> RetryStorageAsync<T>(string operation, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (Exception error) when (DispatchStore.IsStorageFailure(error))
            {
                logger.LogWarning("Unable to {CallbackStorageOperation} callback delivery; will retry", operation);
                await Task.Delay(options.PollInterval, clock, cancellationToken);
            }
        }
    }
}
