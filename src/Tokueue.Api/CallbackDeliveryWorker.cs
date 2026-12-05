using System.Threading.Channels;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed class CallbackDeliveryWorker(
    ICallbackDeliveryStore store,
    Func<DueCallback, CancellationToken, Task<CallbackSendResult>> send,
    CallbackDeliveryOptions options,
    TimeProvider clock,
    ILogger<CallbackDeliveryWorker> logger,
    SynchronousScheduler scheduler) : BackgroundService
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
        var attemptNumber = callback.AttemptCount + 1;
        double? sendMilliseconds = null;
        try
        {
            var startedAt = clock.GetUtcNow();
            if (!await RetryStorageAsync("claim", () => store.ClaimAsync(
                    callback.Id, attemptNumber, startedAt, cancellationToken), cancellationToken, callback))
            {
                return;
            }

            logger.LogInformation(
                "Sending callback {DeliveryId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId}, attempt {AttemptNumber}",
                callback.Id, callback.RequestId, callback.SubmissionId, scheduler.InstanceId, attemptNumber);
            var sending = clock.GetTimestamp();
            CallbackSendResult result;
            try
            {
                result = await send(callback, cancellationToken);
            }
            finally
            {
                sendMilliseconds = clock.GetElapsedTime(sending).TotalMilliseconds;
            }
            var resolvedAt = clock.GetUtcNow();
            var update = options.Resolve(result, attemptNumber, resolvedAt);
            // Retry storage with the known HTTP result. Only a later durable attempt may send another POST.
            await RetryStorageAsync("complete", () => store.CompleteAsync(
                callback.Id, attemptNumber, update, cancellationToken), cancellationToken, callback);
            logger.LogInformation(
                "Callback {DeliveryId} for request {RequestId}, submission {SubmissionId}, accepted on {AcceptingRouterInstanceId}, " +
                "sent on {RouterInstanceId}, attempt {AttemptNumber}, completed as {CallbackOutcome} ({HttpStatus}, {Error}) in " +
                "{CallbackSendMilliseconds} ms. Next attempt {NextAttemptAt} after {BackoffMilliseconds} ms",
                callback.Id, callback.RequestId, callback.SubmissionId, callback.AcceptingInstanceId, scheduler.InstanceId, attemptNumber,
                update.Status, (int?)result.StatusCode, update.Error, sendMilliseconds, update.NextAttemptAt,
                (update.NextAttemptAt - resolvedAt)?.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Startup recovers the durable claim after an interrupted send or result write.
            logger.LogInformation(
                "Callback {DeliveryId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId}, " +
                "attempt {AttemptNumber}, interrupted at shutdown after {InterruptedCallbackSendMilliseconds} ms of sending",
                callback.Id, callback.RequestId, callback.SubmissionId, scheduler.InstanceId, attemptNumber, sendMilliseconds);
        }
    }

    private async Task<T> RetryStorageAsync<T>(
        string operation, Func<Task<T>> action, CancellationToken cancellationToken, DueCallback? callback = null)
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
                logger.LogWarning(
                    "Unable to {CallbackStorageOperation} callback delivery {DeliveryId} for submission {SubmissionId} " +
                    "on {RouterInstanceId} ({ErrorType}). Retrying storage in {StorageRetryMilliseconds} ms",
                    operation, callback?.Id, callback?.SubmissionId, scheduler.InstanceId, error.GetType().Name,
                    options.PollInterval.TotalMilliseconds);
                await Task.Delay(options.PollInterval, clock, cancellationToken);
            }
        }
    }
}
