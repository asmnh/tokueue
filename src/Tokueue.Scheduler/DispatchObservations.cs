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
    public int? MaxInputTokens { get; init; }
    public int? MaxOutputTokens { get; init; }

    public bool FitsLimits(InferenceDemand demand) =>
        demand.FitsContext(ContextTokens) && !(demand.RequestedCompletionTokens > MaxOutputTokens);

    public bool CanRun(InferenceDemand demand, DateTimeOffset now) =>
        IsFresh(now) && CanDispatch is not false && !FixedModelMismatch && AvailableSlots is not <= 0 && FitsLimits(demand);

    public bool ProvesIncompatible(InferenceDemand demand, DateTimeOffset now) =>
        IsFresh(now) && (FixedModelMismatch || !FitsLimits(demand));

    public bool IsFresh(DateTimeOffset now) => ValidUntil is null || ValidUntil > now;
}

public interface IRoutingTable
{
    bool HasGroup(string group);
    IReadOnlyList<DispatchTarget> EnumerateTargets(string group, IReadOnlyList<Capability> required, InferenceDemand demand);
}

public sealed record InventoryEntry(string? Model, string? Backend, string Origin, string State, string? Reason,
    string? Quantization, int? Context, int? EstimatedMiB, int? MeasuredMiB, int? Busy, int? Total);

public sealed record NodeReport(string NodeId, DateTimeOffset ObservedAt, DateTimeOffset ValidUntil, bool Ready,
    int Resident, int Loading, DateTimeOffset? LastSuccess, string? Discovery, IReadOnlyList<InventoryEntry> Inventory)
{
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string? Issue { get; init; }
}

public record FleetSnapshot(IReadOnlyDictionary<DispatchPair, DispatchObservation> Observations,
    IRoutingTable? Routes, IReadOnlyList<NodeReport> Nodes)
{
    public bool AwaitingDiscovery(string group) => RouterDiscovery.IsAutomaticId(group) &&
        Nodes.Any(node => node.Discovery == "starting");

    // Recheck rejected requests without the token budget to distinguish overflow
    // from a capability, byte, memory or model mismatch.
    public (string Code, string Message) Refusal(string group, IReadOnlyList<Capability> required,
        InferenceDemand demand, DateTimeOffset now)
    {
        if (RouterDiscovery.IsAutomaticId(group) && !Routes!.HasGroup(group))
        {
            return ("model_removed", "The requested model revision is no longer available.");
        }
        var unlimited = demand with { RequestedCompletionTokens = null };
        if (demand.RequestedCompletionTokens.HasValue &&
            Routes!.EnumerateTargets(group, required, unlimited).Any(target =>
                Observations.GetValueOrDefault(target.Pair)?.ProvesIncompatible(unlimited, now) != true))
        {
            return ("context_length_exceeded", "The requested completion exceeds the available context or output limit.");
        }
        return ("model_not_eligible", "The model group has no compatible node and model for this request.");
    }
}

public sealed class DispatchObservations(SynchronousScheduler scheduler)
{
    private FleetSnapshot current = new(FrozenDictionary<DispatchPair, DispatchObservation>.Empty, null, []);
    public FleetSnapshot Current => Volatile.Read(ref current);

    public IReadOnlyDictionary<DispatchPair, DispatchObservation> Snapshot => Current.Observations;

    public static bool AllIncompatible(
        IReadOnlyList<DispatchTarget> targets, InferenceDemand demand,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> observations, DateTimeOffset now) =>
        targets.Count > 0 && targets.All(target =>
            observations.GetValueOrDefault(target.Pair)?.ProvesIncompatible(demand, now) == true);

    public void Publish(IReadOnlyDictionary<DispatchPair, DispatchObservation> observations)
    {
        Publish(Current with { Observations = observations.ToFrozenDictionary() });
    }

    public void Publish(FleetSnapshot snapshot)
    {
        Volatile.Write(ref current, snapshot);
        scheduler.Wake();
    }
}
