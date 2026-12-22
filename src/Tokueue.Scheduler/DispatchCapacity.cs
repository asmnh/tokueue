namespace Tokueue.Scheduler;

public sealed record ModelCapacity(
    string Id, int? TotalSlots, int? BusySlots, int? EstimatedMemoryMiB, bool Occupied, bool Reclaimable, bool ConsumesSlots = true)
{
    public int? MeasuredMiB { get; init; }
}

public sealed record NodeCapacity(
    int MaxSlots, int? MemoryBudgetMiB, int? MaxResidentModels, IReadOnlyList<ModelCapacity> Models)
{
    public int? AvailableMiB { get; init; }
}

public sealed record DispatchAllocation(RankedDispatch Dispatch, DispatchCapacity.Lease Lease);

public sealed class DispatchCapacity
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, List<Lease>> byNode = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> reservationVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> idleInterruptions = new(StringComparer.Ordinal);
    private readonly HashSet<(string Node, string Model)> evicting = [];

    public DispatchAllocation[] Allocate(
        IEnumerable<RankedDispatch> candidates, IReadOnlyDictionary<DispatchPair, DispatchObservation> snapshot)
    {
        var allocated = new List<DispatchAllocation>();
        var submissions = new HashSet<Guid>();
        lock (gate)
        {
            foreach (var candidate in candidates)
            {
                if (submissions.Contains(candidate.Submission.Id))
                {
                    continue;
                }

                var target = candidate.Target;
                var observation = snapshot.GetValueOrDefault(target.Pair);
                var lease = new Lease(this, target.PhysicalNode, observation?.CanonicalModel ?? target.BackendModel, candidate.Submission.Id);
                if (!byNode.TryGetValue(lease.Node, out var current))
                {
                    current = [];
                }
                if (Admission(lease.Node, lease.Model, current, observation?.Resources).Free == 0)
                {
                    continue;
                }

                current.Add(lease);
                byNode[lease.Node] = current;
                reservationVersions[lease.Node] = reservationVersions.GetValueOrDefault(lease.Node) + 1;
                idleInterruptions.GetValueOrDefault(lease.Node)?.TrySetResult();
                submissions.Add(candidate.Submission.Id);
                allocated.Add(new DispatchAllocation(candidate, lease));
            }
        }
        return allocated.ToArray();
    }

    public DispatchCapacity Snapshot()
    {
        var copy = new DispatchCapacity();
        lock (gate)
        {
            foreach (var (node, leases) in byNode)
            {
                copy.byNode.Add(node, leases.Select(lease =>
                    new Lease(copy, node, lease.Model, lease.SubmissionId) { Executing = lease.Executing }).ToList());
            }
            copy.evicting.UnionWith(evicting);
        }
        return copy;
    }

    internal IEnumerable<Lease> ForecastLeases => byNode.Values.SelectMany(leases => leases);

    internal long? IdleVersion(string physicalNode)
    {
        lock (gate)
        {
            return byNode.ContainsKey(physicalNode) ? null : reservationVersions.GetValueOrDefault(physicalNode);
        }
    }

    internal void WatchIdleActivity(string physicalNode, TaskCompletionSource? interruption)
    {
        lock (gate)
        {
            if (interruption is null)
            {
                idleInterruptions.Remove(physicalNode);
            }
            else
            {
                idleInterruptions.Add(physicalNode, interruption);
            }
        }
    }

    public bool IsReserved(Uri node, string canonicalModel)
    {
        lock (gate)
        {
            return HasReservation(DispatchTarget.PhysicalNodeKey(node), canonicalModel);
        }
    }

    public IDisposable? TryBeginEviction(Uri node, string canonicalModel)
    {
        var physical = DispatchTarget.PhysicalNodeKey(node);
        lock (gate)
        {
            return !HasReservation(physical, canonicalModel) && evicting.Add((physical, canonicalModel))
                ? new Eviction(this, physical, canonicalModel)
                : null;
        }
    }

    private bool HasReservation(string node, string model) =>
        byNode.TryGetValue(node, out var leases) && leases.Any(lease => lease.Model == model);

    private sealed class Eviction(DispatchCapacity owner, string node, string model) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed)
                {
                    return;
                }
                disposed = true;
                owner.evicting.Remove((node, model));
            }
        }
    }

    public (int? Free, string? Reason) Inspect(DispatchTarget target, DispatchObservation? observation, DateTimeOffset now)
    {
        if (observation is null || !observation.IsFresh(now)) return (null, "stale_observations");
        if (!observation.MachineReady) return (0, "rig_unavailable");
        if (observation.FixedModelMismatch) return (0, "model_unavailable");
        var (node, model) = target.PhysicalModel(observation.CanonicalModel);
        lock (gate)
        {
            var slots = Admission(node, model, byNode.GetValueOrDefault(node) ?? [], observation.Resources);
            if (slots.Free == 0) return slots;
            if (observation.CanDispatch == false)
                return (0, observation.IsResident == true || observation.IsSleeping ? "memory_limit" : "model_unavailable");
            if (observation.AvailableSlots is <= 0) return (0, "model_full");
            return slots;
        }
    }

    public string[] WaitReasons(ForecastWork work, IReadOnlyDictionary<DispatchPair, DispatchObservation> observations,
        DateTimeOffset now)
    {
        if (work.EligibleAt > now) return ["retry_pending"];
        var reasons = new HashSet<string>();
        foreach (var target in work.Request.Targets)
        {
            var observation = observations.GetValueOrDefault(target.Pair);
            if (work.DeferredUntil?.GetValueOrDefault(target.Pair) > now)
                reasons.Add("retry_pending");
            else if (observation?.IsFresh(now) == true && !observation.FitsLimits(work.Request.Demand))
                reasons.Add("context_limit");
            else if (Inspect(target, observation, now).Reason is { } reason)
                reasons.Add(reason);
            else
                return ["awaiting_dispatch"];
        }
        return reasons.ToArray();
    }

    private (int Free, string? Reason) Admission(string node, string model, List<Lease> leases, NodeCapacity? resources)
    {
        if (evicting.Contains((node, model))) return (0, "evicting");
        var slots = Slots(model, leases, resources);
        return slots.Free > 0 && !HasMemory(model, leases, resources) ? (0, "memory_limit") : slots;
    }

    private static (int Free, string? Reason) Slots(string model, IReadOnlyList<Lease> leases,
        NodeCapacity? resources, int? verifiedTotalSlots = null, int? verifiedBusySlots = null)
    {
        var nodeLimit = resources?.MaxSlots ?? 1;
        var modelLimit = verifiedTotalSlots ?? nodeLimit;
        var modelBusy = verifiedBusySlots ?? 0;
        long nodeUsed = leases.Count;

        // Tokueue owns the backend. Only executing leases on the same canonical model
        // overlap a probe. Preparing leases and any excess observed work still count.
        foreach (var report in resources?.Models ?? [])
        {
            if (report.Id == model)
            {
                modelLimit = Math.Min(modelLimit, report.TotalSlots ?? nodeLimit);
                modelBusy = Math.Max(modelBusy, report.BusySlots ?? 0);
            }
            else if (report.BusySlots is > 0)
            {
                nodeUsed += Math.Max(0, report.BusySlots.Value -
                    leases.Count(lease => lease.Executing && lease.Model == report.Id));
            }
        }

        var excess = Math.Max(0, modelBusy - leases.Count(lease => lease.Executing && lease.Model == model));
        var nodeFree = nodeLimit - nodeUsed - excess;
        var modelFree = modelLimit - (long)leases.Count(lease => lease.Model == model) - excess;
        if (nodeFree <= 0) return (0, "rig_full");
        if (modelFree <= 0) return (0, "model_full");
        return ((int)Math.Min(nodeFree, modelFree), null);
    }

    private static bool HasMemory(string modelId, IEnumerable<Lease> others, NodeCapacity? resources)
    {
        if (resources is null)
        {
            return true;
        }

        var reserved = others.Select(lease => lease.Model).Append(modelId).ToHashSet(StringComparer.Ordinal);
        var occupied = resources.Models.Where(model => model.Occupied).ToArray();
        var protectedCount = occupied.Count(model => !model.Reclaimable || reserved.Contains(model.Id));
        var pending = reserved.Where(id => !occupied.Any(model => model.Id == id)).ToArray();
        if (pending.Length == 0)
        {
            return true;
        }
        if (resources.MaxResidentModels is > 0 && protectedCount + pending.Length > resources.MaxResidentModels)
        {
            return false;
        }
        if (resources.MemoryBudgetMiB is not int budget)
        {
            return true;
        }
        if (occupied.Any(model => model.EstimatedMemoryMiB is null))
        {
            return false;
        }

        var committed = occupied.Where(model => !model.Reclaimable || reserved.Contains(model.Id))
            .Sum(model => (long)model.EstimatedMemoryMiB!.Value);
        long requested = 0;
        foreach (var id in pending)
        {
            if (resources.Models.FirstOrDefault(model => model.Id == id)?.EstimatedMemoryMiB is not int size)
            {
                return false;
            }
            requested += size;
        }
        var reclaimable = occupied.Where(m => m.Reclaimable && !reserved.Contains(m.Id))
            .Sum(m => (long)(m.MeasuredMiB ?? 0));
        return committed + requested <= budget &&
            (resources.AvailableMiB is not int free || requested <= free + reclaimable);
    }

    public sealed class Lease : IDisposable
    {
        private readonly DispatchCapacity owner;
        private bool released;

        internal Lease(DispatchCapacity owner, string node, string model, Guid submissionId)
        {
            this.owner = owner;
            Node = node;
            Model = model;
            SubmissionId = submissionId;
        }

        internal string Node { get; }
        public string Model { get; }
        internal Guid SubmissionId { get; }
        internal bool Executing { get; set; }

        public bool CanPrepare(DispatchObservation? observation)
        {
            lock (owner.gate)
            {
                if (released || !Matches(observation))
                {
                    return false;
                }
                var leases = owner.byNode[Node];
                var index = leases.IndexOf(this);
                var competing = leases.Where((lease, position) =>
                    position < index || (position > index && lease.Executing)).ToArray();
                return Slots(Model, competing, observation?.Resources).Free > 0 && HasMemory(Model, competing, observation?.Resources);
            }
        }

        public bool TryStart(
            DispatchObservation? observation, int? verifiedTotalSlots = null, int? verifiedBusySlots = null)
        {
            lock (owner.gate)
            {
                if (released || Executing || !Matches(observation) ||
                    Slots(Model, owner.byNode[Node].Where(lease => lease.Executing).ToArray(), observation?.Resources,
                        verifiedTotalSlots, verifiedBusySlots).Free == 0)
                {
                    return false;
                }

                Executing = true;
                return true;
            }
        }

        private bool Matches(DispatchObservation? observation) =>
            observation?.CanonicalModel is not { } latest || latest == Model;

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (released)
                {
                    return;
                }

                released = true;
                var leases = owner.byNode[Node];
                leases.Remove(this);
                if (leases.Count == 0)
                {
                    owner.byNode.Remove(Node);
                }
            }
        }
    }
}
