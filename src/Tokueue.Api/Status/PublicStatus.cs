using System.Data;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api.Status;

internal sealed partial class PublicStatus(
    IDbContextFactory<TokueueDbContext> factory, StatusSettings settings,
    DispatchObservations observations, DispatchCapacity capacity, DispatchStatus dispatch, ModelResidency residency, TimeProvider clock, DashboardAccess access)
{
    private readonly FleetSnapshot frame = observations.Current;
    private RoutingConfiguration routing => (RoutingConfiguration)frame.Routes!;
    private static readonly TimeSpan SchedulerFreshness = TimeSpan.FromSeconds(4);
    private const string OtherSources = "Other sources";

    private sealed record SourceCount(string Source, long Count, DateTimeOffset Oldest);
    private sealed record ActiveRow(Guid Id, string Source, ExecutionStatus Status);
    private sealed record Route(string Source, string? Rig, string? Model, string Phase, long Count);
    private sealed record ObservationState(DateTimeOffset? ObservedAt, double? AgeSeconds, bool Fresh, string Availability);

    public bool HasGroup(string label) => routing.Groups.Keys.Any(group => GroupLabel(group) == label);

    public async Task<IResult> HealthAsync(CancellationToken token)
    {
        await using var database = await DatabaseAsync(token);
        bool available;
        try
        {
            available = await database.StatusCoverage.AnyAsync(token);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            available = false;
        }
        var now = clock.GetUtcNow();
        var lastScan = dispatch.Latest?.ObservedAt;
        var schedulerFresh = lastScan is { } time && now - time <= SchedulerFreshness;
        return Results.Ok(new
        {
            observedAt = now, routerReady = available && schedulerFresh, databaseAvailable = available,
            scheduler = new { observedAt = lastScan, ageSeconds = Age(now, lastScan), fresh = schedulerFresh },
            fleet = MachineState(now)
        });
    }

    public async Task<IResult> LiveAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var fleet = frame.Observations;
        var reservations = capacity.Snapshot();
        var active = dispatch.Active;
        await using var database = await DatabaseAsync(token);
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var rows = await ActiveRowsAsync(database, active, token);
        var open = ActiveItems(active, rows).ToArray();
        var assigned = open.Select(item => item.Dispatch.Id).ToArray();
        var waiting = await database.Database.SqlQuery<SourceCount>($"""
            WITH ranked AS (
                SELECT a."Source", count(*) AS volume, min(s."AcceptedAt") AS oldest,
                    row_number() OVER (ORDER BY count(*) DESC, a."Source") AS rank
                FROM "Submissions" s JOIN "StatusAdmissions" a ON a."SubmissionId" = s."Id"
                WHERE ({access.Admin} OR s."ApiKeyId" = ANY({access.Keys})) AND s."Status" = 'Queued' AND NOT (s."Id" = ANY({assigned}))
                GROUP BY a."Source"
            ), collapsed AS (
                SELECT CASE WHEN rank <= 128 THEN "Source" ELSE {OtherSources} END AS source,
                    volume, oldest FROM ranked
            )
            SELECT source AS "Source", sum(volume)::bigint AS "Count", min(oldest) AS "Oldest"
            FROM collapsed GROUP BY source
            """).ToListAsync(token);
        var callbacks = await database.CallbackDeliveries.Where(item =>
                item.Status == DeliveryStatus.Pending || item.Status == DeliveryStatus.Delivering)
            .Join(database.Submissions.Where(s => access.Admin || access.Keys.Contains(s.ApiKeyId)), delivery => delivery.SubmissionId, submission => submission.Id, (_, submission) => submission.CompletedAt)
            .GroupBy(_ => 1).Select(group => new { Count = group.LongCount(), Oldest = group.Min() }).SingleOrDefaultAsync(token);
        await snapshot.CommitAsync(token);

        var routes = waiting.Select(item => new Route(item.Source, null, null, "queued", item.Count))
            .Concat(open.GroupBy(item => new
            {
                item.Source, Rig = RigLabel(item.Dispatch.Target.NodeId), Model = ModelLabel(item.Dispatch.Target.ModelId),
                Phase = Phase(item.Dispatch)
            }).Select(group => new Route(group.Key.Source, group.Key.Rig, group.Key.Model, group.Key.Phase, group.LongCount())))
            .OrderBy(item => item.Source).ThenBy(item => item.Rig).ThenBy(item => item.Model).ThenBy(item => item.Phase).ToArray();

        var preparing = open.Where(item => item.Dispatch.DispatchedAt is null).ToArray();
        var oldest = waiting.Select(item => (DateTimeOffset?)item.Oldest).Concat(preparing.Select(item => (DateTimeOffset?)item.Dispatch.AcceptedAt))
            .DefaultIfEmpty().Min();
        var rigs = routing.Nodes.Select(node =>
        {
            var entries = fleet.Where(pair => string.Equals(pair.Key.NodeId, node.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var report = frame.Nodes.FirstOrDefault(n => n.NodeId == RigLabel(node.Key));
            var state = report == null ? FleetState(entries.Select(pair => pair.Value), now) :
                FleetState([new(ObservedAt: report.ObservedAt, ValidUntil: report.ValidUntil, MachineReady: report.Ready)], now);
            var resources = entries.Select(pair => pair.Value.Resources).FirstOrDefault(resource => resource is not null);
            var occupied = resources?.Models.Where(model => model.Occupied && model.ConsumesSlots).ToArray();
            long? busy = state.Fresh && entries.Any(pair => pair.Value.MachineReady) &&
                occupied is not null && occupied.All(model => model.BusySlots.HasValue)
                ? occupied.Sum(model => (long)model.BusySlots!.Value) : null;
            return new
            {
                rig = RigLabel(node.Key), observation = state,
                slots = new
                {
                    capacity = resources?.MaxSlots ?? node.Value.MaxSlots, busy,
                    reserved = open.Count(item => item.Dispatch.Target.PhysicalNode == DispatchTarget.PhysicalNodeKey(node.Value.BaseUrl))
                },
                models = entries.Select(pair =>
                {
                    var model = routing.Models[pair.Key.ModelId];
                    var target = new DispatchTarget(node.Key, pair.Key.ModelId, node.Value.BaseUrl, model.BackendModel);
                    var availability = reservations.Inspect(target, pair.Value, now);
                    return new
                    {
                        model = ModelLabel(pair.Key.ModelId), state = Residency(pair.Value),
                        ModelLimits.ForTarget(model, pair.Value, now).ContextLength,
                        availableSlots = pair.Value.MachineReady && state.Fresh ? pair.Value.AvailableSlots : null,
                        dispatchableSlots = availability.Free, blockedReason = availability.Reason
                    };
                }).OrderBy(item => item.model)
            };
        }).OrderBy(item => item.rig).ToArray();

        return Results.Ok(new
        {
            observedAt = now, fleet = MachineState(now), catalogVersion = routing.Version,
            inventory = access.Admin ? frame.Nodes : null, queued = waiting.Sum(item => item.Count) + preparing.LongLength,
            preparing = preparing.LongLength, running = open.LongLength - preparing.LongLength, oldestQueuedSeconds = Age(now, oldest),
            callbacks = new { backlog = callbacks?.Count ?? 0, oldestPendingSeconds = Age(now, callbacks?.Oldest) },
            sources = routes.GroupBy(item => item.Source).Select(group => new { source = group.Key, count = group.Sum(item => item.Count) }),
            rigs, routes, modelGroups = routing.Groups.Keys.Select(GroupLabel).Order(),
            modelLimits = routing.Groups.Keys.Select(alias =>
            {
                var limits = ModelLimits.ForGroup(routing, alias, fleet, now);
                return new { modelGroup = GroupLabel(alias), limits.ContextLength, limits.MaxInputTokens, limits.MaxOutputTokens };
            }).OrderBy(item => item.modelGroup)
        });
    }

    public async Task<IResult> RunningAsync(string? source, string? rig, string? model, int? requestedLimit,
        bool queued, bool past, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        bool Matches(ActiveDispatch job) => (rig is null || RigLabel(job.Target.NodeId) == rig) &&
            (model is null || ModelLabel(job.Target.ModelId) == model);
        var active = dispatch.Active.Where(Matches).ToArray();
        await using var database = await DatabaseAsync(token);
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var rows = await ActiveRowsAsync(database, active, token);
        var requests = ActiveItems(active, rows).Where(item => source is null || item.Source == source)
            .OrderBy(item => item.Dispatch.AcceptedAt).ThenBy(item => item.Dispatch.Id)
            .Select(item => Describe(item.Dispatch, item.Source, Phase(item.Dispatch), now)).ToList();

        if (past)
        {
            var recent = dispatch.Recent.Where(Matches).ToArray();
            var ids = recent.Select(job => job.Id).ToArray();
            var outcomes = await database.StatusAdmissions.AsNoTracking()
                .Where(a => ids.Contains(a.SubmissionId) && a.CompletedAt != null &&
                    (access.Admin || a.ApiKeyId.HasValue && access.Keys.Contains(a.ApiKeyId.Value)) &&
                    (source == null || a.Source == source))
                .ToDictionaryAsync(a => a.SubmissionId, token);
            foreach (var job in recent)
            {
                if (outcomes.TryGetValue(job.Id, out var admission))
                {
                    var terminal = admission.Outcome == ExecutionStatus.Abandoned
                        ? job with { Result = null, FirstTokenSeconds = admission.FirstTokenSeconds }
                        : job;
                    requests.Add(Describe(terminal, admission.Source, admission.Outcome.ToString().ToLowerInvariant(),
                        admission.CompletedAt!.Value));
                }
            }
        }

        // Keep all active and retained rows visible by default, with a bounded page of queued work.
        var limit = requestedLimit ?? Math.Max(100, requests.Count + (queued ? 100 : 0));
        if (queued && rig is null && model is null && requests.Count <= limit)
        {
            var assigned = rows.Keys.ToArray();
            var waiting = await (from s in database.Submissions
                join a in database.StatusAdmissions on s.Id equals a.SubmissionId
                where s.Status == ExecutionStatus.Queued && !assigned.Contains(s.Id) &&
                    (access.Admin || access.Keys.Contains(s.ApiKeyId)) && (source == null || a.Source == source)
                orderby s.AcceptedAt, s.Id
                select new { a.Source, s.ExpectedLatency, s.Mode, s.ModelGroup, s.AcceptedAt,
                    s.InputBytes, s.EstimatedPromptTokens, s.RequestedCompletionTokens })
                .Take(limit + 1 - requests.Count).ToListAsync(token);
            requests.AddRange(waiting.Select(s => new
            {
                s.Source, rig = (string?)null, model = (string?)null, modelGroup = GroupLabel(s.ModelGroup),
                latencyClass = s.ExpectedLatency.ToString(), mode = ModeLabel(s.Mode), phase = "queued", s.AcceptedAt,
                dispatchedAt = (DateTimeOffset?)null, totalSeconds = Age(now, s.AcceptedAt), queueWaitSeconds = Age(now, s.AcceptedAt),
                executionSeconds = (double?)null, s.InputBytes, estimatedInputTokens = s.EstimatedPromptTokens,
                requestedOutputLimit = s.RequestedCompletionTokens, firstTokenSeconds = (double?)null,
                generatedTokens = (long?)null, outputTokensPerSecond = (double?)null
            }));
        }
        await snapshot.CommitAsync(token);
        return Results.Ok(new { observedAt = now, limit, truncated = requests.Count > limit, requests = requests.Take(limit) });
    }

    private static object Describe(ActiveDispatch job, string source, string phase, DateTimeOffset end) => new
    {
        source, rig = RigLabel(job.Target.NodeId), model = ModelLabel(job.Target.ModelId),
        modelGroup = GroupLabel(job.ModelGroup), latencyClass = job.LatencyClass.ToString(),
        mode = ModeLabel(job.Mode), phase, job.AcceptedAt, job.DispatchedAt,
        totalSeconds = Age(end, job.AcceptedAt), queueWaitSeconds = Age(job.DispatchedAt ?? end, job.AcceptedAt),
        executionSeconds = job.Result?.ExecutionSeconds ?? Age(end, job.DispatchedAt),
        job.Demand.InputBytes, estimatedInputTokens = job.Demand.EstimatedPromptTokens,
        requestedOutputLimit = job.Demand.RequestedCompletionTokens, job.FirstTokenSeconds,
        generatedTokens = job.Result?.OutputTokens, outputTokensPerSecond = job.Result?.DecodeTokensPerSecond
    };

    private async Task<TokueueDbContext> DatabaseAsync(CancellationToken token)
    {
        var database = await factory.CreateDbContextAsync(token);
        database.Database.SetCommandTimeout(5);
        return database;
    }

    private async Task<Dictionary<Guid, ActiveRow>> ActiveRowsAsync(TokueueDbContext database,
        ActiveDispatch[] active, CancellationToken token)
    {
        if (active.Length == 0)
        {
            return [];
        }
        var ids = active.Select(item => item.Id).ToArray();
        return await database.Submissions.AsNoTracking().Where(item => ids.Contains(item.Id) &&
                (access.Admin || access.Keys.Contains(item.ApiKeyId)) &&
                (item.Status == ExecutionStatus.Queued || item.Status == ExecutionStatus.Dispatching))
            .Join(database.StatusAdmissions, item => item.Id, status => status.SubmissionId,
                (item, status) => new ActiveRow(item.Id, status.Source, item.Status))
            .ToDictionaryAsync(item => item.Id, token);
    }

    private static IEnumerable<(ActiveDispatch Dispatch, string Source)> ActiveItems(
        ActiveDispatch[] active, Dictionary<Guid, ActiveRow> rows) =>
        active.Where(item => rows.TryGetValue(item.Id, out var row) &&
            (item.DispatchedAt is null || row.Status == ExecutionStatus.Dispatching))
            .Select(item => (item, rows[item.Id].Source));

    private static string Phase(ActiveDispatch job) => job.DispatchedAt.HasValue ? "running" : "preparing";
    private static string ModeLabel(SubmissionMode mode) => mode == SubmissionMode.Synchronous ? "sync" : "async";
    private static string RigLabel(string value) => StatusLabel.Routing(value, "rig");
    private static string ModelLabel(string value) => StatusLabel.Routing(value, "model");
    private static string GroupLabel(string value) => StatusLabel.Routing(value, "group");

    private static double? Age(DateTimeOffset now, DateTimeOffset? time) =>
        time is { } observed ? Math.Max(0, (now - observed).TotalSeconds) : null;

    private static string Residency(DispatchObservation item) => item.IsLoading ? "loading" :
        item.IsResident == true ? "resident" : item.IsSleeping ? "sleeping" : item.MachineReady ? "cold" : "unknown";

    private ObservationState MachineState(DateTimeOffset now) =>
        FleetState(frame.Nodes.Select(n => new DispatchObservation(ObservedAt: n.ObservedAt, ValidUntil: n.ValidUntil, MachineReady: n.Ready)), now);

    private static ObservationState FleetState(IEnumerable<DispatchObservation> observations, DateTimeOffset now)
    {
        var entries = observations.ToArray();
        var oldest = entries.Select(item => item.ObservedAt).DefaultIfEmpty().Min();
        var fresh = oldest.HasValue && entries.All(item => item.ValidUntil > now);
        var ready = entries.Where(item => item.ValidUntil > now).Count(item => item.MachineReady);
        var availability = ready == 0 ? (fresh ? "unavailable" : "unknown") :
            ready == entries.Length ? "available" : "degraded";
        return new(oldest, Age(now, oldest), fresh, availability);
    }
}
