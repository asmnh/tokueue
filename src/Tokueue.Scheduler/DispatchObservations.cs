using System.Collections.Frozen;
using Tokueue.Core;

namespace Tokueue.Scheduler;

public readonly record struct DispatchPair(string NodeId, string ModelId)
{
    public bool Equals(DispatchPair other) =>
        StringComparer.OrdinalIgnoreCase.Equals(NodeId, other.NodeId) &&
        StringComparer.OrdinalIgnoreCase.Equals(ModelId, other.ModelId);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(NodeId ?? string.Empty),
        StringComparer.OrdinalIgnoreCase.GetHashCode(ModelId ?? string.Empty));
}

public sealed record DispatchObservation(
    bool? IsResident = null,
    TimeSpan? EstimatedLoadTime = null,
    int? AvailableSlots = null,
    double? MemoryPressure = null,
    bool? CanDispatch = null,
    int? ContextTokens = null,
    DateTimeOffset? ObservedAt = null,
    DateTimeOffset? ValidUntil = null,
    long ResidencyGeneration = 0,
    bool FixedModelMismatch = false,
    NodeCapacity? Resources = null,
    string? CanonicalModel = null,
    bool IsLoading = false,
    bool CanPrepareWhenFree = false,
    bool MachineReady = false,
    bool IsSleeping = false)
{
    public bool CanRun(InferenceDemand demand, DateTimeOffset now) =>
        IsFresh(now) && CanDispatch is not false && !FixedModelMismatch && AvailableSlots is not <= 0 && demand.FitsContext(ContextTokens);

    public bool ProvesIncompatible(InferenceDemand demand, DateTimeOffset now) =>
        IsFresh(now) && (FixedModelMismatch || !demand.FitsContext(ContextTokens));

    private bool IsFresh(DateTimeOffset now) => ValidUntil is null || ValidUntil > now;
}

public sealed class DispatchObservations(SynchronousScheduler scheduler)
{
    private FrozenDictionary<DispatchPair, DispatchObservation> current = FrozenDictionary<DispatchPair, DispatchObservation>.Empty;

    public IReadOnlyDictionary<DispatchPair, DispatchObservation> Snapshot => Volatile.Read(ref current);

    public static bool AllIncompatible(
        IReadOnlyList<DispatchTarget> targets, InferenceDemand demand,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> observations, DateTimeOffset now) =>
        targets.Count > 0 && targets.All(target =>
            observations.GetValueOrDefault(target.Pair)?.ProvesIncompatible(demand, now) == true);

    public void Publish(IReadOnlyDictionary<DispatchPair, DispatchObservation> observations)
    {
        Volatile.Write(ref current, observations.ToFrozenDictionary());
        scheduler.Wake();
    }
}
