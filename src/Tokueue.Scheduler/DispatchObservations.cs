using System.Collections.Frozen;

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
    double? MemoryPressure = null);

public sealed class DispatchObservations(SynchronousScheduler scheduler)
{
    private FrozenDictionary<DispatchPair, DispatchObservation> current = FrozenDictionary<DispatchPair, DispatchObservation>.Empty;

    public IReadOnlyDictionary<DispatchPair, DispatchObservation> Snapshot => Volatile.Read(ref current);

    public void Publish(IReadOnlyDictionary<DispatchPair, DispatchObservation> observations)
    {
        Volatile.Write(ref current, observations.ToFrozenDictionary());
        scheduler.Wake();
    }
}
