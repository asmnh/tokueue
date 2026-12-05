using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed class FleetDispatch(
    SynchronousScheduler scheduler,
    IDbContextFactory<TokueueDbContext> factory,
    IInferenceClient inference,
    DispatchObservations observations,
    ModelResidency residency,
    DispatchCapacity capacity,
    IAsynchronousRouting asynchronousRouting,
    TimeProvider clock,
    ILogger<FleetDispatch> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly InferenceResponse StorageUnavailable = InferenceResponse.Error(503, "storage_unavailable",
        "The router could not confirm durable inference state. You can submit a new request.");
    private readonly CacheAffinity affinity = new();
    private readonly Dictionary<Guid, Task<DispatchDeferral?>> reserved = new();
    private readonly DispatchDeferrals deferrals = new();
    private Task? legacyMeasurement;
    private Task? asynchronousRefusal;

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
                foreach (var (id, task) in reserved.Where(job => job.Value.IsCompleted).ToArray())
                {
                    if (await task is { } deferral)
                    {
                        deferrals.Add(id, deferral.Pair, deferral.RetryAt);
                    }
                    reserved.Remove(id);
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
                    logger.LogWarning(
                        "Dispatch storage failed for {StorageOperation} on router instance {RouterInstanceId} ({ErrorType}). " +
                        "Retrying storage in {StorageRetryDelay}",
                        "scan", scheduler.InstanceId, error.GetType().Name, RetryDelay);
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
                await Task.WhenAll(reserved.Values.Append<Task>(periodicWake));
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
        deferrals.Prune(now, submissions.Where(row => row.Mode == SubmissionMode.Asynchronous || scheduler.GetLive(row.Submission.Id) is not null)
            .Select(row => row.Submission.Id));
        var due = submissions.Where(row => row.CanDispatch(scheduler.InstanceId, now) && !reserved.ContainsKey(row.Submission.Id)).ToArray();
        if (legacyMeasurement?.IsCompleted != false &&
            due.Where(row => row is { Mode: SubmissionMode.Asynchronous, Demand: null })
                .MinBy(row => (row.Submission.AcceptedAt, row.Submission.Id)) is { } legacy)
        {
            var id = legacy.Submission.Id;
            legacyMeasurement = Launch(id, () => MeasureLegacyAsync(id, stoppingToken), stoppingToken);
        }

        var requests = new List<DispatchRequest>();
        var workBySubmission = new Dictionary<Guid, DispatchWork>();
        var canRefuseAsynchronously = asynchronousRefusal?.IsCompleted != false;
        DispatchWork? oldestRefusal = null;
        foreach (var row in due)
        {
            var submission = row.Submission;
            var waiter = row.Mode == SubmissionMode.Synchronous ? scheduler.GetLive(submission.Id) : null;
            if (row.Mode == SubmissionMode.Synchronous ? waiter is null : row.Demand is null)
            {
                continue;
            }

            var demand = waiter?.Demand ?? row.Demand!.Value;
            var targets = waiter?.Targets ?? asynchronousRouting.Resolve(row.ModelGroup, row.RequiredCapabilities, demand);
            var request = new DispatchRequest(submission, targets, demand);
            var work = new DispatchWork(request, row, waiter);
            if (IsIncompatible(request, snapshot, now))
            {
                if (waiter is not null)
                {
                    _ = Launch(submission.Id, () => RefuseIncompatibleAsync(work, stoppingToken), stoppingToken, work.Cancellation);
                }
                else if (canRefuseAsynchronously && (oldestRefusal is null || work.QueueOrder.CompareTo(oldestRefusal.QueueOrder) < 0))
                {
                    oldestRefusal = work;
                }
            }
            else
            {
                requests.Add(request with { Targets = deferrals.AvailableTargets(submission.Id, targets) });
                workBySubmission.Add(submission.Id, work);
            }
        }

        if (oldestRefusal is { } refusal)
        {
            asynchronousRefusal = Launch(refusal.Request.Submission.Id,
                () => RefuseIncompatibleAsync(refusal, stoppingToken), stoppingToken);
        }

        var rankingStarted = clock.GetTimestamp();
        var ranked = DispatchRanking.Rank(requests, snapshot, affinity, now, residency.RecentLoadTime, residency.Generation);
        var rankingDuration = clock.GetElapsedTime(rankingStarted);
        var allocationStarted = clock.GetTimestamp();
        var allocations = capacity.Allocate(ranked, snapshot);
        var allocationDuration = clock.GetElapsedTime(allocationStarted);
        foreach (var allocation in allocations)
        {
            var id = allocation.Dispatch.Submission.Id;
            var work = workBySubmission[id];
            _ = Launch(id, () => DispatchAsync(allocation, work, rankingDuration, allocationDuration, stoppingToken),
                stoppingToken, work.Cancellation, allocation.Lease);
        }
    }

    private Task Launch(Guid id, Func<Task> execute, CancellationToken stoppingToken, CancellationToken caller = default) =>
        Launch(id, async () =>
        {
            await execute();
            return null;
        }, stoppingToken, caller, null);

    private Task Launch(Guid id, Func<Task<DispatchDeferral?>> execute, CancellationToken stoppingToken,
        CancellationToken caller, DispatchCapacity.Lease? lease)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = RunAsync(start.Task, execute, stoppingToken, caller, lease);
        reserved.Add(id, work);
        work.GetAwaiter().OnCompleted(scheduler.Wake);
        start.SetResult();
        return work;
    }

    private static async Task<DispatchDeferral?> RunAsync(Task start, Func<Task<DispatchDeferral?>> execute,
        CancellationToken stoppingToken, CancellationToken caller, DispatchCapacity.Lease? lease)
    {
        await start;
        try
        {
            return await execute();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || caller.IsCancellationRequested)
        {
            return null;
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

    private async Task MeasureLegacyAsync(Guid submissionId, CancellationToken stoppingToken)
    {
        var measurement = await WithDatabaseRetryAsync("read_legacy_payload", submissionId, null, async (database, cancellation) =>
        {
            var body = await DispatchStore.ReadLegacyPayloadAsync(database, submissionId, cancellation);
            return body is null ? ((InferenceDemand Demand, InferenceResponse? Rejection)?)null : asynchronousRouting.MeasureLegacy(body);
        }, stoppingToken);
        if (measurement is not { } result)
        {
            return;
        }

        if (result.Rejection is { } rejection)
        {
            await RefuseAsync(submissionId, SubmissionMode.Asynchronous, CancellationToken.None, rejection, () => true, stoppingToken);
        }
        else
        {
            await WithDatabaseRetryAsync("store_legacy_demand", submissionId, null, (database, cancellation) =>
                DispatchStore.SetDemandAsync(database, submissionId, result.Demand, cancellation), stoppingToken);
        }
    }

    private static bool IsIncompatible(
        DispatchRequest request, IReadOnlyDictionary<DispatchPair, DispatchObservation> snapshot, DateTimeOffset now) =>
        request.Targets.Count == 0 || DispatchObservations.AllIncompatible(request.Targets, request.Demand, snapshot, now);

    private async Task RefuseIncompatibleAsync(DispatchWork work, CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(work.Cancellation, stoppingToken);
        var response = InferenceResponse.Error(400, "model_not_eligible",
            "The model group has no compatible node and model for this request.", "model");
        if (await RefuseAsync(work.Request.Submission.Id, work.Mode, work.Cancellation, response,
            () => IsIncompatible(work.Request, observations.Snapshot, clock.GetUtcNow()), stoppingToken, lifetime.Token))
        {
            var request = work.Request.Submission;
            logger.LogInformation(
                "Refused request {RequestId}, submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} as {Reason}",
                request.RequestId, request.Id, scheduler.InstanceId, work.Row.ModelGroup, "model_not_eligible");
            work.Waiter?.Complete(response);
        }
    }

    private Task<bool> RefuseAsync(Guid submissionId, SubmissionMode mode, CancellationToken caller, InferenceResponse response,
        Func<bool> stillIncompatible, CancellationToken stoppingToken, CancellationToken? retryCancellation = null) =>
        WithDatabaseRetryAsync("refuse", submissionId, null, (database, cancellation) =>
            DispatchStore.RefuseQueuedAsync(database, scheduler.InstanceId, submissionId, response.Body, clock.GetUtcNow(),
                stillIncompatible, caller, cancellation, mode), stoppingToken, retryCancellation);

    private async Task<DispatchDeferral?> DispatchAsync(
        DispatchAllocation allocation, DispatchWork work, TimeSpan rankingDuration, TimeSpan allocationDuration,
        CancellationToken stoppingToken)
    {
        var (selected, lease) = allocation;
        var attemptId = Guid.NewGuid();
        var selectedAt = clock.GetUtcNow();
        var submission = selected.Submission;
        var target = selected.Target;
        var demand = work.Request.Demand;
        using var dispatchScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["RequestId"] = submission.RequestId,
            ["SubmissionId"] = submission.Id,
            ["RouterInstanceId"] = scheduler.InstanceId,
            ["DispatchAttemptId"] = attemptId
        });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(work.Cancellation, stoppingToken);

        var attempt = new DispatchAttempt
        {
            Id = attemptId,
            SubmissionId = submission.Id,
            ExecutingInstanceId = scheduler.InstanceId,
            NodeId = target.NodeId,
            ModelId = target.ModelId,
            Status = DispatchStatus.Started,
            StartedAt = selectedAt
        };
        string? body;
        using (lifetime.Token.Register(() => ReleaseCapacity(lease)))
        {
            body = await WithDatabaseRetryAsync("read_payload", submission.Id, attemptId, (database, cancellation) =>
                SubmissionStore.ReadQueuedPayloadAsync(database, work.Row, cancellation), lifetime.Token);
        }
        if (body is null || lifetime.IsCancellationRequested)
        {
            return null;
        }

        var observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (observation?.CanRun(demand, clock.GetUtcNow()) == false || !lease.CanPrepare(observation))
        {
            ReleaseCapacity(lease);
            return Defer(attemptId, target.Pair, work);
        }

        var score = selected.Score;
        logger.LogInformation(
            "Ranked submission {SubmissionId} for request {RequestId}, dispatch {DispatchAttemptId} on {RouterInstanceId} " +
            "for node {NodeId} and model {ModelId}. Scan ranking took {ScanRankingDuration} and scan allocation took {ScanAllocationDuration}. " +
            "Score {RoutingScore}, age {QueueAge}, urgency {UrgencyBoost}, preferred model {PreferredModel}, cache hit {CacheHit}, " +
            "resident {IsResident}, load cost {LoadCost}, available slots {AvailableSlots}, memory pressure {MemoryPressure}, estimated context fit {EstimatedContextFit}",
            submission.Id, submission.RequestId, attemptId, scheduler.InstanceId, target.NodeId, target.ModelId,
            rankingDuration, allocationDuration, score.Total, TimeSpan.FromSeconds(score.QueueAgeSeconds), score.UrgencyBoost,
            score.PreferredModel, score.CacheHit, score.IsResident, score.LoadCost, score.AvailableSlots, score.MemoryPressure, score.EstimatedContextFit);

        var preparing = clock.GetTimestamp();
        ResidencyResult prepared;
        try
        {
            prepared = await residency.AcquireAsync(target, lifetime.Token, stoppingToken, observation?.CanonicalModel);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            LogDispatchCancellation(attemptId, submission, "preparation", clock.GetElapsedTime(preparing));
            return null;
        }
        var preparationDuration = clock.GetElapsedTime(preparing);

        observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (prepared.Status == ResidencyStatus.Deferred || !demand.FitsContext(prepared.ContextTokens) ||
            (prepared.Status == ResidencyStatus.Ready &&
                (observation?.CanRun(demand, clock.GetUtcNow()) == false ||
                 !lease.TryStart(observation, prepared.TotalSlots, prepared.BusySlots))))
        {
            prepared.Lease?.Dispose();
            ReleaseCapacity(lease);
            return Defer(attemptId, target.Pair, work, preparationDuration);
        }

        InferenceResponse response;
        TimeSpan? inferenceDuration = null;
        long? affinityVersion = null;
        var managedGeneration = 0L;
        var physicalModel = target.PhysicalModel(prepared.CanonicalModel);
        var dispatched = prepared.Status == ResidencyStatus.Ready;
        if (dispatched)
        {
            MarkerDecision marker;
            (InferenceResponse Response, TimeSpan Duration)? sent = null;
            try
            {
                using var modelPin = prepared.Lease;
                using (lifetime.Token.Register(() =>
                {
                    modelPin?.Dispose();
                    ReleaseCapacity(lease);
                }))
                {
                    marker = await MarkDispatchingAsync(work, attempt, stoppingToken);
                }
                work.Cancellation.ThrowIfCancellationRequested();
                lifetime.Token.ThrowIfCancellationRequested();
                if (marker == MarkerDecision.Confirmed)
                {
                    observation = observations.Snapshot.GetValueOrDefault(target.Pair);
                    if (observation?.CanRun(demand, clock.GetUtcNow()) == false ||
                        (observation?.CanonicalModel is { } canonical && canonical != prepared.CanonicalModel))
                    {
                        marker = MarkerDecision.Deferred;
                    }
                    else
                    {
                        managedGeneration = residency.Generation(target);
                        affinityVersion = affinity.Begin(physicalModel);
                        var request = new InferenceRequest(target.BaseUrl, prepared.CanonicalModel!, body, submission.OneShot);
                        sent = await SendInferenceAsync(work, target, request, attemptId, lifetime.Token);
                    }
                }
            }
            finally
            {
                ReleaseCapacity(lease);
            }

            if (sent is not { } result)
            {
                if (marker == MarkerDecision.Deferred)
                {
                    await RequeueUnsentAsync(work, attemptId, TimeSpan.Zero, stoppingToken);
                    return Defer(attemptId, target.Pair, work, preparationDuration);
                }
                if (marker == MarkerDecision.StorageUnavailable)
                {
                    await RecoverStorageFailureAsync(work, attemptId, null, stoppingToken);
                }
                return null;
            }
            (response, inferenceDuration) = result;
        }
        else
        {
            response = InferenceResponse.Error(502, "model_preparation_failed", "The inference model could not be prepared.");
            ReleaseCapacity(lease);
        }

        var completedAt = clock.GetUtcNow();
        attempt.CompletedAt = completedAt;
        attempt.InferenceDuration = inferenceDuration;
        var expected = dispatched ? ExecutionStatus.Dispatching : ExecutionStatus.Queued;
        var audit = dispatched ? attempt : null;
        var completion = await CommitAsync(work, attemptId, expected, response, completedAt, audit, stoppingToken);
        if (completion == DispatchCompletion.InvalidOutcome)
        {
            response = InferenceResponse.Error(502, "invalid_backend_response", "The inference backend returned an invalid response.");
            completion = await CommitAsync(work, attemptId, expected, response, completedAt, audit, stoppingToken);
        }
        if (completion == DispatchCompletion.StorageUnavailable)
        {
            response = StorageUnavailable;
            attempt.Outcome = null;
            await RecoverStorageFailureAsync(work, attemptId, expected, stoppingToken);
        }

        if (completion == DispatchCompletion.Committed)
        {
            if (response.IsSuccess)
            {
                affinity.Record(submission, physicalModel, observation?.ResidencyGeneration ?? 0, managedGeneration, affinityVersion);
            }
            logger.LogInformation(
                "Dispatch attempt {DispatchAttemptId} for {Mode} {Endpoint} request {RequestId}, submission {SubmissionId} " +
                "accepted on {AcceptingRouterInstanceId}, executed on {RouterInstanceId} for {ModelGroup}, used node {NodeId}, " +
                "model {ModelId} and backend model {BackendModel} with capabilities {RequiredCapabilities} and {InboundPayloadBytes} bytes. " +
                "Outcome {DispatchOutcome}, status {ResponseStatusCode}, queue wait {QueueWaitDuration}, preparation {ModelPreparationDuration}, " +
                "inference {InferenceDuration}, tokens {PromptTokens}/{CompletionTokens}/{TotalTokens}",
                attemptId, work.Mode, "/v1/chat/completions", submission.RequestId, submission.Id, work.Row.Owner, scheduler.InstanceId,
                work.Row.ModelGroup, target.NodeId, target.ModelId, prepared.CanonicalModel, string.Join(',', work.Row.RequiredCapabilities),
                demand.InputBytes, response.IsSuccess ? DispatchStatus.Succeeded : DispatchStatus.Failed, response.StatusCode, selectedAt - submission.AcceptedAt,
                preparationDuration, inferenceDuration,
                response.Usage?.PromptTokens, response.Usage?.CompletionTokens, response.Usage?.TotalTokens);
            work.Waiter?.Complete(response);
        }
        return null;
    }

    private async Task<(InferenceResponse Response, TimeSpan Duration)> SendInferenceAsync(
        DispatchWork work, DispatchTarget target, InferenceRequest request, Guid attemptId, CancellationToken cancellationToken)
    {
        var submission = work.Request.Submission;
        var started = clock.GetTimestamp();
        InferenceResponse response;
        try
        {
            if (work.Waiter?.ChunkWriter is { } chunks)
            {
                var outputObserved = false;
                response = await inference.StreamChatAsync(request, (chunk, cancellation) =>
                {
                    if (!outputObserved && chunk.HasOutput)
                    {
                        outputObserved = true;
                        logger.LogInformation(
                            "First output for dispatch {DispatchAttemptId}, request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                            "using node {NodeId} and model {ModelId} arrived after {FirstOutputLatency}",
                            attemptId, submission.RequestId, submission.Id, scheduler.InstanceId, target.NodeId, target.ModelId,
                            clock.GetElapsedTime(started));
                    }
                    return chunks.WriteAsync(chunk, cancellation);
                }, cancellationToken);
            }
            else
            {
                response = await inference.CompleteChatAsync(request, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogDispatchCancellation(attemptId, submission, "inference", clock.GetElapsedTime(started));
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning("Inference failed for dispatch attempt {DispatchAttemptId} ({ErrorType})", attemptId, error.GetType().Name);
            response = InferenceResponse.Error(502, "backend_unavailable", "The inference backend could not complete the request.");
        }
        return (response, clock.GetElapsedTime(started));
    }

    private void LogDispatchCancellation(Guid attemptId, QueuedSubmission submission, string stage, TimeSpan elapsed) =>
        logger.LogInformation(
            "Dispatch {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
            "was cancelled during {DispatchCancellationStage} after {DispatchStageDuration}",
            attemptId, submission.RequestId, submission.Id, scheduler.InstanceId, stage, elapsed);

    private void ReleaseCapacity(DispatchCapacity.Lease lease)
    {
        lease.Dispose();
        scheduler.Wake();
    }

    private DispatchDeferral Defer(Guid attemptId, DispatchPair pair, DispatchWork work, TimeSpan? preparationDuration = null)
    {
        var retryAt = clock.GetUtcNow() + RetryDelay;
        logger.LogInformation(
            "Deferred attempt {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
            "for node {NodeId} and model {ModelId} before inference, with preparation {ModelPreparationDuration}. " +
            "This pair can be retried at {NextAttemptAt}",
            attemptId, work.Request.Submission.RequestId, work.Request.Submission.Id, scheduler.InstanceId,
            pair.NodeId, pair.ModelId, preparationDuration, retryAt);
        return new DispatchDeferral(pair, retryAt);
    }

    private async Task<MarkerDecision> MarkDispatchingAsync(DispatchWork work, DispatchAttempt audit, CancellationToken stoppingToken)
    {
        try
        {
            await using var database = await factory.CreateDbContextAsync(stoppingToken);
            return await SubmissionStore.MarkDispatchingAsync(database, work.Row, clock.GetUtcNow(), audit, work.Cancellation, stoppingToken)
                ? MarkerDecision.Confirmed
                : MarkerDecision.Skipped;
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            LogStorageFailure("mark_dispatching", work, audit.Id, error);
            return await ReadSettledStatusAsync(work, audit.Id, stoppingToken) == ExecutionStatus.Dispatching
                ? MarkerDecision.Confirmed
                : MarkerDecision.StorageUnavailable;
        }
    }

    private async Task<DispatchCompletion> CommitAsync(DispatchWork work, Guid attemptId, ExecutionStatus expected,
        InferenceResponse response, DateTimeOffset completedAt, DispatchAttempt? audit, CancellationToken stoppingToken)
    {
        var terminal = response.IsSuccess ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
        if (audit is not null)
        {
            audit.Status = response.IsSuccess ? DispatchStatus.Succeeded : DispatchStatus.Failed;
            audit.Outcome = response.Body;
            audit.ResponseStatusCode = response.StatusCode;
        }

        try
        {
            await using var database = await factory.CreateDbContextAsync(stoppingToken);
            return await SubmissionStore.CompleteExecutionAsync(database, work.Row, expected, terminal, response.Body,
                completedAt, audit, work.Cancellation, stoppingToken);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            LogStorageFailure("complete", work, attemptId, error);
            return await ReadSettledStatusAsync(work, attemptId, stoppingToken) == terminal
                ? DispatchCompletion.Committed
                : DispatchCompletion.StorageUnavailable;
        }
    }

    private async Task<ExecutionStatus?> ReadSettledStatusAsync(DispatchWork work, Guid attemptId, CancellationToken stoppingToken)
    {
        try
        {
            await using var database = await factory.CreateDbContextAsync(stoppingToken);
            return await SubmissionStore.ReadSettledStatusAsync(database, work.Row, stoppingToken);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            LogStorageFailure("confirm", work, attemptId, error);
            return null;
        }
    }

    private async Task RecoverStorageFailureAsync(DispatchWork work, Guid attemptId, ExecutionStatus? expected,
        CancellationToken stoppingToken)
    {
        var id = work.Request.Submission.Id;
        // A connected sync caller can retry manually. Keep this submission reserved until durable reconciliation finishes.
        work.Waiter?.Complete(StorageUnavailable);
        if (expected is null && work.Mode == SubmissionMode.Asynchronous)
        {
            // No send was attempted. The previous transaction may still have committed the marker.
            await RequeueUnsentAsync(work, attemptId, RetryDelay, stoppingToken);
        }
        else
        {
            await WithDatabaseRetryAsync("store_failure", id, attemptId, (database, cancellation) =>
                SubmissionStore.CompleteExecutionAsync(database, work.Row, expected, ExecutionStatus.Failed,
                    StorageUnavailable.Body, clock.GetUtcNow(), null, CancellationToken.None, cancellation, openAudit: attemptId), stoppingToken);
        }
    }

    private Task<bool> RequeueUnsentAsync(DispatchWork work, Guid attemptId, TimeSpan delay, CancellationToken stoppingToken) =>
        WithDatabaseRetryAsync("requeue_unsent", work.Request.Submission.Id, attemptId, (database, cancellation) =>
            SubmissionStore.RequeueUnsentAsync(database, work.Row, clock.GetUtcNow(), delay, attemptId, cancellation), stoppingToken);

    private void LogStorageFailure(string operation, DispatchWork work, Guid attemptId, Exception error) =>
        logger.LogWarning(
            "Dispatch storage failed for {StorageOperation} on router instance {RouterInstanceId}, " +
            "submission {SubmissionId}, dispatch {DispatchAttemptId} ({ErrorType})",
            operation, scheduler.InstanceId, work.Row.Submission.Id, attemptId, error.GetType().Name);

    private enum MarkerDecision
    {
        Confirmed,
        Deferred,
        Skipped,
        StorageUnavailable
    }

    private readonly record struct DispatchDeferral(DispatchPair Pair, DateTimeOffset RetryAt);

    private sealed record DispatchWork(DispatchRequest Request, OutstandingSubmission Row, SynchronousWaiter? Waiter)
    {
        public SubmissionMode Mode => Row.Mode;
        public CancellationToken Cancellation => Waiter?.Cancellation ?? CancellationToken.None;
        public (DateTimeOffset AcceptedAt, Guid Id) QueueOrder => (Request.Submission.AcceptedAt, Request.Submission.Id);
    }

    private async Task<T> WithDatabaseRetryAsync<T>(
        string name, Guid submissionId, Guid? attemptId,
        Func<TokueueDbContext, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
        CancellationToken? retryCancellation = null)
    {
        // Let an active write settle so abandonment can reconcile its transaction.
        var retryToken = retryCancellation ?? cancellationToken;
        while (true)
        {
            retryToken.ThrowIfCancellationRequested();
            try
            {
                await using var database = await factory.CreateDbContextAsync(cancellationToken);
                return await operation(database, cancellationToken);
            }
            catch (Exception error) when (DispatchStore.IsStorageFailure(error))
            {
                logger.LogWarning(
                    "Dispatch storage failed for {StorageOperation} on router instance {RouterInstanceId}, " +
                    "submission {SubmissionId}, dispatch {DispatchAttemptId} ({ErrorType}). Retrying storage in {StorageRetryDelay}",
                    name, scheduler.InstanceId, submissionId, attemptId, error.GetType().Name, RetryDelay);
                await Task.Delay(RetryDelay, clock, retryToken);
            }
        }
    }
}
