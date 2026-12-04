using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed class SynchronousDispatch(
    SynchronousScheduler scheduler,
    IDbContextFactory<TokueueDbContext> factory,
    IInferenceClient inference,
    DispatchObservations observations,
    ModelResidency residency,
    DispatchCapacity capacity,
    TimeProvider clock,
    ILogger<SynchronousDispatch> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private readonly CacheAffinity affinity = new();
    private readonly Dictionary<Guid, Task> running = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var periodicWake = WakePeriodicallyAsync(lifetime.Token);
        var nextScan = DateTimeOffset.MinValue;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await scheduler.WaitForWorkAsync(lifetime.Token);
                foreach (var (id, task) in running.Where(job => job.Value.IsCompleted).ToArray())
                {
                    await task;
                    running.Remove(id);
                }

                if (clock.GetUtcNow() < nextScan)
                {
                    continue;
                }

                try
                {
                    await DispatchQueuedAsync(lifetime.Token);
                }
                catch (Exception error) when (DispatchStore.IsStorageFailure(error))
                {
                    logger.LogWarning("Dispatch storage failed on router instance {RouterInstanceId} ({ErrorType}). Retrying.",
                        scheduler.InstanceId, error.GetType().Name);
                    nextScan = clock.GetUtcNow() + RetryDelay;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await lifetime.CancelAsync();
            try
            {
                await Task.WhenAll(running.Values.Append(periodicWake));
            }
            finally
            {
                await residency.DrainAsync();
            }
        }
    }

    private async Task DispatchQueuedAsync(CancellationToken stoppingToken)
    {
        await using var database = await factory.CreateDbContextAsync(stoppingToken);
        var submissions = await DispatchStore.ReadOutstandingAsync(database, stoppingToken);
        var snapshot = observations.Snapshot;
        var now = clock.GetUtcNow();
        var requests = new List<DispatchRequest>();
        var waiters = new Dictionary<Guid, SynchronousWaiter>();
        foreach (var row in submissions)
        {
            var submission = row.Submission;
            if (!row.CanDispatch(scheduler.InstanceId, now) || running.ContainsKey(submission.Id) ||
                scheduler.GetLive(submission.Id) is not { } waiter)
            {
                continue;
            }

            var request = new DispatchRequest(submission, waiter.Targets, waiter.Demand);
            if (DispatchObservations.AllIncompatible(request.Targets, request.Demand, snapshot, now))
            {
                Launch(submission.Id, () => RefuseIncompatibleAsync(request, waiter, stoppingToken), stoppingToken);
            }
            else
            {
                requests.Add(request with { Targets = waiter.TargetsForRanking(now) });
                waiters.Add(submission.Id, waiter);
            }
        }

        var ranked = DispatchRanking.Rank(requests, snapshot, affinity, now, residency.RecentLoadTime, residency.Generation);
        foreach (var allocation in capacity.Allocate(ranked, snapshot))
        {
            var id = allocation.Dispatch.Submission.Id;
            var waiter = waiters[id];
            Launch(id, () => DispatchAsync(allocation, waiter, stoppingToken), stoppingToken, allocation.Lease);
        }
    }

    private void Launch(Guid id, Func<Task> execute, CancellationToken stoppingToken, DispatchCapacity.Lease? lease = null)
    {
        var work = RunAsync(execute, stoppingToken, lease);
        running.Add(id, work);
        work.GetAwaiter().OnCompleted(scheduler.Wake);
    }

    private async Task RunAsync(Func<Task> execute, CancellationToken stoppingToken, DispatchCapacity.Lease? lease)
    {
        await Task.Yield();
        try
        {
            await execute();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task WakePeriodicallyAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RetryDelay, clock);
        try
        {
            while (true)
            {
                await timer.WaitForNextTickAsync(stoppingToken);
                scheduler.Wake();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefuseIncompatibleAsync(DispatchRequest request, SynchronousWaiter waiter, CancellationToken stoppingToken)
    {
        var response = InferenceResponse.Error(400, "model_not_eligible",
            "The model group has no compatible node and model for this request.", "model");
        if (await WithDatabaseRetryAsync((database, cancellation) =>
            DispatchStore.RefuseQueuedAsync(database, scheduler.InstanceId, request.Submission.Id, response.Body, clock.GetUtcNow(),
                () => DispatchObservations.AllIncompatible(request.Targets, request.Demand, observations.Snapshot, clock.GetUtcNow()),
                waiter.Cancellation, cancellation), stoppingToken))
        {
            waiter.Complete(response);
        }
    }

    private async Task DispatchAsync(DispatchAllocation allocation, SynchronousWaiter waiter, CancellationToken stoppingToken)
    {
        var (selected, lease) = allocation;
        var attemptId = Guid.NewGuid();
        var submission = selected.Submission;
        var target = selected.Target;
        var attempt = await WithDatabaseRetryAsync((database, cancellation) =>
            DispatchStore.ClaimAsync(database, new DispatchAttempt
            {
                Id = attemptId,
                SubmissionId = submission.Id,
                ExecutingInstanceId = scheduler.InstanceId,
                NodeId = target.NodeId,
                ModelId = target.ModelId,
                Status = DispatchStatus.Started,
                StartedAt = clock.GetUtcNow()
            }, waiter.Cancellation, cancellation, () =>
            {
                var latest = observations.Snapshot.GetValueOrDefault(target.Pair);
                var now = clock.GetUtcNow();
                return waiter.CanTry(target.Pair, now) && latest?.CanRun(waiter.Demand, now) != false && lease.CanPrepare(latest);
            }),
            stoppingToken);

        if (attempt is null || waiter.Cancellation.IsCancellationRequested)
        {
            return;
        }

        var body = await WithDatabaseRetryAsync((database, cancellation) =>
            waiter.Cancellation.IsCancellationRequested
                ? Task.FromResult<string?>(null)
                : DispatchStore.ReadPayloadAsync(database, scheduler.InstanceId, submission.Id, cancellation), stoppingToken);
        if (body is null || waiter.Cancellation.IsCancellationRequested)
        {
            return;
        }

        var observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (observation?.CanRun(waiter.Demand, clock.GetUtcNow()) == false || !lease.CanPrepare(observation))
        {
            ReleaseCapacity(lease);
            await DeferAsync(attempt, waiter, stoppingToken);
            return;
        }

        var score = selected.Score;
        logger.LogInformation(
            "Ranked submission {SubmissionId} on router instance {RouterInstanceId} for node {NodeId} and model {ModelId}: " +
            "score {RoutingScore}, age {QueueAgeSeconds}s, urgency {UrgencyBoost}, preferred model {PreferredModel}, cache hit {CacheHit}, " +
            "resident {IsResident}, load cost {LoadCost}, available slots {AvailableSlots}, memory pressure {MemoryPressure}, estimated context fit {EstimatedContextFit}",
            submission.Id, scheduler.InstanceId, target.NodeId, target.ModelId, score.Total, score.QueueAgeSeconds, score.UrgencyBoost,
            score.PreferredModel, score.CacheHit, score.IsResident, score.LoadCost, score.AvailableSlots, score.MemoryPressure, score.EstimatedContextFit);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(waiter.Cancellation, stoppingToken);
        ResidencyResult prepared;
        try
        {
            prepared = await residency.AcquireAsync(target, lifetime.Token, stoppingToken, observation?.CanonicalModel);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }

        observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (prepared.Status == ResidencyStatus.Deferred || !waiter.Demand.FitsContext(prepared.ContextTokens) ||
            (prepared.Status == ResidencyStatus.Ready &&
                (observation?.CanRun(waiter.Demand, clock.GetUtcNow()) == false ||
                 !lease.TryStart(observation, prepared.TotalSlots, prepared.BusySlots))))
        {
            prepared.Lease?.Dispose();
            ReleaseCapacity(lease);
            await DeferAsync(attempt, waiter, stoppingToken);
            return;
        }

        InferenceResponse response;
        long? affinityVersion = null;
        var managedGeneration = 0L;
        var physicalModel = target.PhysicalModel(prepared.CanonicalModel);
        if (prepared.Status == ResidencyStatus.Ready)
        {
            managedGeneration = residency.Generation(target);
            affinityVersion = affinity.Begin(physicalModel);
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var modelPin = prepared.Lease;
                lifetime.Token.ThrowIfCancellationRequested();
                response = await inference.CompleteChatAsync(
                    new InferenceRequest(target.BaseUrl, prepared.CanonicalModel!, body, submission.OneShot,
                        prepared.DisableAutoLoad), lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning("Inference failed for dispatch attempt {DispatchAttemptId} ({ErrorType})", attemptId, error.GetType().Name);
                response = InferenceResponse.Error(502, "backend_unavailable", "The inference backend could not complete the request.");
            }
            finally
            {
                attempt.InferenceDuration = Stopwatch.GetElapsedTime(started);
                ReleaseCapacity(lease);
            }
        }
        else
        {
            response = InferenceResponse.Error(502, "model_preparation_failed", "The inference model could not be prepared.");
            ReleaseCapacity(lease);
        }

        attempt.CompletedAt = clock.GetUtcNow();
        SetOutcome(attempt, response);

        var completion = await CommitAsync(attempt, waiter, stoppingToken);
        if (completion == DispatchCompletion.InvalidOutcome)
        {
            response = InferenceResponse.Error(502, "invalid_backend_response", "The inference backend returned an invalid response.");
            SetOutcome(attempt, response);
            completion = await CommitAsync(attempt, waiter, stoppingToken);
        }

        if (completion == DispatchCompletion.Committed)
        {
            if (response.IsSuccess)
            {
                affinity.Record(submission, physicalModel, observation?.ResidencyGeneration ?? 0, managedGeneration, affinityVersion);
            }
            logger.LogInformation(
                "Dispatch attempt {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                "used node {NodeId} and model {ModelId} with status {ResponseStatusCode}, queue wait {QueueMilliseconds} ms and inference {InferenceMilliseconds} ms",
                attempt.Id, submission.RequestId, submission.Id, scheduler.InstanceId, attempt.NodeId, attempt.ModelId,
                response.StatusCode, (attempt.StartedAt - submission.AcceptedAt).TotalMilliseconds, attempt.InferenceDuration?.TotalMilliseconds);
            waiter.Complete(response);
        }
    }

    private void ReleaseCapacity(DispatchCapacity.Lease lease)
    {
        lease.Dispose();
        scheduler.Wake();
    }

    private async Task DeferAsync(DispatchAttempt attempt, SynchronousWaiter waiter, CancellationToken stoppingToken)
    {
        var deferredAt = clock.GetUtcNow();
        var retryAt = deferredAt + RetryDelay;
        var pair = new DispatchPair(attempt.NodeId, attempt.ModelId);
        waiter.DeferPair(pair, retryAt);
        var snapshot = observations.Snapshot;
        var alternate = waiter.TargetsForRanking(deferredAt).Any(target =>
            snapshot.GetValueOrDefault(target.Pair)?.CanRun(waiter.Demand, deferredAt) != false);
        var next = alternate ? deferredAt : retryAt;
        if (await WithDatabaseRetryAsync((database, cancellation) =>
            DispatchStore.DeferAsync(database, attempt, deferredAt, next, waiter.Cancellation, cancellation),
            stoppingToken))
        {
            logger.LogInformation("Deferred attempt {DispatchAttemptId} before inference because its target became unavailable", attempt.Id);
            scheduler.Wake();
        }
    }

    private static void SetOutcome(DispatchAttempt attempt, InferenceResponse response)
    {
        attempt.Status = response.IsSuccess ? DispatchStatus.Succeeded : DispatchStatus.Failed;
        attempt.Outcome = response.Body;
        attempt.ResponseStatusCode = response.StatusCode;
    }

    private Task<DispatchCompletion> CommitAsync(DispatchAttempt attempt, SynchronousWaiter waiter, CancellationToken stoppingToken) =>
        WithDatabaseRetryAsync((database, cancellation) =>
            DispatchStore.CompleteAsync(database, attempt, waiter.Cancellation, cancellation), stoppingToken);

    private async Task<T> WithDatabaseRetryAsync<T>(
        Func<TokueueDbContext, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await using var database = await factory.CreateDbContextAsync(cancellationToken);
                return await operation(database, cancellationToken);
            }
            catch (Exception error) when (DispatchStore.IsStorageFailure(error))
            {
                logger.LogWarning("Dispatch storage failed on router instance {RouterInstanceId} ({ErrorType}). Retrying.",
                    scheduler.InstanceId, error.GetType().Name);
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }
    }
}
