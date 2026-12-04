using Tokueue.InferenceClient;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed class FleetObserver(
    RoutingConfiguration routing,
    IInferenceMachineClient machineClient,
    DispatchObservations publisher,
    TimeProvider clock,
    ILogger<FleetObserver> logger) : BackgroundService
{
    private readonly Lock publicationLock = new();
    private readonly Dictionary<DispatchPair, DispatchObservation> latest = new();

    public static IReadOnlyDictionary<DispatchPair, DispatchObservation> InitialSnapshot(RoutingConfiguration routing) =>
        routing.Models.SelectMany(model => model.Value.Nodes.Select(node => new DispatchPair(node, model.Key)))
            .ToDictionary(pair => pair, _ => new DispatchObservation(CanDispatch: false));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var (pair, observation) in InitialSnapshot(routing))
        {
            latest.Add(pair, observation);
        }

        using var limit = new SemaphoreSlim(routing.Observation.MaxConcurrentProbes);
        await Task.WhenAll(routing.Nodes.Select(node => ObserveNodeAsync(node.Key, node.Value, limit, stoppingToken)));
    }

    private async Task ObserveNodeAsync(string id, RoutingNode node, SemaphoreSlim limit, CancellationToken stoppingToken)
    {
        var models = routing.Models.Where(model => model.Value.Nodes.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
        using var timer = new PeriodicTimer(routing.Observation.PollInterval, clock);
        do
        {
            await limit.WaitAsync(stoppingToken);
            MachineObservation observation;
            try
            {
                observation = await ProbeAsync(id, node.BaseUrl, stoppingToken);
            }
            finally
            {
                limit.Release();
            }

            lock (publicationLock)
            {
                foreach (var (pair, projected) in Project(id, node, models, observation, routing.Observation, latest))
                {
                    latest[pair] = projected;
                }
                publisher.Publish(latest);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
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
        IReadOnlyDictionary<DispatchPair, DispatchObservation> previous)
    {
        var occupied = machine.Models.Where(model => model.Residency is
            MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping or MachineResidency.Unknown).ToArray();
        var estimates = occupied.Select(model => models.Where(configured => Matches(model, configured.Value.BackendModel))
            .Max(configured => configured.Value.EstimatedMemoryMiB)).ToArray();
        var knownMiB = estimates.Sum(size => (long)(size ?? 0));
        var overBudget = node.MemoryBudgetMiB is int budget && knownMiB > budget;
        double? pressure = node.MemoryBudgetMiB is int measuredBudget && estimates.All(size => size.HasValue)
            ? Math.Min(1, (double)knownMiB / measuredBudget)
            : null;
        var nodeBusy = occupied.Sum(model => (long)(model.BusySlots ?? 0));
        var nodeFree = (int)Math.Max(0, node.MaxSlots - nodeBusy);
        var ready = machine.Availability == MachineAvailability.Ready;
        var expires = machine.ObservedAt + settings.PollInterval + settings.ProbeTimeout;

        foreach (var (id, model) in models)
        {
            var pair = new DispatchPair(nodeId, id);
            var report = machine.Models.FirstOrDefault(observed => Matches(observed, model.BackendModel));
            var resident = ready && report?.Residency == MachineResidency.Loaded;
            var serving = ready && report?.Residency is MachineResidency.Loaded or MachineResidency.Sleeping;
            var preparable = ready && machine.Mode == MachineMode.Router && nodeFree > 0 &&
                report?.Residency is MachineResidency.Registered or MachineResidency.Loading or MachineResidency.Failed;
            var available = report?.TotalSlots is int total && report.BusySlots is int busy
                ? Math.Min(nodeFree, Math.Max(0, total - busy))
                : Math.Min(nodeFree, report?.TotalSlots ?? node.MaxSlots);
            var context = model.ContextTokens is int max && report?.ContextTokens is int observed
                ? Math.Min(max, observed)
                : report?.ContextTokens ?? model.ContextTokens;
            var prior = previous.GetValueOrDefault(pair);
            var generation = prior?.ResidencyGeneration ?? 0;
            if (prior?.IsResident == true && (!resident || prior.ValidUntil <= machine.ObservedAt))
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
                DisableAutoLoad: machine.Mode == MachineMode.Router,
                FixedModelMismatch: ready && machine.Mode == MachineMode.Fixed && report is null));
        }
    }

    private static bool Matches(MachineModel model, string backendModel) =>
        model.Id == backendModel || model.Aliases.Contains(backendModel, StringComparer.Ordinal);
}
