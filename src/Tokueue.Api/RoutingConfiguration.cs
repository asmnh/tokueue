using System.Collections.Frozen;
using Tokueue.Core;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed record RoutingNode(Uri BaseUrl);
public sealed record RoutingModel(string BackendModel, IReadOnlyList<string> Nodes, IReadOnlyList<Capability> Capabilities);
public sealed record ModelGroup(IReadOnlyList<string> Models, IReadOnlyList<Capability> CapabilityTags);

public sealed record RoutingConfiguration(
    IReadOnlyDictionary<string, RoutingNode> Nodes,
    IReadOnlyDictionary<string, RoutingModel> Models,
    IReadOnlyDictionary<string, ModelGroup> Groups)
{
    private const string DownloadsEnabledKey = "Routing:Downloads:Enabled";

    public bool AllowModelDownloads { get; init; }

    private static readonly FrozenDictionary<string, FrozenSet<string>> Fields =
        new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Nodes"] = new[] { "BaseUrl" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Models"] = new[] { "BackendModel", "Nodes", "Capabilities" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["Groups"] = new[] { "Enabled", "Models", "CapabilityTags" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static RoutingConfiguration Load(
        IConfigurationSection effectiveSettings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        var values = ReadSettings(effectiveSettings);
        var overriddenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in overrides)
        {
            var path = key.Split(':');
            var validPath = key.Equals(DownloadsEnabledKey, StringComparison.OrdinalIgnoreCase) ||
                (path.Length == 4 && path[0].Equals("Routing", StringComparison.OrdinalIgnoreCase) &&
                 AdmissionValidation.IsIdentifier(path[2]) &&
                 Fields.TryGetValue(path[1], out var fields) && fields.Contains(path[3]));
            if (!validPath || !overriddenKeys.Add(key))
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

        var downloads = effective.GetSection(DownloadsEnabledKey);
        return new RoutingConfiguration(nodes, models, groups)
        {
            AllowModelDownloads = ReadBoolean(downloads, defaultValue: false)
        };
    }

    public IReadOnlyList<DispatchTarget> EnumerateTargets(string modelGroup, IReadOnlyList<Capability> requiredCapabilities)
    {
        if (!Groups.TryGetValue(modelGroup, out var group))
        {
            return [];
        }

        IEnumerable<string> members = group.Models.Count > 0 ? group.Models : Models.Keys;
        var eligible = members.Where(id =>
            group.CapabilityTags.All(Models[id].Capabilities.Contains) &&
            requiredCapabilities.All(Models[id].Capabilities.Contains));

        return Array.AsReadOnly(eligible.SelectMany(id =>
        {
            var model = Models[id];
            return model.Nodes.Select(nodeId => new DispatchTarget(nodeId, id, Nodes[nodeId].BaseUrl, model.BackendModel));
        }).ToArray());
    }

    private static Dictionary<string, string?> ReadSettings(IConfigurationSection routing)
    {
        if (routing.Value is not null)
        {
            throw Invalid(routing, "use an object containing routing collections");
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var collection in routing.GetChildren())
        {
            if (collection.Key.Equals("Downloads", StringComparison.OrdinalIgnoreCase) && collection.Value is null)
            {
                foreach (var field in collection.GetChildren())
                {
                    if (!field.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                        field.Value is null || field.GetChildren().Any())
                    {
                        throw Invalid(field, "use the scalar Enabled setting");
                    }
                    values.Add(field.Path, field.Value);
                }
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
                foreach (var field in entry.GetChildren())
                {
                    if (!fields.Contains(field.Key) || field.Value is null || field.GetChildren().Any())
                    {
                        throw Invalid(field, "use a known routing field with a scalar value");
                    }
                    values.Add(field.Path, field.Value);
                }
            }
        }

        return values;
    }

    private static RoutingNode ReadNode(IConfigurationSection section)
    {
        if (!AdmissionValidation.TryHttpUrl(section["BaseUrl"], out var baseUrl))
        {
            throw Invalid(section, "BaseUrl must be an absolute HTTP or HTTPS URL without credentials or a fragment");
        }
        return new RoutingNode(baseUrl!);
    }

    private static RoutingModel ReadModel(IConfigurationSection section, IReadOnlyDictionary<string, RoutingNode> nodes)
    {
        var backendModel = section["BackendModel"];
        var nodeIds = ReadIdentifiers(section, "Nodes");
        if (string.IsNullOrWhiteSpace(backendModel) || nodeIds.Count == 0 || !nodeIds.All(nodes.ContainsKey))
        {
            throw Invalid(section, "set BackendModel and at least one configured node in Nodes");
        }

        return new RoutingModel(backendModel, nodeIds, ReadCapabilities(section, "Capabilities"));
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
