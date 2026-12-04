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
    TimeProvider clock,
    ILogger<SynchronousDispatch> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private readonly CacheAffinity affinity = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await scheduler.WaitForWorkAsync(stoppingToken);
            await DispatchQueuedAsync(stoppingToken);
        }
    }

    private async Task DispatchQueuedAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var live = scheduler.LiveSubmissionIds();
            if (live.Length == 0)
            {
                return;
            }

            var submissions = await WithDatabaseRetryAsync(
                (database, cancellation) => DispatchStore.ReadQueuedAsync(database, scheduler.InstanceId, live, clock.GetUtcNow(), cancellation),
                stoppingToken);
            var requests = new List<DispatchRequest>(submissions.Length);
            foreach (var submission in submissions)
            {
                if (scheduler.GetLive(submission.Id) is { } queuedWaiter)
                {
                    requests.Add(new DispatchRequest(submission, queuedWaiter.Targets, queuedWaiter.Demand));
                }
            }

            var snapshot = observations.Snapshot;
            var now = clock.GetUtcNow();
            foreach (var request in requests)
            {
                if (DispatchObservations.AllIncompatible(request.Targets, request.Demand, snapshot, now) &&
                    scheduler.GetLive(request.Submission.Id) is { } incompatibleWaiter)
                {
                    await RefuseIncompatibleAsync(request, incompatibleWaiter, stoppingToken);
                }
            }

            var best = DispatchRanking.Rank(requests, snapshot, affinity, now).FirstOrDefault();
            if (best is null)
            {
                return;
            }

            if (scheduler.GetLive(best.Submission.Id) is { } selectedWaiter)
            {
                await DispatchAsync(best, selectedWaiter, stoppingToken);
            }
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

    private async Task DispatchAsync(RankedDispatch selected, SynchronousWaiter waiter, CancellationToken stoppingToken)
    {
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
                observations.Snapshot.GetValueOrDefault(target.Pair)?.CanRun(waiter.Demand, clock.GetUtcNow()) != false),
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
        if (observation?.CanRun(waiter.Demand, clock.GetUtcNow()) == false)
        {
            var deferredAt = clock.GetUtcNow();
            await WithDatabaseRetryAsync((database, cancellation) =>
                DispatchStore.DeferAsync(database, attempt, deferredAt, deferredAt, waiter.Cancellation, cancellation),
                stoppingToken);
            logger.LogInformation("Deferred attempt {DispatchAttemptId} before inference because its target became unavailable", attempt.Id);
            return;
        }

        var score = selected.Score;
        logger.LogInformation(
            "Ranked submission {SubmissionId} on router instance {RouterInstanceId} for node {NodeId} and model {ModelId}: " +
            "score {RoutingScore}, age {QueueAgeSeconds}s, urgency {UrgencyBoost}, preferred model {PreferredModel}, cache hit {CacheHit}, " +
            "resident {IsResident}, load cost {LoadCost}, available slots {AvailableSlots}, memory pressure {MemoryPressure}, estimated context fit {EstimatedContextFit}",
            submission.Id, scheduler.InstanceId, target.NodeId, target.ModelId, score.Total, score.QueueAgeSeconds, score.UrgencyBoost,
            score.PreferredModel, score.CacheHit, score.IsResident, score.LoadCost, score.AvailableSlots, score.MemoryPressure, score.EstimatedContextFit);

        affinity.Forget(target.Pair);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(waiter.Cancellation, stoppingToken);
        var started = Stopwatch.GetTimestamp();
        InferenceResponse response;
        try
        {
            response = await inference.CompleteChatAsync(
                new InferenceRequest(target.BaseUrl, target.BackendModel, body, submission.OneShot,
                    observation?.DisableAutoLoad == true), lifetime.Token);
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

        attempt.InferenceDuration = Stopwatch.GetElapsedTime(started);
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
                affinity.Record(submission, target.Pair, observation?.ResidencyGeneration ?? 0);
            }
            logger.LogInformation(
                "Dispatch attempt {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                "used node {NodeId} and model {ModelId} with status {ResponseStatusCode}, queue wait {QueueMilliseconds} ms and inference {InferenceMilliseconds} ms",
                attempt.Id, submission.RequestId, submission.Id, scheduler.InstanceId, attempt.NodeId, attempt.ModelId,
                response.StatusCode, (attempt.StartedAt - submission.AcceptedAt).TotalMilliseconds, attempt.InferenceDuration.Value.TotalMilliseconds);
            waiter.Complete(response);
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
