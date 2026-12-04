using System.Collections.Frozen;
using Tokueue.Core;

namespace Tokueue.Api;

public sealed record RoutingNode(Uri BaseUrl);
public sealed record RoutingModel(string BackendModel, IReadOnlyList<string> Nodes, IReadOnlyList<Capability> Capabilities);
public sealed record ModelGroup(IReadOnlyList<string> Models, IReadOnlyList<Capability> CapabilityTags);

public sealed record RoutingConfiguration(
    IReadOnlyDictionary<string, RoutingNode> Nodes,
    IReadOnlyDictionary<string, RoutingModel> Models,
    IReadOnlyDictionary<string, ModelGroup> Groups)
{
    private static readonly FrozenSet<string> MutableFields = new[]
    {
        "Nodes:BaseUrl", "Models:BackendModel", "Models:Nodes", "Models:Capabilities",
        "Groups:Enabled", "Groups:Models", "Groups:CapabilityTags"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static RoutingConfiguration Load(
        IConfigurationSection effectiveSettings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        var values = effectiveSettings.AsEnumerable(makePathsRelative: true)
            .Where(item => item.Value is not null)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        var overriddenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in overrides)
        {
            var path = key.Split(':');
            if (path.Length != 4
                || !path[0].Equals("Routing", StringComparison.OrdinalIgnoreCase)
                || !AdmissionValidation.IsIdentifier(path[2])
                || !MutableFields.Contains(path[1] + ":" + path[3])
                || !overriddenKeys.Add(key))
            {
                throw new InvalidOperationException($"Invalid or duplicate routing override '{key}'.");
            }

            values[string.Join(':', path.Skip(1))] = value;
        }

        var effective = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var nodes = effective.GetSection("Nodes").GetChildren().ToFrozenDictionary(Identifier, ReadNode, StringComparer.OrdinalIgnoreCase);
        var models = effective.GetSection("Models").GetChildren().ToFrozenDictionary(
            Identifier, model => ReadModel(model, nodes), StringComparer.OrdinalIgnoreCase);
        var groups = effective.GetSection("Groups").GetChildren()
            .Where(IsEnabled)
            .ToFrozenDictionary(Identifier, group => ReadGroup(group, models), StringComparer.OrdinalIgnoreCase);

        return new RoutingConfiguration(nodes, models, groups);
    }

    private static string Identifier(IConfigurationSection section) =>
        AdmissionValidation.IsIdentifier(section.Key)
            ? section.Key
            : throw Invalid(section, "use a nonempty identifier without commas or whitespace");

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

    private static bool IsEnabled(IConfigurationSection section) => section["Enabled"] switch
    {
        null => true,
        var setting when bool.TryParse(setting, out var enabled) => enabled,
        _ => throw Invalid(section, "Enabled must be true or false")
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
        new($"Invalid Routing:{section.Path} configuration. {reason}.");
}
