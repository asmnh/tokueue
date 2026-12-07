using Microsoft.Extensions.Logging;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed record ModelUsage(DispatchTarget Target, long Executions, DateTimeOffset LastDispatchedAt);

public sealed partial class ModelResidency
{
    // Called by one probe loop per physical endpoint. Keep tracking activity while a check runs.
    public Task ReconcileIdleAsync(Uri address, MachineObservation observation,
        Func<CancellationToken, Task<ModelUsage[]>> readUsage, CancellationToken stoppingToken)
    {
        var physical = DispatchTarget.PhysicalNodeKey(address);
        if (!nodes.TryGetValue(physical, out var node))
        {
            return Task.CompletedTask;
        }

        var activity = IdleVersion(node, physical);
        if (activity is null || !IsIdleRouter(node, observation, node.IdleLoadingModel))
        {
            node.IdleSince = null;
            Interlocked.Increment(ref node.ObservedActivityVersion);
            return node.IdleCheck;
        }
        if (node.IdleSince is not long since || node.LastIdleVersion != activity)
        {
            node.IdleSince = clock.GetTimestamp();
            node.LastIdleVersion = activity;
            return node.IdleCheck;
        }
        if (clock.GetElapsedTime(since) < options.IdleCheckInterval || !node.IdleCheck.IsCompleted ||
            !IsIdleRouter(node, observation))
        {
            return node.IdleCheck;
        }

        node.IdleSince = clock.GetTimestamp();
        var observedActivity = Volatile.Read(ref node.ObservedActivityVersion);
        bool StillIdle() => IdleVersion(node, physical) == activity &&
            Volatile.Read(ref node.ObservedActivityVersion) == observedActivity;
        node.IdleCheck = RunIdleCheckAsync(node, address, physical, readUsage, StillIdle, stoppingToken);
        return node.IdleCheck;
    }

    private async Task RunIdleCheckAsync(Node node, Uri address, string physical,
        Func<CancellationToken, Task<ModelUsage[]>> readUsage, Func<bool> stillIdle, CancellationToken stoppingToken)
    {
        var interruption = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var foreground = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(options.PreparationTimeout, clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, stoppingToken, foreground.Token);
        node.WatchIdleActivity(interruption);
        capacity?.WatchIdleActivity(physical, interruption);
        try
        {
            // Recheck the activity versions after installing both watches.
            if (!stillIdle())
            {
                return;
            }

            var work = ReconcileAsync(lifetime.Token);
            try
            {
                if (await Task.WhenAny(work, interruption.Task) == interruption.Task)
                {
                    await foreground.CancelAsync();
                }
            }
            finally
            {
                await work;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || foreground.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogWarning("Idle model reconciliation failed for node {PhysicalNode} ({ErrorType})",
                physical, error.GetType().Name);
        }
        finally
        {
            node.WatchIdleActivity(null);
            capacity?.WatchIdleActivity(physical, null);
        }

        async Task ReconcileAsync(CancellationToken token)
        {
            var usage = await readUsage(token);
            if (usage.Length == 0 || !stillIdle() || !node.Management.Wait(0, token))
            {
                return;
            }

            try
            {
                await PreloadAsync(node, address, usage, stillIdle, token);
            }
            finally
            {
                QuarantinePendingChange(node);
                node.Management.Release();
            }
        }
    }

    private (long Pins, long Reservations)? IdleVersion(Node node, string physical) =>
        node.IdleVersion() is long pins && (capacity is null ? 0L : capacity.IdleVersion(physical)) is long reservations
            ? (pins, reservations) : null;

    private static bool IsIdleRouter(Node node, MachineObservation observation, string? idleLoadingModel = null) =>
        observation is { Availability: MachineAvailability.Ready, Mode: MachineMode.Router, UsesAutomaticMemoryEviction: false } &&
        (observation.MaxResidentModels > 0 || observation.MaxResidentModels == 0 && node.MemoryBudgetMiB is not null) &&
        observation.Models.Where(OccupiesInstance).All(model => IsIdle(model) ||
            (model.Residency == MachineResidency.Loading && model.Id == idleLoadingModel));

    private async Task PreloadAsync(Node node, Uri address, ModelUsage[] usage, Func<bool> stillIdle, CancellationToken token)
    {
        var observation = await machine.ObserveAsync(address, token);
        ReconcilePendingChange(node, observation);
        if (node.PendingChange is not null)
        {
            return;
        }

        var failed = new HashSet<string>(StringComparer.Ordinal);
        while (stillIdle() && IsIdleRouter(node, observation))
        {
            var failureCount = failed.Count;
            var desired = SelectPreloads(node, observation, usage, failed);
            var retain = desired.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, target) in desired)
            {
                var (latest, loadFailed) = await PreloadModelAsync(node, target, id, observation, retain, stillIdle, token);
                if (latest is null)
                {
                    return;
                }
                observation = latest;
                if (loadFailed)
                {
                    failed.Add(id);
                    break;
                }
            }
            if (failed.Count == failureCount)
            {
                return;
            }
        }
    }

    private async Task<(MachineObservation? Observation, bool LoadFailed)> PreloadModelAsync(
        Node node, DispatchTarget target, string id, MachineObservation observation, HashSet<string> retain,
        Func<bool> stillIdle, CancellationToken token)
    {
        while (stillIdle() && IsIdleRouter(node, observation))
        {
            if (FindModel(observation, target.BackendModel) is not { } model || model.Id != id || IsReady(model))
            {
                return (observation, false);
            }
            if (!CanPreload(model) || PlanEvictions(node, target.BaseUrl, observation, model, retain)
                    is not { Status: ResidencyStatus.Ready } plan)
            {
                return (observation, false);
            }
            if (plan.Evict.Count == 0)
            {
                if (!stillIdle())
                {
                    break;
                }
                Preparation result;
                node.IdleLoadingModel = model.Id;
                try
                {
                    result = await LoadAsync(node, target, model, token, stillIdle);
                }
                finally
                {
                    node.IdleLoadingModel = null;
                }
                if (result is { Status: ResidencyStatus.Ready, Observation: { } loaded })
                {
                    return (loaded, false);
                }
                if (node.PendingChange is not null || !stillIdle())
                {
                    break;
                }
                // Replan around this definitive failure using current inventory.
                return (await machine.ObserveAsync(target.BaseUrl, token), true);
            }

            var victim = plan.Evict[0];
            using var eviction = capacity?.TryBeginEviction(target.BaseUrl, victim.Id);
            if (!stillIdle() || node.IsPinned(victim) || capacity is not null && eviction is null ||
                await EvictAsync(node, target, victim.Id, token, stillIdle) is not { } latest)
            {
                break;
            }
            observation = latest;
        }
        return (null, false);
    }

    private static bool CanPreload(MachineModel model) =>
        model is { Residency: MachineResidency.Registered, ColdStartAllowed: true };

    private static List<(string Id, DispatchTarget Target)> SelectPreloads(
        Node node, MachineObservation observation, ModelUsage[] usage, HashSet<string> failed)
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
            .Where(item => item.Model is not null && node.IsKnown(item.Model) && !failed.Contains(item.Model.Id) &&
                (IsReady(item.Model) || CanPreload(item.Model)))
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
