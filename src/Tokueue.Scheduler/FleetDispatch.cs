using System.Collections.Concurrent;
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
    CallValidator validator,
    DispatchObservations observations,
    ModelResidency residency,
    DispatchCapacity capacity,
    DispatchStatus status,
    IAsynchronousRouting asynchronousRouting,
    TimeProvider clock,
    ILogger<FleetDispatch> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly InferenceResponse RevisionUnavailable = InferenceResponse.Error(503, "model_unavailable",
        "The requested revision is no longer available.", "model");
    private static readonly InferenceResponse StorageUnavailable = InferenceResponse.Error(503, "storage_unavailable",
        "The router could not confirm durable inference state. You can submit a new request.");
    private readonly CacheAffinity affinity = new();
    private readonly Dictionary<Guid, (Task<DispatchDeferral?> Task, DispatchCapacity.Lease? Lease)> reserved = new();
    private sealed record RequestApproval(string Url, bool AllowWithoutVerification, string Model, string? Revision);
    private readonly ConcurrentDictionary<Guid, RequestApproval> approvals = new();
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
                // Release a deferred attempt's slot in the same scan that makes its submission eligible again.
                foreach (var (id, (task, lease)) in reserved.Where(job => job.Value.Task.IsCompleted).ToArray())
                {
                    if (await task is { } deferral)
                    {
                        deferrals.Add(id, deferral.Pair, deferral.RetryAt);
                    }
                    reserved.Remove(id);
                    lease?.Dispose();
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
                await Task.WhenAll(reserved.Values.Select(work => work.Task).Append<Task>(periodicWake));
            }
            finally
            {
                foreach (var (_, lease) in reserved.Values)
                {
                    lease?.Dispose();
                }
                await residency.DrainAsync();
            }
        }
    }

    private async Task DispatchQueuedAsync(CancellationToken stoppingToken)
    {
        await using var database = await factory.CreateDbContextAsync(stoppingToken);
        var submissions = await DispatchStore.ReadOutstandingAsync(database, stoppingToken);
        if (!approvals.IsEmpty)
        {
            var queued = submissions.Where(row => row.Status == ExecutionStatus.Queued)
                .Select(row => row.Submission.Id).ToHashSet();
            foreach (var id in approvals.Keys)
                if (!queued.Contains(id)) approvals.TryRemove(id, out _);
        }
        var frame = observations.Current;
        var snapshot = frame.Observations;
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
        var forecast = new List<ForecastWork>();
        var forecastTruncated = false;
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
            var targets = frame.Routes!.EnumerateTargets(row.ModelGroup, row.RequiredCapabilities, demand);
            if (targets.Count == 0 && frame.AwaitingDiscovery(row.ModelGroup)) continue;
            var request = new DispatchRequest(waiter is null ? submission : submission with { PromptCacheKey = waiter.PromptCacheKey }, targets, demand);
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
                var available = request with { Targets = deferrals.AvailableTargets(submission.Id, targets) };
                requests.Add(available);
                AddForecast(request, now);
                workBySubmission.Add(submission.Id, work);
            }
        }

        if (oldestRefusal is { } refusal)
        {
            asynchronousRefusal = Launch(refusal.Request.Submission.Id,
                () => RefuseIncompatibleAsync(refusal, stoppingToken), stoppingToken);
        }

        foreach (var row in submissions.Where(row => row.Status == ExecutionStatus.Queued && row.NextAttemptAt > now &&
                     !reserved.ContainsKey(row.Submission.Id) && row.Mode == SubmissionMode.Asynchronous && row.Demand.HasValue))
        {
            var demand = row.Demand!.Value;
            var targets = frame.Routes!.EnumerateTargets(row.ModelGroup, row.RequiredCapabilities, demand);
            AddForecast(new DispatchRequest(row.Submission, targets, demand), row.NextAttemptAt!.Value);
        }

        void AddForecast(DispatchRequest request, DateTimeOffset eligibleAt)
        {
            if (forecast.Count >= DispatchStatus.ForecastQueueLimit)
            {
                forecastTruncated = true;
                return;
            }
            forecast.Add(new ForecastWork(request, eligibleAt, deferrals.Snapshot(request.Submission.Id, request.Targets)));
        }

        var rankingStarted = clock.GetTimestamp();
        var ranked = DispatchRanking.Rank(requests, snapshot, affinity, now, residency.RecentLoadTime, residency.Generation);
        var rankingDuration = clock.GetElapsedTime(rankingStarted);
        var allocationStarted = clock.GetTimestamp();
        var allocations = capacity.Allocate(ranked, snapshot);
        var allocationDuration = clock.GetElapsedTime(allocationStarted);
        status.Publish(now, forecast, forecastTruncated, affinity,
            forecast.SelectMany(item => item.Request.Targets).DistinctBy(target => target.PhysicalNode)
                .ToDictionary(target => target.PhysicalNode, residency.Generation));
        foreach (var allocation in allocations)
        {
            var id = allocation.Dispatch.Submission.Id;
            var work = workBySubmission[id];
            status.Assign(work.Row, allocation.Dispatch.Target, work.Request.Demand, clock.GetUtcNow());
            _ = Launch(id, async () =>
            {
                try
                {
                    return await DispatchAsync(allocation, work, rankingDuration, allocationDuration, stoppingToken);
                }
                finally
                {
                    status.Finish(id);
                }
            }, stoppingToken, work.Cancellation, allocation.Lease);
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
        var work = RunAsync(start.Task, execute, stoppingToken, caller);
        reserved.Add(id, (work, lease));
        work.GetAwaiter().OnCompleted(scheduler.Wake);
        start.SetResult();
        return work;
    }

    private static async Task<DispatchDeferral?> RunAsync(Task start, Func<Task<DispatchDeferral?>> execute,
        CancellationToken stoppingToken, CancellationToken caller)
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
        var reason = observations.Current.Refusal(work.Row.ModelGroup, work.Row.RequiredCapabilities,
            work.Request.Demand, clock.GetUtcNow());
        var response = InferenceResponse.Error(400, reason.Code, reason.Message, "model");
        if (await RefuseAsync(work.Request.Submission.Id, work.Mode, work.Cancellation, response,
            () =>
            {
                var current = observations.Current;
                var targets = current.Routes!.EnumerateTargets(work.Row.ModelGroup, work.Row.RequiredCapabilities, work.Request.Demand);
                return !current.AwaitingDiscovery(work.Row.ModelGroup) &&
                    IsIncompatible(work.Request with { Targets = targets }, current.Observations, clock.GetUtcNow());
            }, stoppingToken, lifetime.Token))
        {
            var request = work.Request.Submission;
            logger.LogInformation(
                "Refused request {RequestId}, submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} as {Reason}",
                request.RequestId, request.Id, scheduler.InstanceId, work.Row.ModelGroup, reason.Code);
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

        string? body;
        using (lifetime.Token.Register(() => ReleaseCapacity(lease)))
        {
            if (work.Waiter is { } waiter)
            {
                // Check ownership and state before any model-control I/O. Only async payloads live in PostgreSQL.
                var queued = await WithDatabaseRetryAsync("check_queued", submission.Id, attemptId, (database, cancellation) =>
                    SubmissionStore.IsQueuedAsync(database, work.Row, cancellation), lifetime.Token);
                body = queued ? waiter.RequestBody : null;
            }
            else
            {
                body = await WithDatabaseRetryAsync("read_payload", submission.Id, attemptId, (database, cancellation) =>
                    SubmissionStore.ReadQueuedPayloadAsync(database, work.Row, cancellation), lifetime.Token);
            }
        }
        if (body is null || lifetime.IsCancellationRequested)
        {
            return null;
        }

        // Sparse publishers omit unmeasured static routes. A withdrawn
        // automatic route must never receive this fallback.
        bool Blocked(DispatchObservation? value) =>
            value is null ? target.Revision != null : !value.CanRun(demand, clock.GetUtcNow());
        var observation = observations.Snapshot.GetValueOrDefault(target.Pair);
        if (Blocked(observation) || !lease.CanPrepare(observation))
        {
            return Defer(attemptId, target.Pair, work, observation);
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
        var preparingAt = clock.GetUtcNow();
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
        var ready = prepared.Status == ResidencyStatus.Ready;
        if (prepared.Status == ResidencyStatus.Deferred || !demand.FitsContext(prepared.ContextTokens) ||
            (ready && Blocked(observation)))
        {
            prepared.Lease?.Dispose();
            return Defer(attemptId, target.Pair, work, observation, preparationDuration);
        }

        // A check may outlast the slot or model observation. Release both, then let the scheduler
        // rank the still-queued submission again. An approval only applies to this exact request and model.
        InferenceResponse? rejection = null;
        if (ready && work.Row.RequestValidator is { } before)
        {
            var check = new RequestApproval(before, work.Row.AllowWithoutVerification,
                prepared.CanonicalModel!, target.Revision ?? prepared.Revision);
            if (!approvals.TryRemove(submission.Id, out var approved) || approved != check)
            {
                prepared.Lease?.Dispose();
                ReleaseCapacity(lease);
                status.Finish(submission.Id);
                rejection = await validator.CheckAsync(before, check.AllowWithoutVerification, submission,
                    check.Model, body, "application/json", lifetime.Token);
                if (rejection is null && target.Revision != null && !observations.Snapshot.ContainsKey(target.Pair))
                    rejection = RevisionUnavailable;
                if (rejection is null)
                {
                    approvals[submission.Id] = check;
                    return null;
                }
            }
        }

        InferenceResponse response;
        StatusExecutionResult? measurement = null;
        long? affinityVersion = null;
        var managedGeneration = 0L;
        var physicalModel = target.PhysicalModel(prepared.CanonicalModel);
        var dispatched = ready && rejection is null;
        if (dispatched)
        {
            if (!lease.TryStart(observation, prepared.TotalSlots, prepared.BusySlots))
            {
                prepared.Lease?.Dispose();
                return Defer(attemptId, target.Pair, work, observation, preparationDuration);
            }
            var marker = MarkerDecision.Skipped;
            (InferenceResponse Response, StatusExecutionResult Measurement)? sent = null;
            try
            {
                using var modelPin = prepared.Lease;
                using (lifetime.Token.Register(() =>
                {
                    modelPin?.Dispose();
                    ReleaseCapacity(lease);
                }))
                {
                    marker = await MarkDispatchingAsync(work, attemptId, target, stoppingToken);
                }
                work.Cancellation.ThrowIfCancellationRequested();
                lifetime.Token.ThrowIfCancellationRequested();
                if (marker == MarkerDecision.Confirmed)
                {
                    observation = observations.Snapshot.GetValueOrDefault(target.Pair);
                    if (Blocked(observation) ||
                        (observation?.CanonicalModel is { } canonical && canonical != prepared.CanonicalModel))
                    {
                        marker = MarkerDecision.Deferred;
                    }
                    else
                    {
                        managedGeneration = residency.Generation(target);
                        affinityVersion = affinity.Begin(physicalModel);
                        var request = new InferenceRequest(target.BaseUrl, prepared.CanonicalModel!, body, submission.OneShot)
                            { Revision = target.Revision ?? prepared.Revision };
                        PilotTelemetry.Dispatch(submission.RequestId, submission.AcceptedAt, selectedAt,
                            preparingAt, preparationDuration);
                        sent = await SendInferenceAsync(work, target, request, attemptId, lifetime.Token);
                    }
                }
            }
            finally
            {
                if (marker != MarkerDecision.Deferred)
                {
                    ReleaseCapacity(lease);
                }
            }

            if (sent is not { } result)
            {
                if (marker == MarkerDecision.Deferred)
                {
                    await RequeueUnsentAsync(work, attemptId, TimeSpan.Zero, stoppingToken);
                    return Defer(attemptId, target.Pair, work, observation, preparationDuration);
                }
                if (marker == MarkerDecision.StorageUnavailable)
                {
                    await RecoverStorageFailureAsync(work, attemptId, null, stoppingToken);
                }
                return null;
            }
            (response, measurement) = result;
        }
        else if (rejection is not null)
        {
            response = rejection;
        }
        else
        {
            response = InferenceResponse.Error(502, "model_preparation_failed", "The inference model could not be prepared.");
            ReleaseCapacity(lease);
        }

        status.Finish(submission.Id, measurement);
        var backendUsage = response.Usage;
        if (dispatched && work.Row.ResponseValidator is { } after)
        {
            response = await validator.CheckAsync(after, work.Row.AllowWithoutVerification, submission,
                prepared.CanonicalModel!, response.Body, response.ContentType, lifetime.Token) ?? response;
        }
        var completedAt = clock.GetUtcNow();
        var expected = dispatched ? ExecutionStatus.Dispatching : ExecutionStatus.Queued;
        var completion = await CommitAsync(work, attemptId, expected, response, completedAt, measurement, stoppingToken);
        if (completion == DispatchCompletion.InvalidOutcome)
        {
            response = InferenceResponse.Error(502, "invalid_backend_response", "The inference backend returned an invalid response.");
            completion = await CommitAsync(work, attemptId, expected, response, completedAt,
                measurement is null ? null : measurement with { OutputTokens = null, DecodeTokensPerSecond = null }, stoppingToken);
        }
        if (completion == DispatchCompletion.StorageUnavailable)
        {
            response = StorageUnavailable;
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
                work.Row.ModelGroup, target.NodeId, target.ModelId, RouterDiscovery.DisplayName(target.BackendModel), string.Join(',', work.Row.RequiredCapabilities),
                demand.InputBytes, response.IsSuccess ? ExecutionStatus.Succeeded : ExecutionStatus.Failed, response.StatusCode, selectedAt - submission.AcceptedAt,
                preparationDuration, measurement is { } measured ? TimeSpan.FromSeconds(measured.ExecutionSeconds) : (TimeSpan?)null,
                backendUsage?.PromptTokens, backendUsage?.CompletionTokens, backendUsage?.TotalTokens);
            work.Waiter?.Complete(response);
        }
        return null;
    }

    private async Task<(InferenceResponse Response, StatusExecutionResult Measurement)> SendInferenceAsync(
        DispatchWork work, DispatchTarget target, InferenceRequest request, Guid attemptId, CancellationToken cancellationToken)
    {
        var submission = work.Request.Submission;
        var started = clock.GetTimestamp();
        var dispatchedAt = clock.GetUtcNow();
        using var backend = PilotTelemetry.Inference(submission.RequestId);
        status.Start(submission.Id, dispatchedAt);
        if (work.Waiter is { } waiter) waiter.Timing = new(dispatchedAt);
        double? firstTokenSeconds = null;
        InferenceResponse response;
        try
        {
            if (target.Revision != null &&
                observations.Snapshot.GetValueOrDefault(target.Pair)?.CanRun(work.Request.Demand, clock.GetUtcNow()) != true)
            {
                response = RevisionUnavailable;
            }
            else if (work.Waiter?.ChunkWriter is { } chunks)
            {
                var buffer = work.Row.ResponseValidator is null ? null : new System.Text.StringBuilder();
                response = await inference.StreamChatAsync(request, (chunk, cancellation) =>
                {
                    if (firstTokenSeconds is null && chunk.HasOutput)
                    {
                        firstTokenSeconds = clock.GetElapsedTime(started).TotalSeconds;
                        work.Waiter.Timing = new(dispatchedAt, firstTokenSeconds);
                        status.FirstToken(submission.Id, firstTokenSeconds.Value);
                        logger.LogInformation(
                            "First output for dispatch {DispatchAttemptId}, request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                            "using node {NodeId} and model {ModelId} arrived after {FirstOutputLatency}",
                            attemptId, submission.RequestId, submission.Id, scheduler.InstanceId, target.NodeId, target.ModelId,
                            clock.GetElapsedTime(started));
                    }
                    if (buffer is null) return chunks.WriteAsync(chunk, cancellation);
                    buffer.Append(CallValidator.Event(chunk.Body));
                    if (buffer.Length > 32 * 1024 * 1024) throw new InvalidDataException();
                    return ValueTask.CompletedTask;
                }, cancellationToken);
                if (response.IsSuccess && buffer is { Length: > 0 })
                {
                    buffer.Append(CallValidator.Event("[DONE]"));
                    response = response with { Body = buffer.ToString(), ContentType = "text/event-stream" };
                }
            }
            else
            {
                response = await inference.CompleteChatAsync(request, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            PilotTelemetry.Cancel(backend);
            LogDispatchCancellation(attemptId, submission, "inference", clock.GetElapsedTime(started));
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning("Inference failed for dispatch attempt {DispatchAttemptId} ({ErrorType})", attemptId, error.GetType().Name);
            response = InferenceResponse.Error(502, "backend_unavailable", "The inference backend could not complete the request.");
        }
        var seconds = clock.GetElapsedTime(started).TotalSeconds;
        PilotTelemetry.Complete(backend, response, seconds, firstTokenSeconds);
        return (response, new StatusExecutionResult(attemptId, dispatchedAt, dispatchedAt.AddSeconds(seconds),
            Math.Max(0, (dispatchedAt - submission.AcceptedAt).TotalSeconds), seconds, firstTokenSeconds,
            response.IsSuccess && response.Usage?.CompletionTokens is >= 0 ? response.Usage.CompletionTokens : null,
            response.IsSuccess && response.DecodeTokensPerSecond is > 0 and < double.PositiveInfinity
                ? response.DecodeTokensPerSecond : null));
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

    private DispatchDeferral Defer(Guid attemptId, DispatchPair pair, DispatchWork work,
        DispatchObservation? observation, TimeSpan? preparationDuration = null)
    {
        var now = clock.GetUtcNow();
        // Ranking already excludes a blocked target until the fleet observation makes it runnable.
        var retryAt = observation?.CanRun(work.Request.Demand, now) == false ? now : now + RetryDelay;
        logger.LogInformation(
            "Deferred attempt {DispatchAttemptId} for request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
            "for node {NodeId} and model {ModelId} before inference, with preparation {ModelPreparationDuration}. " +
            "This pair can be retried at {NextAttemptAt}",
            attemptId, work.Request.Submission.RequestId, work.Request.Submission.Id, scheduler.InstanceId,
            pair.NodeId, pair.ModelId, preparationDuration, retryAt);
        return new DispatchDeferral(pair, retryAt);
    }

    private async Task<MarkerDecision> MarkDispatchingAsync(DispatchWork work, Guid attemptId, DispatchTarget target, CancellationToken stoppingToken)
    {
        try
        {
            await using var database = await factory.CreateDbContextAsync(stoppingToken);
            var now = clock.GetUtcNow();
            var measurement = new StatusExecution
            {
                ApiKeyId = work.Row.Submission.ApiKeyId, Id = attemptId, AssignedAt = now, Rig = StatusLabel.Routing(target.NodeId, "rig"),
                Model = StatusLabel.Routing(target.ModelId, "model"), ModelGroup = StatusLabel.Routing(work.Row.ModelGroup, "group"),
                Mode = work.Mode, LatencyClass = work.Row.Submission.ExpectedLatency
            };
            return await SubmissionStore.MarkDispatchingAsync(database, work.Row, now, work.Cancellation, stoppingToken, measurement)
                ? MarkerDecision.Confirmed
                : MarkerDecision.Skipped;
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            LogStorageFailure("mark_dispatching", work, attemptId, error);
            return await ReadSettledStatusAsync(work, attemptId, stoppingToken) == ExecutionStatus.Dispatching
                ? MarkerDecision.Confirmed
                : MarkerDecision.StorageUnavailable;
        }
    }

    private async Task<DispatchCompletion> CommitAsync(DispatchWork work, Guid attemptId, ExecutionStatus expected,
        InferenceResponse response, DateTimeOffset completedAt, StatusExecutionResult? measurement, CancellationToken stoppingToken)
    {
        var terminal = response.IsSuccess ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
        try
        {
            await using var database = await factory.CreateDbContextAsync(stoppingToken);
            return await SubmissionStore.CompleteExecutionAsync(database, work.Row, expected, terminal, response.Body,
                completedAt, work.Cancellation, stoppingToken, measurement,
                response.RawBody is null ? null : new ValidatorRejection(response.StatusCode, response.ContentType, response.RawBody));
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
                    StorageUnavailable.Body, clock.GetUtcNow(), CancellationToken.None, cancellation), stoppingToken);
        }
    }

    private Task<bool> RequeueUnsentAsync(DispatchWork work, Guid attemptId, TimeSpan delay, CancellationToken stoppingToken) =>
        WithDatabaseRetryAsync("requeue_unsent", work.Request.Submission.Id, attemptId, (database, cancellation) =>
            SubmissionStore.RequeueUnsentAsync(database, work.Row, clock.GetUtcNow(), delay, cancellation, attemptId), stoppingToken);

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
