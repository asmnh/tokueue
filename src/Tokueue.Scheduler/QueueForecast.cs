using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed record ForecastTiming(double? ExecutionSeconds, double? LoadSeconds, double? RecentLoadSeconds = null);

public sealed record WaitForecast(DateTimeOffset EstimatedAt, int EligibleRigCount, double? Seconds, string? UnavailableReason);

public static class QueueForecast
{
    private static readonly TimeSpan Horizon = TimeSpan.FromHours(6);

    public static WaitForecast Estimate(DispatchRequest arrival, DateTimeOffset now, SchedulerStatus? scheduler,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> observations, DispatchCapacity capacity,
        IReadOnlyList<ActiveDispatch> active, IReadOnlyDictionary<DispatchPair, ForecastTiming> timing)
    {
        var fresh = observations.Where(entry => entry.Value.ObservedAt.HasValue && entry.Value.ValidUntil > now)
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        var eligible = arrival.Targets.Where(target => fresh.TryGetValue(target.Pair, out var item) &&
            (item.CanDispatch == true || item.CanPrepareWhenFree) && item.FitsLimits(arrival.Demand)).ToArray();
        var rigs = eligible.Select(target => target.PhysicalNode).Distinct().Count();
        WaitForecast Unavailable(string reason) => new(now, rigs, null, reason);
        if (rigs == 0)
        {
            return Unavailable(arrival.Targets.Any(target => !fresh.ContainsKey(target.Pair))
                ? "stale_observations" : "no_healthy_eligible_rig");
        }
        if (scheduler is null || now - scheduler.ObservedAt > TimeSpan.FromSeconds(4))
        {
            return Unavailable("scheduler_stale");
        }
        if (scheduler.Truncated)
        {
            return Unavailable("forecast_limit");
        }

        // Only the private copy and projected observations change during simulation.
        var simulated = capacity.Snapshot();
        var leased = simulated.ForecastLeases.ToDictionary(lease => lease.SubmissionId);
        var pending = scheduler.Queue.Where(item => !leased.ContainsKey(item.Request.Submission.Id)).ToList();
        pending.Add(new(arrival with { Targets = eligible }, now));
        var activeById = active.ToDictionary(item => item.Id);
        var targets = pending.SelectMany(item => item.Request.Targets).Concat(active.Select(item => item.Target))
            .DistinctBy(target => target.Pair).Where(target => fresh.ContainsKey(target.Pair)).ToArray();
        var nodes = targets.GroupBy(target => target.PhysicalNode).ToDictionary(group => group.Key, group => group.ToArray());
        var events = new PriorityQueue<Action, DateTimeOffset>();
        var unknown = eligible.Any(target => fresh[target.Pair].Resources is null);
        var loads = new Dictionary<(string Node, string Model), DateTimeOffset?>();
        var nextManagement = new Dictionary<string, DateTimeOffset?>();

        double? Prepare(DispatchTarget target, DateTimeOffset from, double? delay)
        {
            if (fresh.GetValueOrDefault(target.Pair)?.IsResident == true)
            {
                return 0;
            }

            var key = target.PhysicalModel(fresh.GetValueOrDefault(target.Pair)?.CanonicalModel);
            if (loads.TryGetValue(key, out var inProgress))
            {
                return inProgress is { } ends ? Math.Max(0, (ends - from).TotalSeconds) : null;
            }

            var available = nextManagement.TryGetValue(key.Node, out var next) ? next : from;
            if (available is null || delay is not (>= 0 and <= 21600))
            {
                loads[key] = null;
                nextManagement[key.Node] = null;
                return null;
            }

            var done = (available > from ? available.Value : from).AddSeconds(delay.Value);
            loads[key] = done;
            nextManagement[key.Node] = done;
            var seconds = (done - from).TotalSeconds;
            At(seconds, from, () =>
            {
                loads.Remove(key);
                Warm(target, nodes, fresh);
            });
            return seconds;
        }

        void At(double? delay, DateTimeOffset from, Action change)
        {
            if (delay is >= 0 and <= 21600)
            {
                events.Enqueue(change, from.AddSeconds(delay.Value));
            }
            else
            {
                unknown |= delay is null;
            }
        }

        foreach (var routes in nodes.Values)
        {
            var resources = fresh[routes[0].Pair].Resources;
            foreach (var model in resources?.Models.Where(model => model.Occupied && model.ConsumesSlots && model.BusySlots != 0) ?? [])
            {
                // Matches finish with their lease. Only excess observations need a separate timer.
                var matching = leased.Values.Count(lease => lease.Executing && lease.Node == routes[0].PhysicalNode &&
                    lease.Model == model.Id);
                if (model.BusySlots <= matching) continue;
                var samples = routes.Where(target => (fresh[target.Pair].CanonicalModel ?? target.BackendModel) == model.Id)
                    .Select(target => timing.GetValueOrDefault(target.Pair)?.ExecutionSeconds).Max();
                At(model.BusySlots.HasValue ? samples : null, now, () =>
                {
                    UpdateNode(routes, fresh, item => item.Id == model.Id ? item with { BusySlots = 0, Reclaimable = true } : item);
                });
            }
        }

        foreach (var lease in leased.Values.OrderBy(lease => activeById.GetValueOrDefault(lease.SubmissionId)?.AssignedAt))
        {
            if (!activeById.TryGetValue(lease.SubmissionId, out var item))
            {
                unknown = true;
                continue;
            }

            var sample = timing.GetValueOrDefault(item.Target.Pair);
            if (item.DispatchedAt is { } dispatched)
            {
                At(Remaining(sample?.ExecutionSeconds, now, dispatched), now, () =>
                {
                    lease.Dispose();
                    if (lease.Executing && nodes.TryGetValue(lease.Node, out var routes))
                    {
                        UpdateNode(routes, fresh, model => model.Id == lease.Model && model.BusySlots > 0
                            ? model with { BusySlots = model.BusySlots - 1, Reclaimable = model.BusySlots == 1 }
                            : model);
                    }
                });
                continue;
            }
            var load = Prepare(item.Target, now, Remaining(sample?.LoadSeconds, now, item.AssignedAt));
            At(load + sample?.ExecutionSeconds, now, lease.Dispose);
        }

        var cursor = now;
        while (cursor - now <= Horizon)
        {
            while (events.TryPeek(out var change, out var due) && due <= cursor)
            {
                events.Dequeue();
                change();
            }

            var projected = Project(fresh);
            var requests = pending.Where(item => item.EligibleAt <= cursor).Select(item => item.Request with
            {
                Targets = item.Request.Targets.Where(target => projected.ContainsKey(target.Pair) &&
                    (item.DeferredUntil?.GetValueOrDefault(target.Pair) ?? now) <= cursor).ToArray()
            });
            var ranked = DispatchRanking.Rank(requests, projected, scheduler.Affinity, cursor,
                target => timing.GetValueOrDefault(target.Pair)?.RecentLoadSeconds is double seconds ? TimeSpan.FromSeconds(seconds) : null,
                target => scheduler.ResidencyGenerations?.GetValueOrDefault(target.PhysicalNode) ?? 0);
            foreach (var allocation in simulated.Allocate(ranked, projected))
            {
                var dispatch = allocation.Dispatch;
                var target = dispatch.Target;
                var sample = timing.GetValueOrDefault(target.Pair);
                var load = Prepare(target, cursor, sample?.LoadSeconds);
                if (dispatch.Submission.Id == arrival.Submission.Id)
                {
                    return load is { } seconds
                        ? new(now, rigs, (cursor - now).TotalSeconds + seconds, null)
                        : Unavailable("insufficient_timing_data");
                }

                pending.RemoveAll(work => work.Request.Submission.Id == dispatch.Submission.Id);
                At(load + sample?.ExecutionSeconds, cursor, allocation.Lease.Dispose);
            }
            var nextEvent = events.TryPeek(out _, out var eventTime) ? eventTime : DateTimeOffset.MaxValue;
            var nextArrival = pending.SelectMany(item => (item.DeferredUntil?.Values ?? []).Append(item.EligibleAt))
                .Where(time => time > cursor).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
            cursor = nextEvent < nextArrival ? nextEvent : nextArrival;
        }
        return Unavailable(unknown ? "insufficient_timing_data" : "capacity_unavailable");
    }

    private static double? Remaining(double? seconds, DateTimeOffset now, DateTimeOffset started) =>
        seconds is { } duration ? Math.Max(Math.Min(1, duration), duration - Math.Max(0, (now - started).TotalSeconds)) : null;

    private static Dictionary<DispatchPair, DispatchObservation> Project(Dictionary<DispatchPair, DispatchObservation> fresh)
    {
        var snapshot = new Dictionary<DispatchPair, DispatchObservation>();
        foreach (var (pair, item) in fresh.Where(entry => entry.Value.CanDispatch == true || entry.Value.CanPrepareWhenFree))
        {
            var resources = item.Resources;
            if (resources is null || resources.Models.Any(model => model.Occupied && model.ConsumesSlots && model.BusySlots is null))
            {
                continue;
            }
            var free = resources.MaxSlots - resources.Models.Sum(model => (long)(model.BusySlots ?? 0));
            var model = resources.Models.FirstOrDefault(model => model.Id == item.CanonicalModel);
            var modelFree = (model?.TotalSlots ?? resources.MaxSlots) - (model?.BusySlots ?? 0);
            snapshot.Add(pair, item with
            {
                ValidUntil = null, CanDispatch = true, AvailableSlots = (int)Math.Clamp(Math.Min(free, modelFree), 0, int.MaxValue)
            });
        }
        return snapshot;
    }

    private static void Warm(DispatchTarget target, Dictionary<string, DispatchTarget[]> nodes,
        Dictionary<DispatchPair, DispatchObservation> observations)
    {
        if (!observations.TryGetValue(target.Pair, out var item) || item.IsResident == true)
        {
            return;
        }
        var canonical = item.CanonicalModel ?? target.BackendModel;
        var routes = nodes[target.PhysicalNode];
        var resources = item.Resources;
        var occupied = resources?.Models.Where(model => model.Occupied).ToArray() ?? [];
        var candidate = resources?.Models.FirstOrDefault(model => model.Id == canonical);
        var wouldEvict = candidate?.Occupied != true && resources is not null &&
            (resources.MaxResidentModels is > 0 && occupied.Length >= resources.MaxResidentModels ||
             resources.MemoryBudgetMiB is { } budget &&
             occupied.Sum(model => (long)(model.EstimatedMemoryMiB ?? 0)) + (candidate?.EstimatedMemoryMiB ?? 0) > budget);
        if (wouldEvict)
        {
            var evictable = occupied.Where(model => model.Reclaimable && model.Id != canonical).Select(model => model.Id).ToHashSet();
            foreach (var route in routes.Where(route => evictable.Contains(observations[route.Pair].CanonicalModel ?? route.BackendModel)))
            {
                observations[route.Pair] = observations[route.Pair] with { IsResident = false };
            }
            UpdateNode(routes, observations, model => evictable.Contains(model.Id) ? model with { Occupied = false } : model);
        }
        foreach (var route in routes.Where(route => (observations[route.Pair].CanonicalModel ?? route.BackendModel) == canonical))
        {
            observations[route.Pair] = observations[route.Pair] with { IsResident = true, IsLoading = false };
        }
        UpdateNode(routes, observations, model => model.Id == canonical ? model with { Occupied = true, Reclaimable = true, BusySlots = 0, ConsumesSlots = true } : model);
    }

    private static void UpdateNode(DispatchTarget[] routes, Dictionary<DispatchPair, DispatchObservation> observations,
        Func<ModelCapacity, ModelCapacity> update)
    {
        foreach (var route in routes)
        {
            var item = observations[route.Pair];
            if (item.Resources is { } resource)
            {
                observations[route.Pair] = item with { Resources = resource with { Models = resource.Models.Select(update).ToArray() } };
            }
        }
    }
}
