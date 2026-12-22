using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Tokueue.InferenceClient;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Scheduler;

public sealed record ResidencyNodePolicy(Uri BaseUrl, int? MemoryBudgetMiB, IReadOnlyDictionary<string, int?> EstimatedMemoryMiB)
{
    public TimeSpan? MemoryMaxAge { get; init; }
    public Func<MachineModel, bool>? Published { get; init; }
}

public sealed record ResidencyOptions(TimeSpan PreparationTimeout, TimeSpan PollInterval, TimeSpan LoadSampleMaxAge)
{
    public TimeSpan IdleCheckInterval { get; init; } = TimeSpan.FromMinutes(15);
}

public enum ResidencyStatus
{
    Ready,
    Deferred,
    Failed
}

public sealed record ResidencyResult(
    ResidencyStatus Status, IDisposable? Lease = null, int? ContextTokens = null,
    int? TotalSlots = null, int? BusySlots = null, string? CanonicalModel = null, string? Revision = null);

public sealed partial class ModelResidency(
    IInferenceMachineClient machine,
    IReadOnlyList<ResidencyNodePolicy> policies,
    ResidencyOptions options,
    TimeProvider clock,
    ILogger<ModelResidency> logger,
    DispatchCapacity? capacity = null,
    Action<StatusLoad>? observeLoad = null)
{
    private readonly FrozenDictionary<string, Node> nodes = policies.GroupBy(policy => DispatchTarget.PhysicalNodeKey(policy.BaseUrl))
        .ToFrozenDictionary(group => group.Key, group => new Node(
            group.Select(policy => policy.MemoryBudgetMiB).Min(),
            group.Min(policy => policy.MemoryMaxAge), clock.GetUtcNow(),
            model => group.Any(policy => policy.Published?.Invoke(model) == true),
            group.SelectMany(policy => policy.EstimatedMemoryMiB)
                .GroupBy(model => model.Key, StringComparer.Ordinal)
                .ToFrozenDictionary(model => model.Key, model => model.Max(entry => entry.Value), StringComparer.Ordinal)));

    public async Task<ResidencyResult> AcquireAsync(
        DispatchTarget target, CancellationToken callerCancellation, CancellationToken stoppingToken, string? expectedModel = null)
    {
        callerCancellation.ThrowIfCancellationRequested();
        stoppingToken.ThrowIfCancellationRequested();
        if (!nodes.TryGetValue(target.PhysicalNode, out var node))
        {
            return new(ResidencyStatus.Failed);
        }

        var key = expectedModel ?? target.BackendModel;
        var (flight, start, pin) = node.Join(key);
        if (start)
        {
            _ = RunPreparationAsync(node, target, key, expectedModel, flight, stoppingToken);
        }

        try
        {
            var result = await flight.Task.WaitAsync(callerCancellation);
            callerCancellation.ThrowIfCancellationRequested();
            if (result.Status == ResidencyStatus.Ready)
            {
                if (FindModel(result.Observation!, target.BackendModel) is not { } actual ||
                    actual.Id != result.CanonicalModel || !node.Matches(target, result.Observation!, actual))
                {
                    pin.Dispose();
                    return new(ResidencyStatus.Deferred);
                }
                var profile = node.MemoryMaxAge.HasValue ? actual.Profile : null;
                var context = profile == null ? result.ContextTokens : Math.Min(profile.Context, result.ContextTokens ?? int.MaxValue);
                return new(result.Status, pin, context, result.TotalSlots, result.BusySlots, result.CanonicalModel, profile?.Revision);
            }

            pin.Dispose();
            return new(result.Status);
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    public TimeSpan? RecentLoadTime(DispatchTarget target) =>
        nodes.TryGetValue(target.PhysicalNode, out var node)
            ? node.RecentLoadTime(target.BackendModel, clock, options.LoadSampleMaxAge)
            : null;

    public long Generation(DispatchTarget target) =>
        nodes.TryGetValue(target.PhysicalNode, out var node) ? node.Generation : 0;

    public Task DrainAsync() => Task.WhenAll(nodes.Values.SelectMany(node => node.ActivePreparations()));

    private async Task RunPreparationAsync(
        Node node, DispatchTarget target, string key, string? expectedModel,
        TaskCompletionSource<Preparation> flight, CancellationToken stoppingToken)
    {
        using var limit = new CancellationTokenSource(options.PreparationTimeout, clock);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, stoppingToken);
        var token = preparation.Token;
        var result = Preparation.Deferred;
        var entered = false;
        try
        {
            await node.Management.WaitAsync(token);
            entered = true;
            if (node.HasInterest(key))
            {
                result = await PrepareAsync(node, target, key, expectedModel, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (entered && !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Model preparation timed out for node {NodeId} model {ModelId}",
                    target.NodeId, target.ModelId);
                if (node.PendingChange is { Kind: ChangeKind.Load, QuarantinedAt: null })
                {
                    result = Preparation.Failed;
                }
            }
        }
        catch (Exception error)
        {
            logger.LogWarning("Model preparation failed for node {NodeId} model {ModelId} ({ErrorType})",
                target.NodeId, target.ModelId, error.GetType().Name);
            result = Preparation.Failed;
        }
        finally
        {
            if (entered)
            {
                QuarantinePendingChange(node);
            }
            node.Finish(key, flight, result);
            if (entered)
            {
                node.Management.Release();
            }
        }
    }

    private void QuarantinePendingChange(Node node)
    {
        if (node.PendingChange is { QuarantinedAt: null } unresolved)
        {
            node.PendingChange = unresolved with { QuarantinedAt = clock.GetTimestamp() };
        }
    }

    private async Task<Preparation> PrepareAsync(
        Node node, DispatchTarget target, string key, string? expectedModel, CancellationToken token)
    {
        var observation = await machine.ObserveAsync(target.BaseUrl, token);
        while (node.HasInterest(key))
        {
            ReconcilePendingChange(node, observation);
            var model = FindModel(observation, target.BackendModel);
            if (model is null || !node.Matches(target, observation, model) || (expectedModel is not null && model.Id != expectedModel) ||
                node.PendingChange is { Kind: ChangeKind.Unload } unloading && model.Id == unloading.ModelId)
            {
                return Preparation.Deferred;
            }
            if (IsReady(model))
            {
                return ReadyToLease(model, observation);
            }
            if (observation.Mode != MachineMode.Router)
            {
                return Preparation.Deferred;
            }
            if (model.Residency == MachineResidency.Loading)
            {
                return await WaitForLoadAsync(node, target, model.Id, null, token);
            }
            if (node.PendingChange is not null || !CanStartCold(model))
            {
                return Preparation.Deferred;
            }

            var plan = PlanEvictions(node, target.BaseUrl, observation, model);
            if (plan.Status != ResidencyStatus.Ready)
            {
                return new(plan.Status);
            }
            if (plan.Evict.Count == 0)
            {
                return node.HasInterest(key)
                    ? await LoadAsync(node, target, model, token)
                    : Preparation.Deferred;
            }

            var victim = plan.Evict[0];
            using var eviction = capacity?.TryBeginEviction(target.BaseUrl, victim.Id);
            if (!node.HasInterest(key) || node.IsPinned(victim) ||
                (capacity is not null && eviction is null) ||
                await EvictAsync(node, target, victim.Id, token) is not { } latest)
            {
                return Preparation.Deferred;
            }
            observation = latest;
        }
        return Preparation.Deferred;
    }

    private async Task<Preparation> LoadAsync(
        Node node, DispatchTarget target, MachineModel model, CancellationToken token, Func<bool>? stillInterested = null)
    {
        token.ThrowIfCancellationRequested();
        var started = clock.GetTimestamp();
        node.BeginChange(new(model.Id, ChangeKind.Load, model.Residency));
        bool Allow(MachineObservation scan) => FindModel(scan, target.BackendModel) is { } current &&
            current.Id == model.Id && node.Matches(target, scan, current) &&
            (stillInterested?.Invoke() ?? node.IsPinned(current)) &&
            PlanEvictions(node, target.BaseUrl, scan, current) is { Status: ResidencyStatus.Ready, Evict.Count: 0 };
        var result = node.MemoryMaxAge.HasValue && machine is IGuardedMachineClient guarded
            ? await guarded.LoadModelAsync(target.BaseUrl, model.Id, Allow, token)
            : await machine.LoadModelAsync(target.BaseUrl, model.Id, token);
        node.RequireSampleAfter = clock.GetUtcNow();
        logger.LogInformation(
            "Model load request for node {NodeId} model {ModelId} returned {ManagementStatus} in {ManagementDuration}",
            target.NodeId, target.ModelId, result, clock.GetElapsedTime(started));
        if (result is MachineOperationResult.Unsupported or MachineOperationResult.Rejected or
            MachineOperationResult.DownloadPolicyDenied or MachineOperationResult.PreconditionFailed)
        {
            node.PendingChange = null;
        }
        return result switch
        {
            MachineOperationResult.Accepted => await WaitForLoadAsync(node, target, model.Id, started, token, stillInterested),
            MachineOperationResult.Unavailable or MachineOperationResult.DownloadPolicyDenied or
                MachineOperationResult.PreconditionFailed => Preparation.Deferred,
            MachineOperationResult.Rejected => await ClassifyRejectionAsync(node, target, model.Id, token, stillInterested),
            _ => Preparation.Failed
        };
    }

    private async Task<Preparation> ClassifyRejectionAsync(
        Node node, DispatchTarget target, string modelId, CancellationToken token, Func<bool>? stillInterested)
    {
        var observed = await machine.ObserveAsync(target.BaseUrl, token);
        var model = FindModel(observed, modelId);
        if (model is null)
        {
            return Preparation.Deferred;
        }
        if (IsReady(model))
        {
            return ReadyToLease(model, observed);
        }
        if (model.Residency == MachineResidency.Loading)
        {
            return await WaitForLoadAsync(node, target, model.Id, null, token, stillInterested);
        }
        if (!CanStartCold(model) || observed.Mode != MachineMode.Router)
        {
            return Preparation.Deferred;
        }

        var plan = PlanEvictions(node, target.BaseUrl, observed, model);
        return plan.Status == ResidencyStatus.Deferred || plan.Evict.Count > 0
            ? Preparation.Deferred
            : Preparation.Failed;
    }

    private async Task<MachineObservation?> EvictAsync(
        Node node, DispatchTarget target, string model, CancellationToken token, Func<bool>? stillInterested = null)
    {
        token.ThrowIfCancellationRequested();
        var started = clock.GetTimestamp();
        node.BeginChange(new(model, ChangeKind.Unload, MachineResidency.Unknown));
        bool Allow(MachineObservation scan) => FindModel(scan, target.BackendModel) is { } current &&
            node.Matches(target, scan, current) && CanStartCold(current) &&
            FindModel(scan, model) is { } victim && victim.Id == model && node.IsKnown(victim) && !node.IsPinned(victim) &&
            RouterDiscovery.Headroom(scan, node.MemoryMaxAge!.Value, clock.GetUtcNow()).HasValue &&
            (stillInterested?.Invoke() ?? node.IsPinned(current));
        var result = node.MemoryMaxAge.HasValue && machine is IGuardedMachineClient guarded
            ? await guarded.UnloadModelAsync(target.BaseUrl, model, Allow, token)
            : await machine.UnloadModelAsync(target.BaseUrl, model, token);
        logger.LogInformation(
            "Model unload request on node {NodeId} returned {ManagementStatus} in {ManagementDuration}",
            target.NodeId, result, clock.GetElapsedTime(started));
        if (result != MachineOperationResult.Accepted)
        {
            if (result != MachineOperationResult.Unavailable)
            {
                node.PendingChange = null;
            }
            return null;
        }

        while (stillInterested?.Invoke() != false)
        {
            var observation = await machine.ObserveAsync(target.BaseUrl, token);
            if (observation.Availability == MachineAvailability.Ready &&
                (FindModel(observation, model) is not { } occupant || !OccupiesInstance(occupant)))
            {
                node.PendingChange = null;
                node.RequireSampleAfter = observation.ObservedAt;
                logger.LogInformation("Model unload verified on node {NodeId} in {UnloadDuration}",
                    target.NodeId, clock.GetElapsedTime(started));
                return observation;
            }
            await Task.Delay(options.PollInterval, clock, token);
        }
        return null;
    }

    private async Task<Preparation> WaitForLoadAsync(
        Node node, DispatchTarget target, string model, long? started, CancellationToken token, Func<bool>? stillInterested = null)
    {
        while (stillInterested?.Invoke() != false)
        {
            var observed = await machine.ObserveAsync(target.BaseUrl, token);
            var ready = FindModel(observed, model);
            if (node.MemoryMaxAge.HasValue && RouterDiscovery.Complete(observed) &&
                (ready == null || ready.Id != model || target.Revision != null && ready.Profile?.Revision != target.Revision))
            {
                node.PendingChange = null;
                node.RequireSampleAfter = observed.ObservedAt;
                return Preparation.Deferred;
            }
            if (ready is not null && IsReady(ready))
            {
                node.RequireSampleAfter = observed.ObservedAt;
                if (started is long start)
                {
                    node.PendingChange = null;
                    var elapsed = clock.GetElapsedTime(start);
                    node.RecordLoadTime(ready, clock.GetTimestamp(), elapsed);
                    observeLoad?.Invoke(new StatusLoad(Guid.NewGuid(), clock.GetUtcNow(),
                        StatusLabel.Routing(target.NodeId, "rig"), StatusLabel.Routing(target.ModelId, "model"), elapsed.TotalSeconds));
                    logger.LogInformation("Model load verified on node {NodeId} model {ModelId} in {LoadDuration}",
                        target.NodeId, target.ModelId, elapsed);
                }
                return ReadyToLease(ready, observed);
            }
            if (ready?.Residency == MachineResidency.Failed)
            {
                if (started is not null)
                {
                    node.PendingChange = null;
                }
                logger.LogWarning("Model load failed on node {NodeId} model {ModelId}", target.NodeId, target.ModelId);
                return Preparation.Failed;
            }
            await Task.Delay(options.PollInterval, clock, token);
        }
        return Preparation.Deferred;
    }

    private void ReconcilePendingChange(Node node, MachineObservation observation)
    {
        if (node.PendingChange is not { } pending || observation.Availability != MachineAvailability.Ready)
        {
            return;
        }

        var model = FindModel(observation, pending.ModelId);
        var confirmed = pending.Kind == ChangeKind.Load
            ? model?.Residency is MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping ||
                (model?.Residency == MachineResidency.Failed && pending.InitialResidency != MachineResidency.Failed)
            : model is null || !OccupiesInstance(model);
        if (confirmed || (pending.QuarantinedAt is long stamp && clock.GetElapsedTime(stamp) >= options.PreparationTimeout))
        {
            node.PendingChange = null;
            node.RequireSampleAfter = observation.ObservedAt;
        }
    }

    private EvictionPlan PlanEvictions(
        Node node, Uri address, MachineObservation observed, MachineModel model, HashSet<string>? retain = null)
    {
        if (observed.MaxResidentModels is not int limit || (limit == 0 && node.MemoryBudgetMiB is null))
        {
            return new(ResidencyStatus.Deferred, []);
        }

        var occupying = observed.Models.Where(OccupiesInstance).ToArray();
        var instancesToRelease = limit == 0 ? 0 : Math.Max(0, occupying.Length + 1 - limit);
        long memoryToRelease = 0;
        long headroomNeeded = 0;
        if (node.MemoryMaxAge is TimeSpan age)
        {
            if (!RouterDiscovery.Complete(observed) || RouterDiscovery.Headroom(observed, age, clock.GetUtcNow()) is not int free ||
                observed.Memory!.SampledAt < node.RequireSampleAfter || node.Estimate(model) is not int required)
                return new(ResidencyStatus.Deferred, []);
            headroomNeeded = (long)required - free;
        }
        if (node.MemoryBudgetMiB is int memoryBudget)
        {
            var requestedMemory = node.Estimate(model);
            if (requestedMemory is null || requestedMemory > memoryBudget)
            {
                return new(ResidencyStatus.Failed, []);
            }
            var occupied = occupying.Select(node.Estimate).ToArray();
            if (occupied.Any(memory => memory is null))
            {
                return new(ResidencyStatus.Deferred, []);
            }
            memoryToRelease = Math.Max(0, occupied.Sum(memory => (long)memory!.Value) + requestedMemory.Value - memoryBudget);
        }

        var victims = occupying.Where(victim => retain?.Contains(victim.Id) != true &&
                !victim.Pinned && IsIdle(victim) && node.IsKnown(victim) && !node.IsPinned(victim) &&
                capacity?.IsReserved(address, victim.Id) != true)
            .OrderByDescending(node.Estimate)
            .ThenBy(victim => victim.Id, StringComparer.Ordinal);
        var evict = new List<MachineModel>();
        foreach (var victim in victims)
        {
            if (instancesToRelease <= 0 && memoryToRelease <= 0 && headroomNeeded <= 0)
            {
                break;
            }
            evict.Add(victim);
            instancesToRelease--;
            headroomNeeded -= victim.MeasuredMiB ?? 0;
            memoryToRelease -= node.Estimate(victim) ?? 0;
        }
        return instancesToRelease <= 0 && memoryToRelease <= 0 && headroomNeeded <= 0
            ? new(ResidencyStatus.Ready, evict)
            : new(ResidencyStatus.Deferred, []);
    }

    private static MachineModel? FindModel(MachineObservation observation, string name) =>
        observation.Availability == MachineAvailability.Ready
            ? observation.Models.FirstOrDefault(model => model.Id == name) ??
                observation.Models.FirstOrDefault(model => model.Aliases.Contains(name, StringComparer.Ordinal))
            : null;

    private static bool IsReady(MachineModel model) =>
        model.Residency is MachineResidency.Loaded or MachineResidency.Sleeping;

    private static bool CanStartCold(MachineModel model) =>
        model.ColdStartAllowed && model.Residency is MachineResidency.Registered or MachineResidency.Failed;

    private static Preparation ReadyToLease(MachineModel model, MachineObservation observation) =>
        model.Residency == MachineResidency.Loaded && model.TotalSlots is int total && model.BusySlots is int busy && busy >= total
            ? Preparation.Deferred
            : new(ResidencyStatus.Ready, model.ContextTokens, model.TotalSlots, model.BusySlots, model.Id, observation);

    private static bool IsIdle(MachineModel model) =>
        model.Residency == MachineResidency.Sleeping ||
        (model.Residency == MachineResidency.Loaded && model.BusySlots == 0 && model.TotalSlots > 0);

    private static bool OccupiesInstance(MachineModel model) =>
        model.Residency is MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping or MachineResidency.Unknown;

    private sealed record EvictionPlan(ResidencyStatus Status, IReadOnlyList<MachineModel> Evict);

    private enum ChangeKind { Load, Unload }

    private sealed record PendingModelChange(
        string ModelId, ChangeKind Kind, MachineResidency InitialResidency, long? QuarantinedAt = null);

    private readonly record struct Preparation(
        ResidencyStatus Status, int? ContextTokens = null,
        int? TotalSlots = null, int? BusySlots = null, string? CanonicalModel = null, MachineObservation? Observation = null)
    {
        public static Preparation Deferred => new(ResidencyStatus.Deferred);
        public static Preparation Failed => new(ResidencyStatus.Failed);
    }

    private sealed class Node(int? memoryBudgetMiB, TimeSpan? memoryMaxAge, DateTimeOffset started, Func<MachineModel, bool> published,
        FrozenDictionary<string, int?> estimates)
    {
        private readonly object gate = new();
        private readonly Dictionary<string, int> pins = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource<Preparation>> flights = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (long Timestamp, TimeSpan Duration)> samples = new(StringComparer.Ordinal);
        private long generation;

        public DateTimeOffset RequireSampleAfter { get; set; } = started;
        public TimeSpan? MemoryMaxAge { get; } = memoryMaxAge;
        public int? MemoryBudgetMiB { get; } = memoryBudgetMiB;
        public SemaphoreSlim Management { get; } = new(1, 1);
        public PendingModelChange? PendingChange { get; set; }
        public long Generation => Volatile.Read(ref generation);
        private long activityVersion;
        private TaskCompletionSource? idleInterruption;
        public long? IdleSince { get; set; }
        public (long Pins, long Reservations)? LastIdleVersion { get; set; }
        public Task IdleCheck { get; set; } = Task.CompletedTask;
        public long ObservedActivityVersion;
        public volatile string? IdleLoadingModel;

        public long? IdleVersion()
        {
            lock (gate)
            {
                return pins.Count == 0 ? activityVersion : null;
            }
        }

        public void WatchIdleActivity(TaskCompletionSource? interruption)
        {
            lock (gate)
            {
                idleInterruption = interruption;
            }
        }

        public void BeginChange(PendingModelChange change)
        {
            PendingChange = change;
            Interlocked.Increment(ref generation);
        }

        public (TaskCompletionSource<Preparation> Flight, bool Start, IDisposable Pin) Join(string name)
        {
            lock (gate)
            {
                activityVersion++;
                idleInterruption?.TrySetResult();
                pins[name] = pins.GetValueOrDefault(name) + 1;
                var start = !flights.TryGetValue(name, out var flight);
                if (start)
                {
                    flight = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    flights.Add(name, flight);
                }
                return (flight!, start, new Pin(() => Release(name)));
            }
        }

        public void Finish(string name, TaskCompletionSource<Preparation> flight, Preparation result)
        {
            lock (gate)
            {
                flights.Remove(name);
                flight.SetResult(result);
            }
        }

        public Task[] ActivePreparations()
        {
            lock (gate)
            {
                return flights.Values.Select(flight => (Task)flight.Task).ToArray();
            }
        }

        public bool HasInterest(string name)
        {
            lock (gate)
            {
                return pins.ContainsKey(name);
            }
        }

        public bool IsPinned(MachineModel model)
        {
            lock (gate)
            {
                return pins.ContainsKey(model.Id) || model.Aliases.Any(pins.ContainsKey);
            }
        }

        public bool IsKnown(MachineModel model) =>
            estimates.ContainsKey(model.Id) || model.Aliases.Any(estimates.ContainsKey) ||
            MemoryMaxAge.HasValue && published(model);

        public bool Matches(DispatchTarget target, MachineObservation scan, MachineModel model)
        {
            if (!MemoryMaxAge.HasValue) return true;
            if (!RouterDiscovery.Complete(scan) || !IsKnown(model) || model.Residency == MachineResidency.Sleeping ||
                target.Revision != null && (target.Revision != model.Profile?.Revision || target.BackendModel != model.Id))
                return false;
            return !IsReady(model) || scan.Models.Where(OccupiesInstance).Sum(m => (long)(Estimate(m) ?? 0)) <= MemoryBudgetMiB;
        }

        public int? Estimate(MachineModel model) =>
            RouterDiscovery.Estimate(model, model.Aliases.Select(alias => estimates.GetValueOrDefault(alias))
                .Append(estimates.GetValueOrDefault(model.Id)).Max(), MemoryMaxAge.HasValue);

        public void RecordLoadTime(MachineModel model, long timestamp, TimeSpan duration)
        {
            lock (gate)
            {
                foreach (var name in model.Aliases.Where(estimates.ContainsKey).Append(model.Id))
                {
                    samples[name] = (timestamp, duration);
                }
            }
        }

        public TimeSpan? RecentLoadTime(string name, TimeProvider clock, TimeSpan maximumAge)
        {
            lock (gate)
            {
                return samples.TryGetValue(name, out var sample) && clock.GetElapsedTime(sample.Timestamp) <= maximumAge
                    ? sample.Duration
                    : null;
            }
        }

        private void Release(string name)
        {
            lock (gate)
            {
                if (pins[name] == 1)
                {
                    pins.Remove(name);
                }
                else
                {
                    pins[name]--;
                }
            }
        }
    }

    private sealed class Pin(Action release) : IDisposable
    {
        private Action? release = release;

        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
