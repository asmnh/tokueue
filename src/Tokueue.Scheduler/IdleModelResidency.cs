using Microsoft.Extensions.Logging;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed record ModelUsage(DispatchTarget Target, long Executions, DateTimeOffset LastDispatchedAt);

public sealed partial class ModelResidency
{
    // Called by the observer once per physical endpoint, with at most one check in flight.
    public async Task ReconcileIdleAsync(Uri address, MachineObservation observation,
        Func<CancellationToken, Task<ModelUsage[]>> readUsage, CancellationToken stoppingToken)
    {
        var physical = DispatchTarget.PhysicalNodeKey(address);
        if (!nodes.TryGetValue(physical, out var node))
        {
            return;
        }

        var activity = IdleVersion(node, physical);
        if (activity is null || !IsIdleRouter(node, observation))
        {
            node.IdleSince = null;
            return;
        }
        if (node.IdleSince is not long since || node.LastIdleVersion != activity)
        {
            node.IdleSince = clock.GetTimestamp();
            node.LastIdleVersion = activity;
            return;
        }
        if (clock.GetElapsedTime(since) < options.IdleCheckInterval)
        {
            return;
        }

        node.IdleSince = clock.GetTimestamp();
        using var limit = new CancellationTokenSource(options.PreparationTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, stoppingToken);
        var token = deadline.Token;
        bool StillIdle() => IdleVersion(node, physical) == activity;
        try
        {
            var usage = await readUsage(token);
            if (usage.Length == 0 || !StillIdle() || !node.Management.Wait(0, token))
            {
                return;
            }

            try
            {
                await PreloadAsync(node, address, usage, StillIdle, token);
            }
            finally
            {
                QuarantinePendingChange(node);
                node.Management.Release();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogWarning("Idle model reconciliation failed for node {PhysicalNode} ({ErrorType})",
                physical, error.GetType().Name);
        }
    }

    private (long Pins, long Reservations)? IdleVersion(Node node, string physical) =>
        node.IdleVersion() is long pins && (capacity is null ? 0L : capacity.IdleVersion(physical)) is long reservations
            ? (pins, reservations) : null;

    private static bool IsIdleRouter(Node node, MachineObservation observation) =>
        observation is { Availability: MachineAvailability.Ready, Mode: MachineMode.Router, UsesAutomaticMemoryEviction: false } &&
        (observation.MaxResidentModels > 0 || observation.MaxResidentModels == 0 && node.MemoryBudgetMiB is not null) &&
        observation.Models.Where(OccupiesInstance).All(IsIdle);

    private async Task PreloadAsync(Node node, Uri address, ModelUsage[] usage, Func<bool> stillIdle, CancellationToken token)
    {
        var observation = await machine.ObserveAsync(address, token);
        ReconcilePendingChange(node, observation);
        if (!IsIdleRouter(node, observation) || node.PendingChange is not null)
        {
            return;
        }

        var desired = SelectPreloads(node, observation, usage);
        var retain = desired.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, target) in desired)
        {
            while (true)
            {
                if (!stillIdle() || !IsIdleRouter(node, observation) ||
                    FindModel(observation, target.BackendModel) is not { } model || model.Id != id)
                {
                    return;
                }
                if (IsReady(model))
                {
                    break;
                }
                if (!CanStartCold(model) || PlanEvictions(node, address, observation, model, retain)
                        is not { Status: ResidencyStatus.Ready } plan)
                {
                    break;
                }
                if (plan.Evict.Count == 0)
                {
                    if (!stillIdle() || await LoadAsync(node, target, model, token) is not
                        { Status: ResidencyStatus.Ready, Observation: { } loaded })
                    {
                        return;
                    }
                    observation = loaded;
                    continue;
                }

                var victim = plan.Evict[0];
                using var eviction = capacity?.TryBeginEviction(address, victim.Id);
                if (!stillIdle() || node.IsPinned(victim) || capacity is not null && eviction is null ||
                    await EvictAsync(node, target, victim.Id, token) is not { } latest)
                {
                    return;
                }
                observation = latest;
            }
        }
    }

    private static List<(string Id, DispatchTarget Target)> SelectPreloads(
        Node node, MachineObservation observation, ModelUsage[] usage)
    {
        var occupied = observation.Models.Where(OccupiesInstance).ToArray();
        if (node.MemoryBudgetMiB is not null && occupied.Any(model => node.Estimate(model) is null))
        {
            return [];
        }

        var unmanaged = occupied.Where(model => !node.IsKnown(model)).ToArray();
        var slots = observation.MaxResidentModels is > 0
            ? observation.MaxResidentModels.Value - unmanaged.Length : int.MaxValue;
        long remaining = node.MemoryBudgetMiB ?? int.MaxValue;
        var ranked = usage.Where(entry => entry.Executions > 0)
            .Select(entry => (Usage: entry, Model: FindModel(observation, entry.Target.BackendModel)))
            .Where(item => item.Model is not null && node.IsKnown(item.Model) &&
                (IsReady(item.Model) || CanStartCold(item.Model)))
            .GroupBy(item => item.Model!.Id, StringComparer.Ordinal)
            .OrderByDescending(group => group.Sum(item => item.Usage.Executions))
            .ThenByDescending(group => group.Max(item => item.Usage.LastDispatchedAt))
            .ThenByDescending(group => IsReady(group.First().Model!))
            .ThenBy(group => group.Key, StringComparer.Ordinal);

        var desired = new List<(string, DispatchTarget)>();
        foreach (var group in ranked)
        {
            if (slots <= 0)
            {
                break;
            }
            var size = node.MemoryBudgetMiB is null ? 0 : node.Estimate(group.First().Model!);
            if (size is null || size > remaining)
            {
                continue;
            }
            var target = group.OrderByDescending(item => item.Usage.Executions)
                .ThenBy(item => item.Usage.Target.ModelId, StringComparer.Ordinal)
                .ThenBy(item => item.Usage.Target.NodeId, StringComparer.Ordinal).First().Usage.Target;
            desired.Add((group.Key, target));
            slots--;
            remaining -= size.Value;
        }
        return desired;
    }
}
