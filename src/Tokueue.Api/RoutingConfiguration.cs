using System.Collections.Frozen;
using System.Globalization;
using Tokueue.Core;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed record RoutingNode(Uri BaseUrl, int MaxSlots, int? MemoryBudgetMiB)
{
    public bool DiscoverModels { get; init; }
}
public sealed record RoutingModel(
    string BackendModel, IReadOnlyList<string> Nodes, IReadOnlyList<Capability> Capabilities,
    int? EstimatedMemoryMiB, int? ContextTokens, int? MaxInputBytes, TimeSpan? EstimatedLoadTime)
{
    public string? Revision { get; init; }
}
public sealed record ProbeSettings(TimeSpan PollInterval, TimeSpan ProbeTimeout, int MaxConcurrentProbes)
{
    public TimeSpan DiscoveryMaxAge { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MemoryMaxAge { get; init; } = TimeSpan.FromSeconds(5);
}
public sealed record ModelGroup(IReadOnlyList<string> Models, IReadOnlyList<Capability> CapabilityTags);

public sealed record RoutingConfiguration(
    IReadOnlyDictionary<string, RoutingNode> Nodes,
    IReadOnlyDictionary<string, RoutingModel> Models,
    IReadOnlyDictionary<string, ModelGroup> Groups,
    ProbeSettings Observation) : IRoutingTable
{
    public bool HasGroup(string group) => Groups.ContainsKey(group);
    public long Version { get; init; }
    public bool AllowModelDownloads { get; init; }
    public int MaxInterruptedRetries { get; init; }

    private static readonly FrozenDictionary<string, FrozenSet<string>> Fields =
        new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Nodes"] = new[] { "BaseUrl", "MaxSlots", "MemoryBudgetMiB", "DiscoverModels" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Models"] = new[]
            {
                "BackendModel", "Nodes", "Capabilities", "EstimatedMemoryMiB", "ContextTokens", "MaxInputBytes", "EstimatedLoadTimeMs"
            }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Groups"] = new[] { "Enabled", "Models", "CapabilityTags" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenDictionary<string, FrozenSet<string>> ScalarSections =
        new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Observation"] = new[] { "PollIntervalMs", "ProbeTimeoutMs", "MaxConcurrentProbes", "DiscoveryMaxAgeMs", "MemoryMaxAgeMs" }
                .ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Residency"] = new[] { "PreparationTimeoutMs", "PollIntervalMs", "LoadSampleMaxAgeMs", "IdleCheckIntervalMs" }
                .ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Downloads"] = new[] { "Enabled" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["AsyncExecution"] = new[] { "MaxInterruptedRetries" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    private static readonly ResidencyOptions ResidencyDefaults =
        new(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(250), TimeSpan.FromMinutes(30));

    public ResidencyOptions Residency { get; init; } = ResidencyDefaults;

    public static RoutingConfiguration Load(
        IConfigurationSection effectiveSettings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        var values = ReadSettings(effectiveSettings);
        var overriddenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in overrides)
        {
            if (!IsOverridePath(key.Split(':')) || !overriddenKeys.Add(key))
            {
                throw new InvalidOperationException($"Invalid or duplicate routing override '{key}'.");
            }

            values[key] = value;
        }

        using var effective = new ConfigurationManager();
        effective.AddInMemoryCollection(values);
        var routing = effective.GetSection("Routing");
        var nodes = routing.GetSection("Nodes").GetChildren()
            .ToFrozenDictionary(node => node.Key, ReadNode, StringComparer.OrdinalIgnoreCase);
        var models = routing.GetSection("Models").GetChildren()
            .ToFrozenDictionary(model => model.Key, model => ReadModel(model, nodes), StringComparer.OrdinalIgnoreCase);
        var groups = routing.GetSection("Groups").GetChildren()
            .Where(IsEnabled)
            .ToFrozenDictionary(group => group.Key, group => ReadGroup(group, models), StringComparer.OrdinalIgnoreCase);

        var downloads = ReadBoolean(routing.GetSection("Downloads:Enabled"), defaultValue: false);
        foreach (var physical in nodes.Values.GroupBy(n => DispatchTarget.PhysicalNodeKey(n.BaseUrl)))
        {
            if (physical.Any(n => n.DiscoverModels) && (downloads || physical.Any(n => !n.DiscoverModels || n.MemoryBudgetMiB is null)))
                throw Invalid(routing, "discovery requires disabled downloads, a memory budget and consistent opt-in on every physical node alias");
        }

        return new RoutingConfiguration(nodes, models, groups, ReadObservation(routing.GetSection("Observation")))
        {
            Residency = ReadResidency(routing.GetSection("Residency")),
            AllowModelDownloads = downloads,
            MaxInterruptedRetries = ReadInt(routing.GetSection("AsyncExecution"), "MaxInterruptedRetries", minimum: 0) ?? 0
        };
    }

    public IReadOnlyList<DispatchTarget> EnumerateTargets(string modelGroup, IReadOnlyList<Capability> requiredCapabilities, InferenceDemand demand = default)
    {
        if (!Groups.TryGetValue(modelGroup, out var group))
        {
            return [];
        }

        IEnumerable<string> members = group.Models.Count > 0 ? group.Models : Models.Keys;
        var eligible = members.Where(id =>
        {
            var model = Models[id];
            return group.CapabilityTags.All(model.Capabilities.Contains) &&
                requiredCapabilities.All(model.Capabilities.Contains) &&
                demand.FitsContext(model.ContextTokens) &&
                (model.MaxInputBytes is null || demand.InputBytes <= model.MaxInputBytes);
        });

        return Array.AsReadOnly(eligible.SelectMany(id =>
        {
            var model = Models[id];
            return model.Nodes
                .Where(nodeId => model.EstimatedMemoryMiB is not int estimate ||
                    Nodes[nodeId].MemoryBudgetMiB is not int budget || estimate <= budget)
                .Select(nodeId => new DispatchTarget(nodeId, id, Nodes[nodeId].BaseUrl, model.BackendModel) { Revision = model.Revision });
        }).ToArray());
    }

    private static bool IsOverridePath(string[] path) =>
        path.Length >= 3 && path[0].Equals("Routing", StringComparison.OrdinalIgnoreCase) &&
        (path.Length == 3 && ScalarSections.TryGetValue(path[1], out var scalarFields) && scalarFields.Contains(path[2])
         || path.Length == 4 && AdmissionValidation.IsIdentifier(path[2]) &&
            Fields.TryGetValue(path[1], out var fields) && fields.Contains(path[3]));

    private static Dictionary<string, string?> ReadSettings(IConfigurationSection routing)
    {
        if (routing.Value is not null)
        {
            throw Invalid(routing, "use an object containing routing collections");
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var collection in routing.GetChildren())
        {
            if (ScalarSections.TryGetValue(collection.Key, out var scalarFields) && collection.Value is null)
            {
                ReadFields(collection, scalarFields, values);
                continue;
            }

            if (!Fields.TryGetValue(collection.Key, out var fields) || collection.Value is not null)
            {
                throw Invalid(collection, "use a known routing collection containing entries");
            }

            foreach (var entry in collection.GetChildren())
            {
                if (!AdmissionValidation.IsIdentifier(entry.Key) || entry.Value is not null)
                {
                    throw Invalid(entry, "use an identifier and an object containing routing fields");
                }

                values.Add(entry.Path, null);
                ReadFields(entry, fields, values);
            }
        }

        return values;
    }

    private static void ReadFields(IConfigurationSection section, FrozenSet<string> fields, Dictionary<string, string?> values)
    {
        foreach (var field in section.GetChildren())
        {
            if (!fields.Contains(field.Key) || field.Value is null || field.GetChildren().Any())
            {
                throw Invalid(field, "use a known routing field with a scalar value");
            }
            values.Add(field.Path, field.Value);
        }
    }

    private static ProbeSettings ReadObservation(IConfigurationSection section) =>
        new(TimeSpan.FromMilliseconds(ReadInt(section, "PollIntervalMs") ?? 2000),
            TimeSpan.FromMilliseconds(ReadInt(section, "ProbeTimeoutMs") ?? 1500),
            ReadInt(section, "MaxConcurrentProbes") ?? 4)
        {
            DiscoveryMaxAge = TimeSpan.FromMilliseconds(ReadInt(section, "DiscoveryMaxAgeMs") ?? 60000),
            MemoryMaxAge = TimeSpan.FromMilliseconds(ReadInt(section, "MemoryMaxAgeMs") ?? 5000)
        };

    private static ResidencyOptions ReadResidency(IConfigurationSection section) =>
        new(TimeSpan.FromMilliseconds(ReadInt(section, "PreparationTimeoutMs") ?? ResidencyDefaults.PreparationTimeout.TotalMilliseconds),
            TimeSpan.FromMilliseconds(ReadInt(section, "PollIntervalMs") ?? ResidencyDefaults.PollInterval.TotalMilliseconds),
            TimeSpan.FromMilliseconds(ReadInt(section, "LoadSampleMaxAgeMs") ?? ResidencyDefaults.LoadSampleMaxAge.TotalMilliseconds))
        {
            IdleCheckInterval = TimeSpan.FromMilliseconds(
                ReadInt(section, "IdleCheckIntervalMs") ?? ResidencyDefaults.IdleCheckInterval.TotalMilliseconds)
        };

    private static int? ReadInt(IConfigurationSection section, string field, int minimum = 1)
    {
        var value = section[field];
        if (value is null)
        {
            return null;
        }
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < minimum)
        {
            throw Invalid(section.GetSection(field), $"use a whole number greater than or equal to {minimum}");
        }
        return number;
    }

    private static RoutingNode ReadNode(IConfigurationSection section)
    {
        if (!AdmissionValidation.TryHttpUrl(section["BaseUrl"], out var baseUrl))
        {
            throw Invalid(section, "BaseUrl must be an absolute HTTP or HTTPS URL without credentials or a fragment");
        }
        return new RoutingNode(baseUrl!, ReadInt(section, "MaxSlots") ?? 1, ReadInt(section, "MemoryBudgetMiB"))
        {
            DiscoverModels = ReadBoolean(section.GetSection("DiscoverModels"), false)
        };
    }

    private static RoutingModel ReadModel(IConfigurationSection section, IReadOnlyDictionary<string, RoutingNode> nodes)
    {
        var backendModel = section["BackendModel"];
        var nodeIds = ReadIdentifiers(section, "Nodes");
        if (string.IsNullOrWhiteSpace(backendModel) || nodeIds.Count == 0 || !nodeIds.All(nodes.ContainsKey))
        {
            throw Invalid(section, "set BackendModel and at least one configured node in Nodes");
        }

        var loadTime = ReadInt(section, "EstimatedLoadTimeMs", minimum: 0);
        return new RoutingModel(backendModel, nodeIds, ReadCapabilities(section, "Capabilities"),
            ReadInt(section, "EstimatedMemoryMiB"), ReadInt(section, "ContextTokens"), ReadInt(section, "MaxInputBytes"),
            loadTime is int milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null);
    }

    private static bool IsEnabled(IConfigurationSection section) =>
        ReadBoolean(section.GetSection("Enabled"), defaultValue: true);

    private static bool ReadBoolean(IConfigurationSection section, bool defaultValue) => section.Value switch
    {
        null => defaultValue,
        var setting when bool.TryParse(setting, out var enabled) => enabled,
        _ => throw Invalid(section, "must be true or false")
    };

    private static ModelGroup ReadGroup(IConfigurationSection section, IReadOnlyDictionary<string, RoutingModel> models)
    {
        if (RouterDiscovery.IsAutomaticId(section.Key))
            throw Invalid(section, "revision-qualified automatic model groups are reserved");
        var members = ReadIdentifiers(section, "Models");
        var capabilityTags = ReadCapabilities(section, "CapabilityTags");
        if ((members.Count == 0) == (capabilityTags.Count == 0))
        {
            throw Invalid(section, "set exactly one of Models and CapabilityTags");
        }
        if (members.Count > 0 && !members.All(models.ContainsKey))
        {
            throw Invalid(section, "Models must name configured models");
        }
        if (capabilityTags.Count > 0 && !models.Values.Any(model => capabilityTags.All(model.Capabilities.Contains)))
        {
            throw Invalid(section, "no configured model has all of CapabilityTags");
        }
        return new ModelGroup(members, capabilityTags);
    }

    private static IReadOnlyList<string> ReadIdentifiers(IConfigurationSection section, string field)
    {
        var value = section[field];
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        var items = value.Split(',', StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!items.All(AdmissionValidation.IsIdentifier))
        {
            throw Invalid(section, $"{field} must be a comma-separated list of identifiers");
        }
        return Array.AsReadOnly(items);
    }

    private static IReadOnlyList<Capability> ReadCapabilities(IConfigurationSection section, string field)
    {
        var value = section[field];
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<Capability>();
        }
        if (!AdmissionValidation.TryParseCapabilities(value, out var capabilities))
        {
            throw Invalid(section, $"{field} must be a comma-separated list of capability tags");
        }

        return Array.AsReadOnly(capabilities.Distinct().ToArray());
    }

    private static InvalidOperationException Invalid(IConfigurationSection section, string reason) =>
        new($"Invalid {section.Path} configuration. {reason}.");
}
