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
    private readonly CacheAffinity affinity = new();
    private readonly Dictionary<Guid, Task> running = new();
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
        var due = submissions.Where(row => row.CanDispatch(scheduler.InstanceId, now) && !running.ContainsKey(row.Submission.Id)).ToArray();
        if (legacyMeasurement?.IsCompleted != false &&
            due.Where(row => row is { Mode: SubmissionMode.Asynchronous, Demand: null })
                .MinBy(row => (row.Submission.AcceptedAt, row.Submission.Id)) is { } legacy)
        {
            var id = legacy.Submission.Id;
            legacyMeasurement = Launch(id, () => MeasureLegacyAsync(id, stoppingToken), stoppingToken);
        }

        var asynchronousIds = due.Where(row => row is { Mode: SubmissionMode.Asynchronous, Demand: not null })
            .Select(row => row.Submission.Id).ToArray();
        var deferrals = asynchronousIds.Length == 0 ? [] :
            await DispatchStore.ReadRecentDeferralsAsync(database, asynchronousIds, now - RetryDelay, stoppingToken);
        var deferredBySubmission = deferrals.ToLookup(attempt => attempt.SubmissionId);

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
            var work = new DispatchWork(request, row, waiter, deferredBySubmission[submission.Id]);
            if (IsIncompatible(request, snapshot, now))
            {
                if (waiter is not null)
                {
                    _ = Launch(submission.Id, () => RefuseIncompatibleAsync(work, stoppingToken), stoppingToken);
                }
                else if (canRefuseAsynchronously && (oldestRefusal is null || work.QueueOrder.CompareTo(oldestRefusal.QueueOrder) < 0))
                {
                    oldestRefusal = work;
                }
            }
            else
            {
                requests.Add(request with { Targets = work.TargetsForRanking(now) });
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
                stoppingToken, allocation.Lease);
        }
    }

    private Task Launch(Guid id, Func<Task> execute, CancellationToken stoppingToken, DispatchCapacity.Lease? lease = null)
    {
        var work = RunAsync(execute, stoppingToken, lease);
        running.Add(id, work);
        work.GetAwaiter().OnCompleted(scheduler.Wake);
        return work;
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
        var response = InferenceResponse.Error(400, "model_not_eligible",
            "The model group has no compatible node and model for this request.", "model");
        if (await RefuseAsync(work.Request.Submission.Id, work.Mode, work.Cancellation, response,
            () => IsIncompatible(work.Request, observations.Snapshot, clock.GetUtcNow()), stoppingToken))
        {
            var request = work.Request.Submission;
            logger.LogInformation(
                "Refused request {RequestId}, submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} as {Reason}",
                request.RequestId, request.Id, scheduler.InstanceId, work.Row.ModelGroup, "model_not_eligible");
            work.Waiter?.Complete(response);
        }
    }

    private Task<bool> RefuseAsync(Guid submissionId, SubmissionMode mode, CancellationToken caller, InferenceResponse response,
        Func<bool> stillIncompatible, CancellationToken stoppingToken) =>
        WithDatabaseRetryAsync("refuse", submissionId, null, (database, cancellation) =>
            DispatchStore.RefuseQueuedAsync(database, scheduler.InstanceId, submissionId, response.Body, clock.GetUtcNow(),
                stillIncompatible, caller, cancellation, mode), stoppingToken);

    private async Task DispatchAsync(
        DispatchAllocation allocation, DispatchWork work, TimeSpan rankingDuration, TimeSpan allocationDuration,
        CancellationToken stoppingToken)
    {
        var (selected, lease) = allocation;
        var attemptId = Guid.NewGuid();
        var submission = selected.Submission;
        var target = selected.Target;
        var demand = work.Request.Demand;
        var attempt = await WithDatabaseRetryAsync("claim", submission.Id, attemptId, (database, cancellation) =>
            DispatchStore.ClaimAsync(database, new DispatchAttempt
            {
                Id = attemptId,
                SubmissionId = submission.Id,
                ExecutingInstanceId = scheduler.InstanceId,
                NodeId = target.NodeId,
                ModelId = target.ModelId,
                Status = DispatchStatus.Started,
                StartedAt = clock.GetUtcNow()
            }, work.Cancellation, cancellation, () =>
            {
                var latest = observations.Snapshot.GetValueOrDefault(target.Pair);
                var now = clock.GetUtcNow();
                return work.CanTry(target.Pair, now) && latest?.CanRun(demand, now) != false && lease.CanPrepare(latest);
            }, work.Mode),
            stoppingToken);

        if (attempt is null || work.Cancellation.IsCancellationRequested)
        {
            return;
        }

        var body = await WithDatabaseRetryAsync("read_payload", submission.Id, attemptId, (database, cancellation) =>
            work.Cancellation.IsCancellationRequested
                ? Task.FromResult<string?>(null)
                : DispatchStore.ReadPayloadAsync(database, attempt, cancellation, work.Mode), stoppingToken);
        if (body is null || work.Cancellation.IsCancellationRequested)
        {
            return;
        }

        var observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (observation?.CanRun(demand, clock.GetUtcNow()) == false || !lease.CanPrepare(observation))
        {
            ReleaseCapacity(lease);
            await DeferAsync(attempt, work, stoppingToken);
            return;
        }

        var score = selected.Score;
        logger.LogInformation(
            "Ranked submission {SubmissionId} for request {RequestId}, dispatch {DispatchAttemptId} on {RouterInstanceId} " +
            "for node {NodeId} and model {ModelId}. Scan ranking took {ScanRankingDuration} and scan allocation took {ScanAllocationDuration}. " +
            "Score {RoutingScore}, age {QueueAge}, urgency {UrgencyBoost}, preferred model {PreferredModel}, cache hit {CacheHit}, " +
            "resident {IsResident}, load cost {LoadCost}, available slots {AvailableSlots}, memory pressure {MemoryPressure}, estimated context fit {EstimatedContextFit}",
            submission.Id, submission.RequestId, attempt.Id, scheduler.InstanceId, target.NodeId, target.ModelId,
            rankingDuration, allocationDuration, score.Total, TimeSpan.FromSeconds(score.QueueAgeSeconds), score.UrgencyBoost,
            score.PreferredModel, score.CacheHit, score.IsResident, score.LoadCost, score.AvailableSlots, score.MemoryPressure, score.EstimatedContextFit);

        using var dispatchScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["RequestId"] = submission.RequestId,
            ["SubmissionId"] = submission.Id,
            ["RouterInstanceId"] = scheduler.InstanceId,
            ["DispatchAttemptId"] = attempt.Id
        });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(work.Cancellation, stoppingToken);
        var preparing = clock.GetTimestamp();
        ResidencyResult prepared;
        try
        {
            prepared = await residency.AcquireAsync(target, lifetime.Token, stoppingToken, observation?.CanonicalModel);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            LogDispatchCancellation("preparation", clock.GetElapsedTime(preparing));
            return;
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
            await DeferAsync(attempt, work, stoppingToken, preparationDuration);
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
            var started = clock.GetTimestamp();
            try
            {
                using var modelPin = prepared.Lease;
                lifetime.Token.ThrowIfCancellationRequested();
                var request = new InferenceRequest(target.BaseUrl, prepared.CanonicalModel!, body, submission.OneShot);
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
                                attempt.Id, submission.RequestId, submission.Id, scheduler.InstanceId, attempt.NodeId, attempt.ModelId,
                                clock.GetElapsedTime(started));
                        }
                        return chunks.WriteAsync(chunk, cancellation);
                    }, lifetime.Token);
                }
                else
                {
                    response = await inference.CompleteChatAsync(request, lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                LogDispatchCancellation("inference", clock.GetElapsedTime(started));
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning("Inference failed for dispatch attempt {DispatchAttemptId} ({ErrorType})", attemptId, error.GetType().Name);
                response = InferenceResponse.Error(502, "backend_unavailable", "The inference backend could not complete the request.");
            }
            finally
            {
                attempt.InferenceDuration = clock.GetElapsedTime(started);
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

        var completion = await CommitAsync(attempt, work, stoppingToken);
        if (completion == DispatchCompletion.InvalidOutcome)
        {
            response = InferenceResponse.Error(502, "invalid_backend_response", "The inference backend returned an invalid response.");
            SetOutcome(attempt, response);
            completion = await CommitAsync(attempt, work, stoppingToken);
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
                attempt.Id, work.Mode, "/v1/chat/completions", submission.RequestId, submission.Id, work.Row.Owner, scheduler.InstanceId,
                work.Row.ModelGroup, attempt.NodeId, attempt.ModelId, prepared.CanonicalModel, string.Join(',', work.Row.RequiredCapabilities),
                demand.InputBytes, attempt.Status, response.StatusCode, attempt.StartedAt - submission.AcceptedAt,
                preparationDuration, attempt.InferenceDuration,
                response.Usage?.PromptTokens, response.Usage?.CompletionTokens, response.Usage?.TotalTokens);
            work.Waiter?.Complete(response);
        }

        void LogDispatchCancellation(string stage, TimeSpan elapsed) =>
            logger.LogInformation(
                "Dispatch {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                "was cancelled during {DispatchCancellationStage} after {DispatchStageDuration}",
                attempt.Id, submission.RequestId, submission.Id, scheduler.InstanceId, stage, elapsed);
    }

    private void ReleaseCapacity(DispatchCapacity.Lease lease)
    {
        lease.Dispose();
        scheduler.Wake();
    }

    private async Task DeferAsync(
        DispatchAttempt attempt, DispatchWork work, CancellationToken stoppingToken, TimeSpan? preparationDuration = null)
    {
        var deferredAt = clock.GetUtcNow();
        var retryAt = deferredAt + RetryDelay;
        var pair = new DispatchPair(attempt.NodeId, attempt.ModelId);
        work.Waiter?.DeferPair(pair, retryAt);
        var snapshot = observations.Snapshot;
        var alternate = work.TargetsForRanking(deferredAt).Any(target => target.Pair != pair &&
            snapshot.GetValueOrDefault(target.Pair)?.CanRun(work.Request.Demand, deferredAt) != false);
        var next = alternate ? deferredAt : retryAt;
        if (await WithDatabaseRetryAsync("defer", attempt.SubmissionId, attempt.Id, (database, cancellation) =>
            DispatchStore.DeferAsync(database, attempt, deferredAt, next, work.Cancellation, cancellation, work.Mode),
            stoppingToken))
        {
            logger.LogInformation(
                "Deferred attempt {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} " +
                "on {RouterInstanceId} before inference, with preparation {ModelPreparationDuration}. Next attempt {NextAttemptAt}",
                attempt.Id, work.Request.Submission.RequestId, attempt.SubmissionId, scheduler.InstanceId,
                preparationDuration, next);
            scheduler.Wake();
        }
    }

    private static void SetOutcome(DispatchAttempt attempt, InferenceResponse response)
    {
        attempt.Status = response.IsSuccess ? DispatchStatus.Succeeded : DispatchStatus.Failed;
        attempt.Outcome = response.Body;
        attempt.ResponseStatusCode = response.StatusCode;
    }

    private Task<DispatchCompletion> CommitAsync(DispatchAttempt attempt, DispatchWork work, CancellationToken stoppingToken) =>
        WithDatabaseRetryAsync("complete", attempt.SubmissionId, attempt.Id, (database, cancellation) =>
            DispatchStore.CompleteAsync(database, attempt, work.Cancellation, cancellation, work.Mode), stoppingToken);

    private sealed record DispatchWork(
        DispatchRequest Request, OutstandingSubmission Row, SynchronousWaiter? Waiter, IEnumerable<RecentDispatchDeferral> Deferrals)
    {
        public SubmissionMode Mode => Row.Mode;
        public CancellationToken Cancellation => Waiter?.Cancellation ?? CancellationToken.None;
        public (DateTimeOffset AcceptedAt, Guid Id) QueueOrder => (Request.Submission.AcceptedAt, Request.Submission.Id);

        public bool CanTry(DispatchPair pair, DateTimeOffset now) => Waiter?.CanTry(pair, now) ??
            !Deferrals.Any(attempt => new DispatchPair(attempt.NodeId, attempt.ModelId) == pair && attempt.CompletedAt > now - RetryDelay);

        public IReadOnlyList<DispatchTarget> TargetsForRanking(DateTimeOffset now) =>
            Waiter?.TargetsForRanking(now) ?? Request.Targets.Where(target => CanTry(target.Pair, now)).ToArray();
    }

    private async Task<T> WithDatabaseRetryAsync<T>(
        string name, Guid submissionId, Guid? attemptId,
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
                logger.LogWarning(
                    "Dispatch storage failed for {StorageOperation} on router instance {RouterInstanceId}, " +
                    "submission {SubmissionId}, dispatch {DispatchAttemptId} ({ErrorType}). Retrying storage in {StorageRetryDelay}",
                    name, scheduler.InstanceId, submissionId, attemptId, error.GetType().Name, RetryDelay);
                await Task.Delay(RetryDelay, clock, cancellationToken);
            }
        }
    }
}
