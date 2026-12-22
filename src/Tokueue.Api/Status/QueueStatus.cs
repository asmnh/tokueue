using System.Data;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api.Status;

internal sealed partial class PublicStatus
{
    // Real submissions use v4 GUIDs. A synthetic arrival sorts after an admission at the same instant.
    private static readonly Guid NewArrivalId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private sealed record QueueWait(string Latency, long Samples, double Median, double P90);
    private sealed record ObservedTiming(string Rig, string Model, double? Execution, double? Load);

    internal static string[] WaitReasons(DateTimeOffset now, SchedulerStatus? scheduler, long depth, long preparing,
        IEnumerable<ForecastWork> pending, DispatchCapacity reservations,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> fleet)
    {
        var reasons = new HashSet<string>();
        if (preparing > 0) reasons.Add("preparing");
        if (depth > preparing)
        {
            if (scheduler is null || now - scheduler.ObservedAt > SchedulerFreshness)
                reasons.Add("scheduler_stale");
            else
            {
                var unseen = depth - preparing;
                foreach (var item in pending)
                {
                    reasons.UnionWith(reservations.WaitReasons(item, fleet, now));
                    unseen--;
                }
                if (unseen > 0) reasons.Add(scheduler.Truncated ? "sample_limit" : "awaiting_scan");
            }
        }
        return reasons.Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<IResult> QueueAsync(string? groupLabel, SubmissionMode? mode, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var since = now.AddHours(-24);
        var fleet = frame.Observations;
        var scheduler = dispatch.Latest;
        var reservations = capacity.Snapshot();
        var active = dispatch.Active;
        var group = groupLabel is null ? null : routing.Groups.Keys.First(value => GroupLabel(value) == groupLabel);
        var modeValue = mode?.ToString();
        await using var database = await DatabaseAsync(token);
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var queued = database.Submissions
            .Where(item => access.Admin || access.Keys.Contains(item.ApiKeyId))
            .Where(item => item.Status == ExecutionStatus.Queued && (group == null || item.ModelGroup.ToLower() == group.ToLower()) &&
                (mode == null || item.Mode == mode));
        var queue = await queued.GroupBy(item => item.ExpectedLatency)
            .Select(items => new { Latency = items.Key, Depth = items.LongCount(), Oldest = items.Min(item => item.AcceptedAt) })
            .ToDictionaryAsync(item => item.Latency, token);

        var transitioning = active.Where(item => item.DispatchedAt is null &&
            (group is null || item.ModelGroup.Equals(group, StringComparison.OrdinalIgnoreCase)) && (mode is null || item.Mode == mode)).ToArray();
        var rows = await ActiveRowsAsync(database, transitioning, token);
        var preparing = transitioning.Where(item => rows.ContainsKey(item.Id)).ToArray();
        var marking = preparing.Where(item => rows[item.Id].Status == ExecutionStatus.Dispatching).ToArray();

        // Match only the bounded scheduler sample to rows visible to this dashboard user and filter.
        var work = scheduler?.Queue ?? [];
        var workIds = work.Select(item => item.Request.Submission.Id).ToArray();
        var visible = queue.Count == 0 || workIds.Length == 0 ? [] :
            await queued.Where(item => workIds.Contains(item.Id)).Select(item => item.Id).ToHashSetAsync(token);
        visible.ExceptWith(preparing.Select(item => item.Id));
        var pending = work.Where(item => visible.Contains(item.Request.Submission.Id))
            .ToLookup(item => item.Request.Submission.ExpectedLatency);

        var waits = await database.Database.SqlQuery<QueueWait>($"""
            SELECT "LatencyClass" AS "Latency", count(*) AS "Samples",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "QueueSeconds") AS "Median",
                percentile_cont(0.9) WITHIN GROUP (ORDER BY "QueueSeconds") AS "P90"
            FROM "StatusExecutions"
            WHERE ({access.Admin} OR "ApiKeyId" = ANY({access.Keys})) AND "DispatchedAt" >= {since} AND "DispatchedAt" <= {now} AND "QueueSeconds" IS NOT NULL
              AND ({groupLabel}::text IS NULL OR lower("ModelGroup") = lower({groupLabel}::text))
              AND ({modeValue}::text IS NULL OR "Mode" = {modeValue}::text)
            GROUP BY "LatencyClass"
            """).ToListAsync(token);
        // The forecast simulates all work sharing the fleet. Only aggregate durations feed that simulation.
        var samples = await database.Database.SqlQuery<ObservedTiming>($"""
            WITH execution AS (
                SELECT "Rig", "Model", percentile_cont(0.5) WITHIN GROUP (ORDER BY "ExecutionSeconds") AS duration
                FROM "StatusExecutions" WHERE "AssignedAt" >= {since} AND "AssignedAt" <= {now} AND "ExecutionSeconds" > 0
                GROUP BY "Rig", "Model"
            ), loads AS (
                SELECT "Rig", "Model", percentile_cont(0.5) WITHIN GROUP (ORDER BY "DurationSeconds") AS duration
                FROM "StatusLoads" WHERE "ObservedAt" >= {since} AND "ObservedAt" <= {now}
                GROUP BY "Rig", "Model"
            )
            SELECT "Rig", "Model", execution.duration AS "Execution", loads.duration AS "Load"
            FROM execution FULL JOIN loads USING ("Rig", "Model")
            """).ToListAsync(token);
        await snapshot.CommitAsync(token);

        var timingByLabel = samples.ToDictionary(item => (item.Rig, item.Model));
        var timing = fleet.Keys.ToDictionary(pair => pair, pair =>
        {
            var sample = timingByLabel.GetValueOrDefault((RigLabel(pair.NodeId), ModelLabel(pair.ModelId)));
            var target = routing.Models.TryGetValue(pair.ModelId, out var model) && routing.Nodes.TryGetValue(pair.NodeId, out var node)
                ? new DispatchTarget(pair.NodeId, pair.ModelId, node.BaseUrl, fleet[pair].CanonicalModel ?? model.BackendModel) : null;
            var recent = target is not null ? residency.RecentLoadTime(target)?.TotalSeconds : null;
            return new ForecastTiming(sample?.Execution, sample?.Load ?? recent, recent);
        });
        var targets = (group is null ? routing.Groups.Keys : [group]).SelectMany(id => routing.EnumerateTargets(id, []))
            .DistinctBy(target => target.Pair).ToArray();

        return Results.Ok(new
        {
            observedAt = now, observedWaitFrom = since, schedulerObservedAt = scheduler?.ObservedAt,
            fleetObservedAt = FleetState(fleet.Values, now).ObservedAt, modelGroup = groupLabel, mode = mode is { } value ? ModeLabel(value) : null,
            classes = Enum.GetValues<LatencyClass>().Select(latency =>
            {
                var known = queue.GetValueOrDefault(latency);
                var recentlyMarked = marking.Where(item => item.LatencyClass == latency).ToArray();
                var oldest = recentlyMarked.Select(item => (DateTimeOffset?)item.AcceptedAt).Append(known?.Oldest).Min();
                var observed = waits.SingleOrDefault(item => item.Latency == latency.ToString());
                var synthetic = new QueuedSubmission(NewArrivalId, Guid.Empty, Guid.Empty, now, latency, null, null, true);
                var depth = (known?.Depth ?? 0) + recentlyMarked.LongLength;
                var inPreparation = preparing.LongCount(item => item.LatencyClass == latency);
                return new
                {
                    latencyClass = latency.ToString(), depth, preparing = inPreparation, oldestSeconds = Age(now, oldest),
                    waitReasons = WaitReasons(now, scheduler, depth, inPreparation, pending[latency], reservations, fleet),
                    observedWait = new { samples = observed?.Samples ?? 0, medianSeconds = observed?.Median, p90Seconds = observed?.P90 },
                    forecast = QueueForecast.Estimate(new(synthetic, targets), now, scheduler, fleet, reservations, active, timing)
                };
            }).ToArray()
        });
    }
}
