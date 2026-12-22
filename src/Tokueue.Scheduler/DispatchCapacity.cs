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
                if (evicting.Contains((lease.Node, lease.Model)) ||
                    !HasSlot(lease, current, observation) || !HasMemory(lease, current, observation?.Resources))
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

    private static bool HasSlot(
        Lease candidate, IEnumerable<Lease> others, DispatchObservation? observation,
        int? verifiedTotalSlots = null, int? verifiedBusySlots = null)
    {
        var resources = observation?.Resources;
        var leases = others.ToArray();
        var report = resources?.Models.FirstOrDefault(model => model.Id == candidate.Model);
        var nodeLimit = resources?.MaxSlots ?? 1;
        var modelLimit = Math.Min(verifiedTotalSlots ?? nodeLimit, report?.TotalSlots ?? nodeLimit);

        // llama.cpp reports counts without identifying which requests own the slots.
        // Keep local reservations separate from those counts and count each observed model once.
        var observedBusy = resources?.Models.Sum(model => (long)(model.BusySlots ?? 0)) ?? 0;
        var sampledModelBusy = report?.BusySlots ?? 0;
        var modelBusy = Math.Max(verifiedBusySlots ?? 0, sampledModelBusy);
        var nodeBusy = observedBusy - sampledModelBusy + modelBusy;
        return leases.Length + nodeBusy < nodeLimit &&
            leases.Count(lease => lease.Model == candidate.Model) + modelBusy < modelLimit;
    }

    private static bool HasMemory(Lease candidate, IEnumerable<Lease> others, NodeCapacity? resources)
    {
        if (resources is null)
        {
            return true;
        }

        var reserved = others.Select(lease => lease.Model).Append(candidate.Model).ToHashSet(StringComparer.Ordinal);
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
                return HasSlot(this, competing, observation) && HasMemory(this, competing, observation?.Resources);
            }
        }

        public bool TryStart(
            DispatchObservation? observation, int? verifiedTotalSlots = null, int? verifiedBusySlots = null)
        {
            lock (owner.gate)
            {
                if (released || Executing || !Matches(observation) ||
                    !HasSlot(this, owner.byNode[Node].Where(lease => lease.Executing), observation,
                        verifiedTotalSlots, verifiedBusySlots))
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
