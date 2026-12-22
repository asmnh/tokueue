using Tokueue.InferenceClient;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed class FleetObserver(
    RoutingConfiguration routing,
    IInferenceMachineClient machineClient,
    DispatchObservations publisher,
    TimeProvider clock,
    ILogger<FleetObserver> logger,
    Action<StatusSlots>? observeSlots = null,
    IdleModelReconciliation? idleModels = null) : BackgroundService
{
    private readonly Lock publicationLock = new();
    private readonly FleetCatalog catalog = new(routing, clock.GetUtcNow());

    public static IReadOnlyDictionary<DispatchPair, DispatchObservation> InitialSnapshot(RoutingConfiguration routing) =>
        routing.Models.SelectMany(model => model.Value.Nodes.Select(node => new DispatchPair(node, model.Key)))
            .ToDictionary(pair => pair, _ => new DispatchObservation(CanDispatch: false));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var limit = new SemaphoreSlim(routing.Observation.MaxConcurrentProbes);
        var physicalNodes = routing.Nodes.GroupBy(node => DispatchTarget.PhysicalNodeKey(node.Value.BaseUrl), StringComparer.Ordinal);
        await Task.WhenAll(physicalNodes.Select(nodes => ObserveNodeAsync(nodes, limit, stoppingToken)));
    }

    private async Task ObserveNodeAsync(
        IGrouping<string, KeyValuePair<string, RoutingNode>> nodes, SemaphoreSlim limit, CancellationToken stoppingToken)
    {
        var first = nodes.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase).First();
        var physical = first.Value with
        {
            MaxSlots = nodes.Min(node => node.Value.MaxSlots),
            MemoryBudgetMiB = nodes.Min(node => node.Value.MemoryBudgetMiB)
        };
        long? sampledMinute = null;
        var idleCheck = Task.CompletedTask;
        using var timer = new PeriodicTimer(routing.Observation.PollInterval, clock);
        try
        {
            do
            {
                await limit.WaitAsync(stoppingToken);
                MachineObservation observation;
                try
                {
                    observation = await ProbeAsync(first.Key, physical.BaseUrl, stoppingToken);
                }
                finally
                {
                    limit.Release();
                }

                stoppingToken.ThrowIfCancellationRequested();
                RoutingFrame frame;
                lock (publicationLock)
                {
                    frame = catalog.Observe(first.Key, observation, clock.GetUtcNow());
                    publisher.Publish(frame);
                }

                var minute = observation.ObservedAt.UtcTicks / TimeSpan.TicksPerMinute;
                if (sampledMinute != minute)
                {
                    sampledMinute = minute;
                    var busy = ObservedBusy(observation);
                    foreach (var id in nodes.Select(n => n.Key))
                    {
                        observeSlots?.Invoke(new StatusSlots(observation.ObservedAt, StatusLabel.Routing(id, "rig"),
                            physical.MaxSlots, busy is { } count ? Math.Min(physical.MaxSlots, count) : null));
                    }
                }

                if (idleModels is not null)
                {
                    var targets = frame.Routing.Models.SelectMany(model => model.Value.Nodes
                        .Where(id => nodes.Any(n => n.Key.Equals(id, StringComparison.OrdinalIgnoreCase)))
                        .Select(id => new DispatchTarget(id, model.Key, physical.BaseUrl, model.Value.BackendModel)
                            { Revision = model.Value.Revision })).ToArray();
                    idleCheck = idleModels.CheckAsync(physical.BaseUrl, observation, targets, stoppingToken);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        finally
        {
            await idleCheck;
        }
    }

    private static int? ObservedBusy(MachineObservation observation)
    {
        if (observation.Availability != MachineAvailability.Ready)
        {
            return null;
        }
        var active = observation.Models.Where(model => model.Residency is
            MachineResidency.Loaded or MachineResidency.Unknown).ToArray();
        return active.All(model => model.BusySlots.HasValue)
            ? (int)Math.Min(int.MaxValue, active.Sum(model => (long)model.BusySlots!.Value)) : null;
    }

    private async Task<MachineObservation> ProbeAsync(string id, Uri baseUrl, CancellationToken stoppingToken)
    {
        using var timeout = new CancellationTokenSource(routing.Observation.ProbeTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
        try
        {
            return await machineClient.ObserveAsync(baseUrl, deadline.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning("Probe failed for node {NodeId} ({ErrorType})", id, error.GetType().Name);
            return new MachineObservation(clock.GetUtcNow(), MachineMode.Unknown, MachineAvailability.Unavailable, null, []);
        }
    }

    public static IEnumerable<KeyValuePair<DispatchPair, DispatchObservation>> Project(
        string nodeId,
        RoutingNode node,
        IReadOnlyList<KeyValuePair<string, RoutingModel>> models,
        MachineObservation machine,
        ProbeSettings settings,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> previous,
        IReadOnlyList<KeyValuePair<string, RoutingModel>>? physicalModels = null, DateTimeOffset? now = null)
    {
        var inventory = machine.Models.Select(model =>
        {
            var configured = (physicalModels ?? models).Where(entry => Matches(model, entry.Value.BackendModel)).ToArray();
            return new ModelCapacity(model.Id, model.TotalSlots, model.BusySlots,
                RouterDiscovery.Estimate(model, configured.Max(entry => entry.Value.EstimatedMemoryMiB), node.DiscoverModels),
                model.Residency is MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping or MachineResidency.Unknown,
                !model.Pinned && configured.Length > 0 && (model.Residency == MachineResidency.Sleeping ||
                    (model.Residency == MachineResidency.Loaded && model.BusySlots == 0 && model.TotalSlots > 0)),
                ConsumesSlots: model.Residency is MachineResidency.Loaded or MachineResidency.Unknown)
                { MeasuredMiB = model.MeasuredMiB };
        }).ToArray();
        var free = node.DiscoverModels ? RouterDiscovery.Headroom(machine, settings.MemoryMaxAge, now ?? machine.ObservedAt) : null;
        var resources = new NodeCapacity(node.MaxSlots, node.MemoryBudgetMiB, machine.MaxResidentModels, Array.AsReadOnly(inventory))
            { AvailableMiB = free };
        var occupied = inventory.Where(model => model.Occupied).ToArray();
        var estimates = occupied.Select(model => model.EstimatedMemoryMiB).ToArray();
        var knownMiB = estimates.Sum(size => (long)(size ?? 0));
        var overBudget = node.MemoryBudgetMiB is int budget && knownMiB > budget;
        double? pressure = node.MemoryBudgetMiB is int measuredBudget && estimates.All(size => size.HasValue)
            ? Math.Min(1, (double)knownMiB / measuredBudget)
            : null;
        var nodeBusy = occupied.Sum(model => (long)(model.BusySlots ?? 0));
        var nodeFree = (int)Math.Max(0, node.MaxSlots - nodeBusy);
        var ready = machine.Availability == MachineAvailability.Ready;
        var expires = machine.ObservedAt + settings.PollInterval + settings.ProbeTimeout;

        if (node.DiscoverModels && expires - machine.ObservedAt > settings.DiscoveryMaxAge)
            expires = machine.ObservedAt + settings.DiscoveryMaxAge;

        foreach (var (id, model) in models)
        {
            var pair = new DispatchPair(nodeId, id);
            var report = machine.Models.FirstOrDefault(observed => observed.Id == model.BackendModel) ??
                machine.Models.FirstOrDefault(observed => observed.Aliases.Contains(model.BackendModel, StringComparer.Ordinal));
            var resident = ready && report?.Residency == MachineResidency.Loaded;
            var serving = resident || ready && !node.DiscoverModels && report?.Residency == MachineResidency.Sleeping;
            var canPrepareWhenFree = ready && (!node.DiscoverModels || free.HasValue) && machine.Mode == MachineMode.Router &&
                report is { Residency: MachineResidency.Loading } or
                    { ColdStartAllowed: true, Residency: MachineResidency.Registered or MachineResidency.Failed };
            var preparable = canPrepareWhenFree && nodeFree > 0;
            var available = report?.TotalSlots is int total && report.BusySlots is int busy
                ? Math.Min(nodeFree, Math.Max(0, total - busy))
                : Math.Min(nodeFree, report?.TotalSlots ?? node.MaxSlots);
            var context = model.ContextTokens is int max && report?.ContextTokens is int observed
                ? Math.Min(max, observed)
                : report?.ContextTokens ?? model.ContextTokens;
            if (node.DiscoverModels && report?.Profile is { } profile)
                context = Math.Min(context ?? int.MaxValue, profile.Context);
            var prior = previous.GetValueOrDefault(pair);
            var generation = prior?.ResidencyGeneration ?? 0;
            if (prior?.IsResident == true &&
                (!resident || prior.ValidUntil <= machine.ObservedAt || prior.CanonicalModel != report?.Id))
            {
                generation++;
            }

            yield return KeyValuePair.Create(pair, new DispatchObservation(
                IsResident: resident,
                EstimatedLoadTime: resident ? TimeSpan.Zero : model.EstimatedLoadTime,
                AvailableSlots: serving ? available : preparable ? 1 : 0,
                MemoryPressure: pressure,
                CanDispatch: (serving && !overBudget) || preparable,
                ContextTokens: ready ? context : null,
                ObservedAt: machine.ObservedAt,
                ValidUntil: expires,
                ResidencyGeneration: generation,
                FixedModelMismatch: ready && (machine.Mode == MachineMode.Fixed && report is null ||
                    node.DiscoverModels && (report is null || report.Residency == MachineResidency.Sleeping)),
                Resources: resources,
                CanonicalModel: report?.Id,
                IsLoading: ready && report?.Residency == MachineResidency.Loading,
                CanPrepareWhenFree: canPrepareWhenFree,
                MachineReady: ready,
                IsSleeping: ready && report?.Residency == MachineResidency.Sleeping)
            {
                MaxInputTokens = report?.MaxInputTokens,
                MaxOutputTokens = report?.MaxOutputTokens
            });
        }
    }

    private static bool Matches(MachineModel model, string backendModel) =>
        model.Id == backendModel || model.Aliases.Contains(backendModel, StringComparer.Ordinal);
}
