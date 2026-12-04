using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Tokueue.Api;

public sealed class CallbackDestinationPolicy
{
    private readonly FrozenDictionary<string, Endpoint> destinations;

    private CallbackDestinationPolicy(Dictionary<string, Endpoint> destinations, TimeSpan timeout)
    {
        this.destinations = destinations.ToFrozenDictionary(StringComparer.Ordinal);
        Timeout = timeout;
    }

    internal TimeSpan Timeout { get; }

    public bool Allows(string destination) => destinations.ContainsKey(destination);

    internal Endpoint? Find(string destination) => destinations.GetValueOrDefault(destination);

    public static CallbackDestinationPolicy Load(
        IConfigurationSection settings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        var values = ReadSettings(settings);
        var overridden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in overrides)
        {
            if (!TryOverridePath(key.Split(':')) || !overridden.Add(key))
            {
                throw new InvalidOperationException("Invalid or duplicate callback configuration override.");
            }

            values[key] = value;
        }

        using var effective = new ConfigurationManager();
        effective.AddInMemoryCollection(values);
        var callbacks = effective.GetSection("Callbacks");
        var timeout = callbacks.GetSection("TimeoutMs");
        var duration = timeout.Value is null ? 10_000 : ReadTimeout(timeout);
        var endpoints = new Dictionary<string, Endpoint>(StringComparer.Ordinal);
        foreach (var entry in callbacks.GetSection("Destinations").GetChildren())
        {
            var enabled = entry.GetSection("Enabled");
            if (enabled.Value is not null)
            {
                if (!bool.TryParse(enabled.Value, out var include))
                {
                    throw Invalid(enabled, "use true or false");
                }
                if (!include)
                {
                    continue;
                }
            }

            var url = entry.GetSection("Url");
            if (!TryCallbackUrl(url.Value, out var uri))
            {
                throw Invalid(url, "set an absolute HTTP or HTTPS endpoint without credentials or a fragment");
            }

            var networks = ReadNetworks(entry.GetSection("Addresses"));
            // IDN normalization can turn a hostname into a numeric address.
            IPAddress.TryParse(uri!.IdnHost, out var literal);
            if (literal is not null && !Contains(networks, Normalize(literal)))
            {
                throw Invalid(entry, "the literal URL destination must be within an allowed network");
            }

            if (!endpoints.TryAdd(url.Value!, new Endpoint(uri, literal, networks)))
            {
                throw Invalid(entry, "the endpoint is already configured");
            }
        }

        return new CallbackDestinationPolicy(endpoints, TimeSpan.FromMilliseconds(duration));
    }

    internal static bool TryCallbackUrl(string? value, out Uri? uri)
    {
        if (!AdmissionValidation.TryHttpUrl(value, out uri) ||
            uri!.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Port == 0)
        {
            return false;
        }

        // Check the original authority as Uri.UserInfo can be empty even when there is an @ delimiter.
        var authority = value.AsSpan(value!.IndexOf("://", StringComparison.Ordinal) + 3);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0)
        {
            authority = authority[..end];
        }
        return !authority.Contains('@') && !authority.Contains('%') && !value.Contains('#') &&
            (uri.HostNameType != UriHostNameType.Dns || IsValidDnsHost(uri));
    }

    private static bool IsValidDnsHost(Uri uri)
    {
        try
        {
            // Validate the ASCII DNS name before passing it to the system resolver.
            var hostname = uri.IdnHost;
            var length = hostname.EndsWith('.') ? hostname.Length - 1 : hostname.Length;
            return length is > 0 and <= 253;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool TryOverridePath(string[] path) =>
        path.Length >= 2 && KeyEquals(path[0], "Callbacks") &&
        (path.Length == 2 && KeyEquals(path[1], "TimeoutMs") ||
         path.Length == 4 && KeyEquals(path[1], "Destinations") &&
         AdmissionValidation.IsIdentifier(path[2]) && IsDestinationField(path[3]));

    private static Dictionary<string, string?> ReadSettings(IConfigurationSection root)
    {
        RequireObject(root);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in root.GetChildren())
        {
            if (KeyEquals(setting.Key, "TimeoutMs"))
            {
                values.Add(setting.Path, ReadScalar(setting));
                continue;
            }
            if (KeyEquals(setting.Key, "Delivery"))
            {
                // CallbackDeliveryOptions validates this section independently of the destination policy.
                continue;
            }
            if (!KeyEquals(setting.Key, "Destinations"))
            {
                throw Invalid(root, "use known callback settings");
            }

            RequireObject(setting);
            foreach (var entry in setting.GetChildren())
            {
                if (!AdmissionValidation.IsIdentifier(entry.Key))
                {
                    throw Invalid(setting, "use identifiers for callback destinations");
                }
                RequireObject(entry);
                values.Add(entry.Path, null);
                foreach (var field in entry.GetChildren())
                {
                    if (!IsDestinationField(field.Key))
                    {
                        throw Invalid(entry, "use known callback destination fields");
                    }
                    values.Add(field.Path, ReadScalar(field));
                }
            }
        }

        return values;
    }

    private static bool IsDestinationField(string key) =>
        KeyEquals(key, "Url") || KeyEquals(key, "Addresses") || KeyEquals(key, "Enabled");

    private static void RequireObject(IConfigurationSection section)
    {
        if (section.Value is not null)
        {
            throw Invalid(section, "use an object");
        }
    }

    private static string ReadScalar(IConfigurationSection section) =>
        section.Value is { } value && !section.GetChildren().Any()
            ? value
            : throw Invalid(section, "use a scalar value");

    private static int ReadTimeout(IConfigurationSection section) =>
        int.TryParse(section.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) &&
        timeout is >= 1 and <= 60_000
            ? timeout
            : throw Invalid(section, "set milliseconds from 1 to 60000");

    private static IPNetwork[] ReadNetworks(IConfigurationSection section)
    {
        if (section.Value is null)
        {
            throw Invalid(section, "set one or more IP networks");
        }

        var networks = new List<IPNetwork>();
        foreach (var entry in section.Value.Split(',', StringSplitOptions.TrimEntries))
        {
            var slash = entry.IndexOf('/');
            var address = slash < 0 ? entry : entry[..slash];
            if (entry.Contains('%') || !IPAddress.TryParse(address, out var parsed) ||
                parsed.AddressFamily == AddressFamily.InterNetwork && parsed.ToString() != address)
            {
                throw Invalid(section, "use unscoped IP addresses or CIDR networks");
            }

            if (slash < 0)
            {
                var ip = Normalize(parsed);
                networks.Add(new IPNetwork(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
                continue;
            }

            if (!IPNetwork.TryParse(entry, out var network))
            {
                throw Invalid(section, "use valid CIDR prefixes");
            }
            networks.Add(network.BaseAddress.IsIPv4MappedToIPv6
                ? new IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
                : network);
        }

        return networks.Distinct().ToArray();
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool Contains(IReadOnlyList<IPNetwork> networks, IPAddress address) =>
        // Wildcard bind addresses do not identify a remote peer.
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) &&
        (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId == 0) &&
        networks.Any(network => network.Contains(address));

    private static bool KeyEquals(string key, string expected) => key.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException Invalid(IConfigurationSection section, string reason) =>
        new($"Invalid {section.Path} configuration. {reason}.");

    internal sealed record Endpoint(Uri Uri, IPAddress? Literal, IReadOnlyList<IPNetwork> Networks)
    {
        public IPAddress[] Approve(IEnumerable<IPAddress> candidates) =>
            candidates.Select(Normalize).Where(address => Contains(Networks, address)).Distinct().ToArray();
    }
}
