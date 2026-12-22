using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Tokueue.Core;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed record RoutingFrame(RoutingConfiguration Routing,
    IReadOnlyDictionary<DispatchPair, DispatchObservation> Observations, IReadOnlyList<NodeReport> Nodes)
    : FleetSnapshot(Observations, Routing, Nodes);

// One writer under FleetObserver's publication lock. Existing readers and leases retain their frame.
internal sealed class FleetCatalog
{
    private readonly RoutingConfiguration configured;
    private readonly DateTimeOffset started;
    private readonly Dictionary<string, NodeReport> reports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DispatchPair, DispatchObservation> observations;
    private readonly Dictionary<string, DateTimeOffset> samples = new();
    private readonly Dictionary<string, DateTimeOffset> lastVerified = new(StringComparer.OrdinalIgnoreCase);
    public RoutingFrame Current { get; private set; }

    public FleetCatalog(RoutingConfiguration routing, DateTimeOffset now)
    {
        configured = routing;
        started = now;
        observations = FleetObserver.InitialSnapshot(routing).ToDictionary();
        foreach (var nodes in routing.Nodes.GroupBy(n => DispatchTarget.PhysicalNodeKey(n.Value.BaseUrl)))
        {
            var owner = nodes.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase).First();
            reports[owner.Key] = new(StatusLabel.Routing(owner.Key, "rig"), now, now, false, 0, 0, null,
                owner.Value.DiscoverModels ? "starting" : "disabled", [])
            {
                Aliases = Array.AsReadOnly(nodes.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(n => StatusLabel.Routing(n.Key, "rig")).ToArray())
            };
        }
        Current = Frame(routing);
    }

    private RoutingFrame Frame(RoutingConfiguration routing) =>
        new(routing, observations.ToFrozenDictionary(), Array.AsReadOnly(reports.Values.ToArray()));

    public RoutingFrame Observe(string owner, MachineObservation scan, DateTimeOffset now)
    {
        var previous = reports[owner];
        var settings = configured.Observation;
        var physical = DispatchTarget.PhysicalNodeKey(configured.Nodes[owner].BaseUrl);
        var aliases = configured.Nodes.Where(n => DispatchTarget.PhysicalNodeKey(n.Value.BaseUrl) == physical).ToArray();
        var node = configured.Nodes[owner] with
        {
            MaxSlots = aliases.Min(n => n.Value.MaxSlots),
            MemoryBudgetMiB = aliases.Min(n => n.Value.MemoryBudgetMiB)
        };
        var enabled = node.DiscoverModels;
        var expired = now - (previous.LastSuccess ?? started) >= settings.DiscoveryMaxAge;
        if (enabled && scan.ObservedAt < previous.ObservedAt && !expired) return Current;
        var ready = scan.Availability == MachineAvailability.Ready;
        var valid = ready && (!enabled || RouterDiscovery.Complete(scan) &&
            scan.ObservedAt <= now && now - scan.ObservedAt < settings.DiscoveryMaxAge &&
            !(scan.Memory is { } sample && samples.TryGetValue(owner, out var stamp) && sample.SampledAt < stamp));
        bool Here(RoutingModel model) => aliases.Any(n => model.Nodes.Contains(n.Key, StringComparer.OrdinalIgnoreCase));
        var old = Current.Routing.Models.Where(m => m.Value.Revision != null && Here(m.Value)).ToArray();
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (valid && enabled && scan.Memory is { } memory && memory.SampledAt <= now)
            samples[owner] = memory.SampledAt;

        var manual = configured.Models.Where(m => Here(m.Value)).ToArray();
        var inventory = new List<InventoryEntry>();
        var additions = new Dictionary<string, RoutingModel>(StringComparer.OrdinalIgnoreCase);
        if (valid)
        {
            foreach (var model in scan.Models)
            {
                var matches = manual.Where(m => Matches(model, m.Value.BackendModel)).ToArray();
                if (matches.Length > 0)
                {
                    foreach (var match in matches)
                        inventory.Add(Entry(model, match.Key, "manual", match.Value, null));
                    continue;
                }
                if (!enabled) continue;
                // Keep an uncertain row blocked independently of healthy siblings.
                if (model.Profile == null && model.Exclusion is null or "missing_metadata" or "invalid_memory" or "invalid_metadata" &&
                    old.FirstOrDefault(m => m.Value.BackendModel == model.Id) is { Key: { } known, Value: { } prior } &&
                    now - lastVerified[known] < settings.DiscoveryMaxAge)
                {
                    incomplete.Add(known);
                    additions.Add(known, prior);
                    inventory.Add(Entry(model, known, "automatic", prior, "missing_metadata"));
                    continue;
                }
                var reason = Exclusion(model, node.MemoryBudgetMiB);
                var id = reason is null ? ClientId(owner, model) : null;
                if (id?.Length > 80)
                {
                    reason = "unsafe_id";
                    id = null;
                }
                if (id is not null && (configured.Groups.ContainsKey(id) || configured.Models.ContainsKey(id)))
                {
                    reason = "reserved_id";
                    id = null;
                }
                if (id is not null)
                {
                    lastVerified[id] = scan.ObservedAt;
                    var profile = model.Profile!;
                    additions.Add(id, new(model.Id, Array.AsReadOnly(new[] { owner }), [], profile.EstimatedMiB,
                        profile.Context, null, null) { Revision = profile.Revision });
                }
                inventory.Add(Entry(model, id, id is null ? "excluded" : "automatic", null, reason));
            }
            foreach (var (id, model) in manual.Where(m => !scan.Models.Any(row => Matches(row, m.Value.BackendModel))))
                inventory.Add(new(StatusLabel.Routing(id, "model"), null, "manual", "unavailable", "not_registered",
                    null, model.ContextTokens, model.EstimatedMemoryMiB, null, null, null));
        }

        if (enabled && !valid)
        {
            foreach (var (id, model) in old)
                if (now - lastVerified[id] < settings.DiscoveryMaxAge)
                    additions.Add(id, model);
        }

        var routing = Current.Routing;
        if (enabled && (old.Length != additions.Count || old.Any(m => !additions.TryGetValue(m.Key, out var next) ||
            m.Value.EstimatedMemoryMiB != next.EstimatedMemoryMiB || m.Value.ContextTokens != next.ContextTokens)))
        {
            var models = new Dictionary<string, RoutingModel>(routing.Models, StringComparer.OrdinalIgnoreCase);
            var groups = new Dictionary<string, ModelGroup>(routing.Groups, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, _) in old)
            {
                if (!additions.ContainsKey(id)) lastVerified.Remove(id);
                models.Remove(id);
                groups.Remove(id);
            }
            foreach (var (id, model) in additions)
            {
                models.Add(id, model);
                groups.Add(id, new(Array.AsReadOnly(new[] { id }), []));
            }
            routing = routing with { Models = models.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                Groups = groups.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), Version = routing.Version + 1 };
        }
        if (enabled) PilotTelemetry.Reconciled(valid && incomplete.Count == 0, routing != Current.Routing);

        var projected = valid ? scan : scan with { Availability = MachineAvailability.Unavailable, Models = [] };
        var physicalModels = routing.Models.Where(m => Here(m.Value)).ToArray();
        foreach (var (id, _) in aliases)
        {
            var models = physicalModels.Where(m => m.Value.Nodes.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
            foreach (var key in observations.Keys.Where(k => k.NodeId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                         !routing.Models.ContainsKey(k.ModelId)).ToArray())
                observations.Remove(key);
            foreach (var (pair, item) in FleetObserver.Project(id, node, models, projected, settings, observations, physicalModels, now))
                observations[pair] = incomplete.Contains(pair.ModelId) ? new(CanDispatch: false,
                    ObservedAt: scan.ObservedAt, ValidUntil: item.ValidUntil, Resources: item.Resources) : item;
        }
        var state = !enabled ? "disabled" : valid ? "current" : previous.LastSuccess is null ? "starting" :
            expired ? "expired" : "probe_failed";
        reports[owner] = new(StatusLabel.Routing(owner, "rig"), scan.ObservedAt,
            scan.ObservedAt + settings.PollInterval + settings.ProbeTimeout, ready,
            valid ? scan.Models.Count(m => m.Residency == MachineResidency.Loaded) : expired ? 0 : previous.Resident,
            valid ? scan.Models.Count(m => m.Residency == MachineResidency.Loading) : expired ? 0 : previous.Loading,
            valid ? scan.ObservedAt : previous.LastSuccess, state,
            valid ? inventory.AsReadOnly() : expired ? [] : Array.AsReadOnly(previous.Inventory
                .Where(row => row.Origin != "automatic" || additions.ContainsKey(row.Model!)).ToArray()))
        {
            Aliases = previous.Aliases,
            Issue = !ready ? "probe_failed" : !enabled ? null : incomplete.Count != 0 ? "missing_metadata" :
                !valid ? "incomplete_inventory" : scan.Memory == null ? "missing_memory" :
                RouterDiscovery.Headroom(scan, settings.MemoryMaxAge, now) == null ? "capacity_pending" : null
        };
        return Current = Frame(routing);
    }

    private static bool Matches(MachineModel model, string name) =>
        model.Id == name || model.Aliases.Contains(name, StringComparer.Ordinal);

    private static string? Exclusion(MachineModel model, int? budget)
    {
        var id = model.Id;
        if (RouterDiscovery.DisplayName(id) == null || !id.Contains('-') || !id.Any(char.IsAsciiDigit) || id.Split('-', '.', '_')[0] is "default" or "small" or "large" or "local" or "model")
            return "unsafe_id";
        if (id.Contains("draft") || id.Contains("mmproj") || id.Contains("projector") || id.Contains("speculative"))
            return "unsupported_worker";
        if (model.Residency == MachineResidency.Sleeping) return "sleeping_unsupported";
        if (model.Residency == MachineResidency.Failed) return "load_failed";
        if (model.Residency is not (MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Registered))
            return "incomplete";
        if (model.Residency == MachineResidency.Registered && !model.ColdStartAllowed) return "offline_required";
        if (model.Profile is not { Context: > 0, EstimatedMiB: > 0 } profile)
            return model.Exclusion is "not_local_complete" or "unsupported_worker" or "invalid_memory" or "invalid_metadata"
                ? model.Exclusion : "missing_metadata";
        return profile.EstimatedMiB <= budget ? null : "over_budget";
    }

    private static string ClientId(string node, MachineModel model)
    {
        var profile = model.Profile!;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{node.ToLowerInvariant()}\0{model.Id}\0{profile.Revision}\0{profile.Quantization}"));
        var name = model.Id.EndsWith("-" + profile.Quantization, StringComparison.Ordinal)
            ? model.Id : $"{model.Id}-{profile.Quantization}";
        return $"auto-{name}-{Convert.ToHexStringLower(hash.AsSpan(0, 10))}";
    }

    private static InventoryEntry Entry(MachineModel model, string? id, string origin, RoutingModel? route, string? reason)
    {
        var state = model.Residency switch
        {
            MachineResidency.Loaded => model.BusySlots > 0 ? "busy" : "resident",
            MachineResidency.Registered => "unloaded",
            _ => model.Residency.ToString().ToLowerInvariant()
        };
        return new(id is null ? null : StatusLabel.Routing(id, "model"), RouterDiscovery.DisplayName(model.Id),
            origin, state, reason ?? (model.Residency == MachineResidency.Failed ? "load_failed" : null),
            model.Profile?.Quantization, new[] { route?.ContextTokens, model.ContextTokens, model.Profile?.Context }.Min(),
            route?.EstimatedMemoryMiB ?? model.Profile?.EstimatedMiB, model.MeasuredMiB, model.BusySlots, model.TotalSlots);
    }
}
