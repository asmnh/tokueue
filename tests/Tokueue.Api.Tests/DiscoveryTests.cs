using Microsoft.Extensions.Configuration;
using Tokueue.Api;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class DiscoveryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly MachineModel Chat = new("gpt-oss-20b-mxfp4", [], MachineResidency.Registered, ColdStartAllowed: true)
    {
        Profile = new(new string('a', 64), "mxfp4", 16384, 17408)
    };

    private static MachineObservation Scan(int time, params MachineModel[] models) =>
        new(Now.AddSeconds(time), MachineMode.Router, MachineAvailability.Ready, 2, models)
        { CompleteInventory = true, Memory = new(Now.AddSeconds(time), 96256) };

    private static RoutingConfiguration Config(bool enabled = true)
    {
        using var settings = new ConfigurationManager();
        foreach (var node in new[] { "east", "west" })
        {
            settings[$"Routing:Nodes:{node}:BaseUrl"] = $"http://{node}.example";
            settings[$"Routing:Nodes:{node}:DiscoverModels"] = enabled.ToString();
            settings[$"Routing:Nodes:{node}:MemoryBudgetMiB"] = "96256";
        }
        settings["Routing:Models:main:BackendModel"] = "coder";
        settings["Routing:Models:main:Nodes"] = "east";
        settings["Routing:Models:main:ContextTokens"] = "128";
        settings["Routing:Groups:default:Models"] = "main";
        settings["Routing:Groups:qwen3.8-flash-coder:Models"] = "main";
        return RoutingConfiguration.Load(settings.GetSection("Routing"), []);
    }

    [Fact]
    public void First_incomplete_scan_cannot_confirm_removal_even_after_expiry()
    {
        var config = Config();
        var id = new FleetCatalog(config, Now).Observe("east", Scan(0, Chat), Now)
            .Routing.Groups.Keys.Single(x => x.StartsWith("auto-"));
        var catalog = new FleetCatalog(config, Now);
        catalog.Observe("west", Scan(0), Now);
        var failed = catalog.Observe("east", Scan(90) with { Availability = MachineAvailability.Unavailable }, Now.AddSeconds(90));
        Assert.True(failed.AwaitingDiscovery(id));
        var partial = catalog.Observe("east", Scan(91) with { CompleteInventory = false }, Now.AddSeconds(91));
        Assert.True(partial.AwaitingDiscovery(id));
        Assert.False(catalog.Observe("east", Scan(92), Now.AddSeconds(92)).AwaitingDiscovery(id));
    }

    [Fact]
    public void Physical_inventory_reports_aliases_before_and_after_a_scan()
    {
        var config = Config();
        var catalog = new FleetCatalog(config with { Nodes = config.Nodes.ToDictionary(pair => pair.Key, _ => config.Nodes["east"]) }, Now);
        foreach (var frame in new[] { catalog.Current, catalog.Observe("east", Scan(1, Chat), Now.AddSeconds(1)) })
        {
            var node = Assert.Single(frame.Nodes);
            Assert.Equal(new[] { "east", "west" }, node.Aliases);
        }
    }

    [Fact]
    public void Automatic_alias_uses_fresh_per_slot_limits_and_does_not_fall_back_to_stale_profile_capacity()
    {
        var catalog = new FleetCatalog(Config(), Now);
        var cold = Chat with { ContextTokens = 8192, MaxInputTokens = 6000, MaxOutputTokens = 1024 };
        var first = catalog.Observe("east", Scan(0, cold), Now);
        var alias = Assert.Single(first.Routing.Groups.Keys, id => id.StartsWith("auto-"));
        Assert.Equal(new ModelLimits(8192, 6000, 1024),
            ModelLimits.ForGroup(first.Routing, alias, first.Observations, Now));
        var loaded = cold with { Residency = MachineResidency.Loaded, ContextTokens = 4096 };
        var next = catalog.Observe("east", Scan(1, loaded), Now.AddSeconds(1));
        Assert.Equal(new ModelLimits(4096, 4096, 1024),
            ModelLimits.ForGroup(next.Routing, alias, next.Observations, Now.AddSeconds(1)));
        var failed = catalog.Observe("east", Scan(2) with { CompleteInventory = false }, Now.AddSeconds(2));
        Assert.Equal(default, ModelLimits.ForGroup(failed.Routing, alias, failed.Observations, Now.AddSeconds(2)));
    }

    [Fact]
    public void Atomic_catalog_preserves_manual_routes_deduplicates_and_is_stable_across_nodes()
    {
        var catalog = new FleetCatalog(Config(), Now);
        var manual = Chat with { Id = "qwen3.8-flash-coder-iq1_m", Aliases = ["coder"] };
        var first = catalog.Observe("east", Scan(0, Chat, manual), Now);
        var id = Assert.Single(first.Routing.Groups.Keys, x => x.StartsWith("auto-"));
        Assert.Contains(Chat.Id, id);
        Assert.Equal("coder", Assert.Single(first.Routing.EnumerateTargets("default", [])).BackendModel);
        Assert.Equal("coder", Assert.Single(first.Routing.EnumerateTargets("qwen3.8-flash-coder", [])).BackendModel);
        Assert.Equal(128, first.Observations[new("east","main")].ContextTokens);
        Assert.Empty(first.Routing.EnumerateTargets(id, [Tokueue.Core.Capability.Vision]));
        var again = catalog.Observe("east", Scan(1, manual, Chat), Now.AddSeconds(1));
        Assert.Same(first.Routing, again.Routing);
        var both = catalog.Observe("west", Scan(2, Chat), Now.AddSeconds(2));
        Assert.Equal(4, both.Routing.Groups.Count);
        Assert.Equal(3, first.Routing.Groups.Count);
        Assert.Equal("east", Assert.Single(both.Routing.EnumerateTargets(id, [])).NodeId);
        Assert.Equal(3, both.Observations.Count);
        var restarted = new FleetCatalog(Config(), Now);
        restarted.Observe("west", Scan(0, Chat), Now);
        Assert.Equal(both.Routing.Groups.Keys.Order(), restarted.Observe("east", Scan(0, Chat, manual), Now).Routing.Groups.Keys.Order());
    }

    [Fact]
    public void Partial_failure_expiry_replacement_recovery_and_confirmed_removal()
    {
        var catalog = new FleetCatalog(Config(), Now);
        var first = catalog.Observe("east", Scan(1, Chat), Now.AddSeconds(1));
        var pair = Assert.Single(first.Observations.Keys, p => p.ModelId.StartsWith("auto-"));
        Assert.True(first.Observations[pair].CanDispatch);
        var old = catalog.Observe("east", Scan(0), Now.AddSeconds(1));
        Assert.Same(first.Routing, old.Routing);
        var failure = catalog.Observe("east", Scan(2) with { CompleteInventory = false }, Now.AddSeconds(2));
        Assert.Same(first.Routing, failure.Routing);
        Assert.False(failure.Observations[pair].CanDispatch);
        Assert.True(catalog.Observe("east", Scan(3, Chat), Now.AddSeconds(3)).Observations[pair].CanDispatch);
        var expired = catalog.Observe("east", Scan(100) with { Availability = MachineAvailability.Unavailable }, Now.AddSeconds(100));
        Assert.DoesNotContain(pair.ModelId, expired.Routing.Groups.Keys);
        var next = catalog.Observe("east", Scan(101, Chat with { Profile = Chat.Profile! with { Revision = new string('b', 64) } }), Now.AddSeconds(101));
        Assert.DoesNotContain(pair.ModelId, next.Routing.Groups.Keys);
        Assert.Equal(3, next.Routing.Groups.Count);
        Assert.Equal(2, catalog.Observe("east", Scan(102), Now.AddSeconds(102)).Routing.Groups.Count);
    }

    [Theory]
    [InlineData("ghp_abc123")]
    [InlineData("api-key-123")]
    [InlineData("sk_live_123")]
    [InlineData("default")]
    [InlineData("small")]
    [InlineData("local")]
    [InlineData("model1")]
    [InlineData("large")]
    [InlineData("../path/to/private")]
    [InlineData("hf_token-1234-q4")]
    [InlineData("llama-8b-draft-q4")]
    [InlineData("mmproj-7b-q4")]
    [InlineData("Llama-7b-q4")]
    [InlineData("foo--bar-1b-q4")]
    public void Unsafe_identifiers_are_never_published(string id)
    {
        var frame = new FleetCatalog(Config(), Now).Observe("east", Scan(0, Chat with { Id = id }), Now);
        Assert.Equal(2, frame.Routing.Groups.Count);
        Assert.Contains(frame.Nodes.Single(n => n.NodeId == "east").Inventory, m => m.Reason != null);
    }

    [Fact]
    public void Missing_metadata_blocks_a_known_route_without_forgetting_it()
    {
        var catalog = new FleetCatalog(Config(), Now);
        var first = catalog.Observe("east", Scan(0, Chat), Now);
        var broken = catalog.Observe("east", Scan(1, Chat with { Profile = null, Exclusion = "missing_metadata" }), Now.AddSeconds(1));
        Assert.Same(first.Routing, broken.Routing);
        Assert.All(broken.Observations.Values, value => Assert.False(value.CanDispatch));
        var back = catalog.Observe("east", Scan(2, Chat), Now.AddSeconds(2));
        Assert.Same(first.Routing, back.Routing);
        Assert.True(back.Observations.Single(p => p.Key.ModelId.StartsWith("auto-")).Value.CanDispatch);
    }

    [Fact]
    public void One_incomplete_row_cannot_interrupt_a_healthy_sibling_even_when_it_expires()
    {
        var catalog = new FleetCatalog(Config(), Now);
        var other = Chat with { Id = "other-30b-q4" };
        var first = catalog.Observe("east", Scan(0, Chat, other), Now);
        var left = Assert.Single(first.Observations.Keys, p => p.ModelId.Contains(Chat.Id));
        var right = Assert.Single(first.Observations.Keys, p => p.ModelId.Contains(other.Id));
        var broken = Chat with { Profile = null, Exclusion = "missing_metadata", Residency = MachineResidency.Loaded };
        var partial = catalog.Observe("east", Scan(10, broken, other), Now.AddSeconds(10));
        Assert.False(partial.Observations[left].CanDispatch);
        Assert.True(partial.Observations[right].CanDispatch);
        var outage = catalog.Observe("east", Scan(60) with { CompleteInventory = false }, Now.AddSeconds(60));
        Assert.DoesNotContain(left, outage.Observations.Keys);
        Assert.False(outage.Observations[right].CanDispatch);
        var expired = catalog.Observe("east", Scan(61, broken, other), Now.AddSeconds(61));
        Assert.DoesNotContain(left, expired.Observations.Keys);
        Assert.True(expired.Observations[right].CanDispatch);
        var next = catalog.Observe("east", Scan(62, broken, other), Now.AddSeconds(62));
        Assert.Same(expired.Routing, next.Routing);
    }

    [Fact]
    public void Empty_cold_router_and_rejected_scans_have_independent_health_and_inventory()
    {
        var config = Config();
        var catalog = new FleetCatalog(config with { Observation = config.Observation with { DiscoveryMaxAge = TimeSpan.FromSeconds(1) } }, Now);
        var cold = catalog.Observe("west", Scan(0), Now);
        Assert.True(cold.Nodes.Single(n => n.NodeId == "west").Ready);
        var loaded = catalog.Observe("west", Scan(1, Chat with { Residency = MachineResidency.Loaded }), Now.AddSeconds(1));
        Assert.False(loaded.Observations.Single(item => item.Key.NodeId == "west").Value.CanRun(default, Now.AddSeconds(2)));
        var partial = catalog.Observe("west", Scan(1) with { CompleteInventory = false }, Now.AddSeconds(1));
        Assert.Equal(1, partial.Nodes.Single(n => n.NodeId == "west").Resident);
        var expired = catalog.Observe("west", Scan(2) with { CompleteInventory = false }, Now.AddSeconds(2));
        Assert.Equal(0, expired.Nodes.Single(n => n.NodeId == "west").Resident);
        Assert.Empty(expired.Nodes.Single(n => n.NodeId == "west").Inventory);
        var sleeping = catalog.Observe("west", Scan(2, Chat with { Residency = MachineResidency.Sleeping }), Now.AddSeconds(2));
        Assert.DoesNotContain(sleeping.Observations.Keys, p => p.NodeId == "west");
    }

    [Fact]
    public void Reserved_routes_long_names_and_untrusted_reason_strings_stay_private()
    {
        var configured = Config();
        var frame = new FleetCatalog(configured, Now).Observe("east", Scan(0, Chat), Now);
        var id = Assert.Single(frame.Routing.Groups.Keys, key => key.StartsWith("auto-"));
        using var settings = new ConfigurationManager();
        settings["Routing:Nodes:a:BaseUrl"] = "https://example.test";
        settings["Routing:Models:m:Nodes"] = "a";
        settings["Routing:Models:m:BackendModel"] = "coder";
        settings[$"Routing:Groups:{id.ToUpperInvariant()}:Models"] = "m";
        Assert.Throws<InvalidOperationException>(() => RoutingConfiguration.Load(settings.GetSection("Routing"), []));
        var groups = new Dictionary<string, ModelGroup>(configured.Groups, StringComparer.OrdinalIgnoreCase)
            { [id.ToUpperInvariant()] = configured.Groups["default"] };
        var conflict = new FleetCatalog(configured with { Groups = groups }, Now).Observe("east",
            Scan(0, Chat, Chat with { Id = "my-language-family-20b-some-specialist-variant", Profile = new(new string('e',64), "iq4_xs_more", 100, 1) },
                Chat with { Id = "other-30b-q4", Profile = null, Exclusion = "/private/path" }), Now);
        Assert.Equal("coder", Assert.Single(conflict.Routing.EnumerateTargets(id, [])).BackendModel);
        var diagnostics = conflict.Nodes.Single(n => n.NodeId == "east").Inventory;
        Assert.Contains(diagnostics, row => row.Reason == "reserved_id");
        Assert.Contains(diagnostics, row => row.Reason == "unsafe_id");
        Assert.DoesNotContain(diagnostics, row => row.Reason == "/private/path");
    }

    [Fact]
    public void Config_requires_consistent_opt_in_budget_and_no_downloads()
    {
        using var settings = new ConfigurationManager();
        settings["Routing:Nodes:a:BaseUrl"] = "https://example.test";
        settings["Routing:Nodes:a:DiscoverModels"] = "true";
        RoutingConfiguration Load() => RoutingConfiguration.Load(settings.GetSection("Routing"), []);
        Assert.Throws<InvalidOperationException>(Load);
        settings["Routing:Nodes:a:MemoryBudgetMiB"] = "10";
        Assert.True(Load().Nodes["a"].DiscoverModels);
        settings["Routing:Downloads:Enabled"] = "true";
        Assert.Throws<InvalidOperationException>(Load);
        settings["Routing:Downloads:Enabled"] = "false";
        settings["Routing:Nodes:b:BaseUrl"] = "https://example.test/";
        Assert.Throws<InvalidOperationException>(Load);
    }

    [Fact]
    public void Disabled_conflicts_missing_or_stale_capacity_fail_closed()
    {
        Assert.Equal(2, new FleetCatalog(Config(false), Now).Observe("east", Scan(0, Chat), Now).Routing.Groups.Count);
        foreach (var model in new[] { Chat with { Id = new string('a', 100) }, Chat with { Profile = null },
            Chat with { ColdStartAllowed = false }, Chat with { Residency = MachineResidency.Incomplete },
            Chat with { Profile = Chat.Profile! with { EstimatedMiB = 99999 } } })
            Assert.Equal(2, new FleetCatalog(Config(), Now).Observe("east", Scan(0, model), Now).Routing.Groups.Count);
        var conflict = Scan(0, Chat, Chat with { Id = "other-8b-q4", Aliases = [Chat.Id.ToUpperInvariant()] });
        Assert.Equal(2, new FleetCatalog(Config(), Now).Observe("east", conflict, Now).Routing.Groups.Count);
        foreach (var memory in new MemorySample?[] { null, new(Now.AddMinutes(-1), 99999), new(Now.AddMinutes(1), 99999) })
        {
            var frame = new FleetCatalog(Config(), Now).Observe("east", Scan(0, Chat) with { Memory = memory }, Now);
            Assert.False(frame.Observations.Single(item => item.Key.ModelId.StartsWith("auto-")).Value.CanDispatch);
        }
    }
}
