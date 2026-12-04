using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Tokueue.Api;
using Tokueue.Core;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class StartupConfigurationTests
{
    [Fact]
    public void Reads_runtime_defaults_applies_persisted_replacements_and_uses_tag_groups()
    {
        var configuration = Defaults();
        configuration["Routing:Models:m:BackendModel"] = "runtime-model";

        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), new Dictionary<string, string>
        {
            ["Routing:Models:m:Capabilities"] = "vision, tool_use, OCR:v2, vision",
            ["Routing:Groups:default:Enabled"] = "false",
            ["Routing:Groups:vision:CapabilityTags"] = "vision, OCR:v2"
        });

        routing.Nodes["local"].BaseUrl.Should().Be(new Uri("http://localhost:8080"));
        routing.Models["m"].BackendModel.Should().Be("runtime-model");
        routing.Models["m"].Nodes.Should().Equal("local");
        routing.Models["m"].Capabilities.Should().Equal(Capability.Vision, Capability.ToolUse, Capability.Parse("OCR:v2"));
        routing.Groups.Keys.Should().Equal("vision");
        routing.Groups["vision"].Models.Should().BeEmpty();
        routing.Groups["vision"].CapabilityTags.Should().Equal(Capability.Vision, Capability.Parse("OCR:v2"));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("true", null, true)]
    [InlineData("true", "false", false)]
    [InlineData("false", "true", true)]
    public void Downloads_are_off_by_default_and_follow_runtime_and_persisted_precedence(
        string? runtime, string? persisted, bool enabled)
    {
        var configuration = Defaults();
        if (runtime is not null)
        {
            configuration["Routing:Downloads:Enabled"] = runtime;
        }
        KeyValuePair<string, string>[] overrides = persisted is null ? [] :
            [new("ROUTING:DOWNLOADS:ENABLED", persisted)];

        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), overrides);

        routing.AllowModelDownloads.Should().Be(enabled);
    }

    [Fact]
    public void Configuration_layers_match_routing_identifiers_without_regard_to_key_casing()
    {
        var runtime = new ConfigurationBuilder()
            .AddConfiguration(Defaults())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ROUTING:NODES:LOCAL:BASEURL"] = "http://runtime.example",
                ["ROUTING:MODELS:M:BackendModel"] = "runtime-model"
            })
            .Build();

        var routing = RoutingConfiguration.Load(runtime.GetSection("Routing"), new Dictionary<string, string>
        {
            ["ROUTING:GROUPS:DEFAULT:MODELS"] = "M, m"
        });

        routing.Nodes["local"].BaseUrl.Should().Be(new Uri("http://runtime.example"));
        routing.Models["m"].BackendModel.Should().Be("runtime-model");
        routing.Groups["default"].Models.Should().Equal("M");
    }

    [Theory]
    [InlineData("""{"Routing":"invalid"}""", "Routing")]
    [InlineData("""{"Routing":{"Downloads":"true"}}""", "Routing:Downloads")]
    [InlineData("""{"Routing":{"Downloads":{"Enabled":"maybe"}}}""", "Routing:Downloads:Enabled")]
    [InlineData("""{"Routing":{"Downloads":{"Enabled":{"nested":"true"}}}}""", "Routing:Downloads:Enabled")]
    [InlineData("""{"Routing":{"Downloads":{"Typo":true}}}""", "Routing:Downloads:Typo")]
    [InlineData("""{"Routing":{"Nodez":{}}}""", "Routing:Nodez")]
    [InlineData("""{"Routing":{"Nodes":{"local":"invalid"}}}""", "Routing:Nodes:local")]
    [InlineData("""{"Routing":{"Nodes":{"extra":{}}}}""", "Routing:Nodes:extra")]
    [InlineData("""{"Routing":{"Groups":{"extra":{}}}}""", "Routing:Groups:extra")]
    [InlineData("""{"Routing":{"Nodes":{"local":{"BaseURlTypo":null}}}}""", "Routing:Nodes:local:BaseURlTypo")]
    [InlineData("""{"Routing":{"Models":{"m":{"Nodes":["local"]}}}}""", "Routing:Models:m:Nodes")]
    [InlineData("""{"Routing":{"Groups":{"default":{"Enabled":false,"Typo":[]}}}}""", "Routing:Groups:default:Typo")]
    [InlineData("""{"Routing":{"Groups":{"default":{"Enabled":false,"Models":{"id":"m"}}}}}""", "Routing:Groups:default:Models")]
    [InlineData("""{"Routing":{"Models":{"m":{"Capabilities":null}}}}""", "Routing:Models:m:Capabilities")]
    public void Rejects_unknown_and_malformed_routing_from_a_file(string json, string failedPath)
    {
        WithRoutingFile(json, configuration =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
            error.Message.Should().ContainEquivalentOf(failedPath);
        });
    }

    [Theory]
    [InlineData("ROUTING__NODES__LOCAL__BASEURLTYPO", "http://localhost", "Routing:Nodes:local:BaseUrlTypo")]
    [InlineData("ROUTING__MODELS__M__NODES__0", "local", "Routing:Models:m:Nodes")]
    [InlineData("ROUTING__GROUPS", "invalid", "Routing:Groups")]
    [InlineData("ROUTING__GROUPS____MODELS", "m", "Routing:Groups:")]
    [InlineData("ROUTING__GROUPS__DEFAULT__TYPO", "disabled does not suppress validation", "Routing:Groups:default:Typo")]
    public void Rejects_unknown_and_malformed_routing_from_real_environment_variables(string key, string value, string failedPath)
    {
        WithRoutingFile("""{"Routing":{"Groups":{"default":{"Enabled":false}}}}""", configuration =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
            error.Message.Should().ContainEquivalentOf(failedPath);
        }, (key, value));
    }

    [Fact]
    public void File_environment_and_database_use_the_same_case_insensitive_fields_and_precedence()
    {
        WithRoutingFile("""
            {"routing":{"nodes":{"local":{"BaseUrl":"http://file.example"}},"groups":{"staged":{"Enabled":false}},
                "downloads":{"Enabled":false},"observation":{"PollIntervalMs":2500}}}
            """, configuration =>
        {
            var runtime = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);
            runtime.Nodes["local"].BaseUrl.Should().Be(new Uri("http://runtime.example"));
            runtime.Groups.Should().NotContainKey("staged");
            runtime.AllowModelDownloads.Should().BeTrue();
            runtime.Observation.PollInterval.Should().Be(TimeSpan.FromMilliseconds(3000));

            var persisted = RoutingConfiguration.Load(configuration.GetSection("Routing"),
                new Dictionary<string, string>
                {
                    ["ROUTING:NODES:LOCAL:BASEURL"] = "http://persisted.example",
                    ["ROUTING:DOWNLOADS:ENABLED"] = "false",
                    ["ROUTING:OBSERVATION:POLLINTERVALMS"] = "500"
                });
            persisted.Nodes["local"].BaseUrl.Should().Be(new Uri("http://persisted.example"));
            persisted.AllowModelDownloads.Should().BeFalse();
            persisted.Observation.PollInterval.Should().Be(TimeSpan.FromMilliseconds(500));
        }, ("Routing__Nodes__LOCAL__BASEURL", "http://runtime.example"),
            ("ROUTING__DOWNLOADS__ENABLED", "true"), ("ROUTING__OBSERVATION__POLLINTERVALMS", "3000"));
    }

    [Fact]
    public void Database_overrides_can_complete_empty_file_entries()
    {
        WithRoutingFile("""
            {"Routing":{"Nodes":{"staged":{}},"Groups":{"staged":{}}}}
            """, configuration =>
        {
            var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), new Dictionary<string, string>
            {
                ["Routing:Nodes:staged:BaseUrl"] = "http://staged.example",
                ["Routing:Groups:staged:Models"] = "m"
            });

            routing.Nodes["staged"].BaseUrl.Should().Be(new Uri("http://staged.example"));
            routing.Groups["staged"].Models.Should().Equal("m");
        });
    }

    [Fact]
    public void Explicit_group_names_model_ids()
    {
        var routing = RoutingConfiguration.Load(Defaults().GetSection("Routing"), []);
        routing.Groups["default"].Models.Should().Equal("m");
        routing.Groups["default"].CapabilityTags.Should().BeEmpty();
        routing.Models["m"].Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Interrupted_retry_limit_defaults_to_zero_and_uses_effective_routing_precedence()
    {
        RoutingConfiguration.Load(Defaults().GetSection("Routing"), []).MaxInterruptedRetries.Should().Be(0);
        WithRoutingFile("""{"Routing":{"AsyncExecution":{"MaxInterruptedRetries":1}}}""", configuration =>
        {
            RoutingConfiguration.Load(configuration.GetSection("Routing"), []).MaxInterruptedRetries.Should().Be(2);
            RoutingConfiguration.Load(configuration.GetSection("Routing"),
                [new("ROUTING:ASYNCEXECUTION:MAXINTERRUPTEDRETRIES", "3")]).MaxInterruptedRetries.Should().Be(3);
            var invalid = Assert.Throws<InvalidOperationException>(() => RoutingConfiguration.Load(configuration.GetSection("Routing"),
                [new("Routing:AsyncExecution:MaxInterruptedRetries", "-1")]));
            invalid.Message.Should().Contain("Routing:AsyncExecution:MaxInterruptedRetries");
        }, ("Routing__AsyncExecution__MaxInterruptedRetries", "2"));
    }

    [Fact]
    public void Legacy_configuration_without_observation_fields_uses_compatibility_defaults()
    {
        var config = Configuration(
            ("Routing:Nodes:a:BaseUrl", "http://a.example"), ("Routing:Models:m:BackendModel", "file-model"),
            ("Routing:Models:m:Nodes", "a"), ("Routing:Groups:default:Models", "m"));

        var routing = RoutingConfiguration.Load(config.GetSection("Routing"), []);

        routing.Observation.Should().Be(new ProbeSettings(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1500), 4));
        routing.Residency.Should().Be(new ResidencyOptions(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(250), TimeSpan.FromMinutes(30)));
        routing.Nodes["a"].MaxSlots.Should().Be(1);
        routing.Nodes["a"].MemoryBudgetMiB.Should().BeNull();
    }

    [Fact]
    public void Fleet_settings_use_file_then_environment_then_persisted_precedence()
    {
        WithRoutingFile("""
            {"Routing":{"Observation":{"PollIntervalMs":500},"Residency":{"PreparationTimeoutMs":4000,"PollIntervalMs":150},
                "Nodes":{"local":{"MaxSlots":2,"MemoryBudgetMiB":1024}},
                "Models":{"m":{"EstimatedMemoryMiB":1024,"ContextTokens":2048,"MaxInputBytes":8192,"EstimatedLoadTimeMs":0}}}}
            """, configuration =>
        {
            var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), new Dictionary<string, string>
            {
                ["ROUTING:OBSERVATION:POLLINTERVALMS"] = "300",
                ["Routing:Residency:PreparationTimeoutMs"] = "8000",
                ["Routing:Models:m:EstimatedMemoryMiB"] = "512"
            });

            routing.Observation.PollInterval.Should().Be(TimeSpan.FromMilliseconds(300));
            routing.Observation.ProbeTimeout.Should().Be(TimeSpan.FromMilliseconds(1500));
            routing.Residency.Should().Be(new ResidencyOptions(TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(150), TimeSpan.FromMinutes(30)));
            routing.Nodes["local"].MaxSlots.Should().Be(3);
            routing.Nodes["local"].MemoryBudgetMiB.Should().Be(1024);
            var model = routing.Models["m"];
            model.EstimatedMemoryMiB.Should().Be(512);
            model.ContextTokens.Should().Be(2048);
            model.MaxInputBytes.Should().Be(8192);
            model.EstimatedLoadTime.Should().Be(TimeSpan.Zero);
        }, ("Routing__Observation__PollIntervalMs", "400"), ("Routing__Nodes__local__MaxSlots", "3"),
            ("Routing__Residency__PreparationTimeoutMs", "6000"));
    }

    [Theory]
    [InlineData("Routing:Nodes:local:MaxSlots", "0")]
    [InlineData("Routing:Nodes:local:MemoryBudgetMiB", "-1")]
    [InlineData("Routing:Models:m:EstimatedMemoryMiB", "1.5")]
    [InlineData("Routing:Models:m:ContextTokens", "0")]
    [InlineData("Routing:Models:m:MaxInputBytes", "invalid")]
    [InlineData("Routing:Models:m:EstimatedLoadTimeMs", "-1")]
    [InlineData("Routing:Observation:PollIntervalMs", "0")]
    [InlineData("Routing:Observation:ProbeTimeoutMs", "0")]
    [InlineData("Routing:Observation:MaxConcurrentProbes", "invalid")]
    [InlineData("Routing:Observation:Typo", "40")]
    [InlineData("Routing:Observation:ProbeTimeoutMs:extra", "40")]
    [InlineData("Routing:Observation", "scalar")]
    [InlineData("Routing:Residency:PreparationTimeoutMs", "0")]
    [InlineData("Routing:Residency:PollIntervalMs", "-1")]
    [InlineData("Routing:Residency:LoadSampleMaxAgeMs", "invalid")]
    [InlineData("Routing:Residency:Typo", "40")]
    public void Rejects_invalid_fleet_settings_and_structures(string setting, string value)
    {
        var configuration = Defaults();
        configuration[setting] = value;
        var error = Assert.Throws<InvalidOperationException>(() => RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
        error.Message.Should().Contain(setting.Replace(":extra", ""));
    }

    [Fact]
    public void Hard_capacity_excludes_incompatible_pairs_and_an_input_estimate_remains_admissible()
    {
        var configuration = Defaults();
        configuration["Routing:Nodes:local:MemoryBudgetMiB"] = "100";
        configuration["Routing:Nodes:extra:BaseUrl"] = "http://extra.example";
        configuration["Routing:Nodes:extra:MemoryBudgetMiB"] = "200";
        configuration["Routing:Models:m:Nodes"] = "local,extra";
        configuration["Routing:Models:m:EstimatedMemoryMiB"] = "150";
        configuration["Routing:Models:m:ContextTokens"] = "200";
        configuration["Routing:Models:m:MaxInputBytes"] = "1000";
        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);

        routing.EnumerateTargets("default", [], new InferenceDemand(1000, 1000, 50)).Select(target => target.NodeId)
            .Should().Equal("extra");
        routing.EnumerateTargets("default", [], new InferenceDemand(1001, 200, null)).Should().BeEmpty();
        routing.EnumerateTargets("default", [], new InferenceDemand(100, 30, 200)).Should().BeEmpty();
    }

    [Fact]
    public void Explicit_group_enumerates_every_node_of_each_member_with_all_required_capabilities()
    {
        var configuration = Defaults();
        configuration["Routing:Nodes:second:BaseUrl"] = "http://second.example";
        configuration["Routing:Nodes:third:BaseUrl"] = "http://third.example";
        configuration["Routing:Models:m:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:m:Nodes"] = "local,SECOND";
        configuration["Routing:Models:preferred:BackendModel"] = "served";
        configuration["Routing:Models:preferred:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:preferred:Nodes"] = "third,local";
        configuration["Routing:Models:text:BackendModel"] = "text";
        configuration["Routing:Models:text:Capabilities"] = "tool_use";
        configuration["Routing:Models:text:Nodes"] = "local";
        configuration["Routing:Models:external:BackendModel"] = "other";
        configuration["Routing:Models:external:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:external:Nodes"] = "local";
        configuration["Routing:Groups:default:Models"] = "m,preferred,text";
        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);

        var targets = routing.EnumerateTargets("DEFAULT", [Capability.Vision, Capability.ToolUse]);

        targets.Select(target => (target.NodeId, target.ModelId, target.BackendModel)).Should().BeEquivalentTo(
            [("local", "m", "file-model"), ("SECOND", "m", "file-model"),
             ("third", "preferred", "served"), ("local", "preferred", "served")]);
        targets.Single(target => target.NodeId == "third").BaseUrl.Should().Be(new Uri("http://third.example"));
    }

    [Fact]
    public void Capability_groups_enumerate_models_with_all_group_and_request_tags()
    {
        var configuration = Defaults();
        configuration["Routing:Models:m:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:alt:Capabilities"] = "vision";
        configuration["Routing:Models:alt:BackendModel"] = "alt-served";
        configuration["Routing:Models:alt:Nodes"] = "local";
        configuration["Routing:Groups:tool:CapabilityTags"] = "tool_use";
        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);

        routing.EnumerateTargets("tool", [Capability.Vision]).Select(target => target.ModelId).Should().Equal("m");
        routing.EnumerateTargets("tool", [Capability.Parse("audio")]).Should().BeEmpty();
        routing.EnumerateTargets("missing", []).Should().BeEmpty();
    }

    [Theory]
    [InlineData("ConnectionStrings:Postgres", "some-other-database")]
    [InlineData("Bootstrap:ApiKey", "new-key")]
    [InlineData("Routing:Groups:default:Typo", "ignored")]
    [InlineData("Routing:Groups::Models", "m")]
    [InlineData("Routing:Groups:default", "")]
    [InlineData("Routing:Models:m:Nodes:0", "local")]
    public void Rejects_unrecognized_override_paths(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            RoutingConfiguration.Load(Defaults().GetSection("Routing"), new Dictionary<string, string> { [key] = value }));
        error.Message.Should().Contain(key);
    }

    [Theory]
    [InlineData("Routing:Nodes:local:BaseUrl", "relative", "Routing:Nodes:local")]
    [InlineData("Routing:Models:m:BackendModel", " ", "Routing:Models:m")]
    [InlineData("Routing:Models:m:Nodes", "other", "Routing:Models:m")]
    [InlineData("Routing:Models:m:Nodes", "local,", "Routing:Models:m")]
    [InlineData("Routing:Models:m:Capabilities", "vision,", "Routing:Models:m")]
    [InlineData("Routing:Groups:default:Models", "absent", "Routing:Groups:default")]
    [InlineData("Routing:Groups:default:Models", "", "Routing:Groups:default")]
    [InlineData("Routing:Groups:default:CapabilityTags", "vision", "Routing:Groups:default")]
    [InlineData("Routing:Groups:default:Enabled", "maybe", "Routing:Groups:default")]
    [InlineData("Routing:Models:bad model:Nodes", "local", "Routing:Models:bad model")]
    public void Rejects_invalid_effective_routing(string key, string value, string errorPath)
    {
        var configuration = Defaults();
        configuration[key] = value;
        var error = Assert.Throws<InvalidOperationException>(() =>
            RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
        error.Message.Should().Contain(errorPath);
    }

    [Fact]
    public void Capability_matching_is_case_sensitive_for_group_configuration()
    {
        var configuration = Defaults();
        configuration["Routing:Models:m:Capabilities"] = "Vision";
        configuration["Routing:Groups:default:Models"] = "";
        configuration["Routing:Groups:default:CapabilityTags"] = "vision";

        var error = Assert.Throws<InvalidOperationException>(() =>
            RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
        error.Message.Should().Contain("Routing:Groups:default");
    }

    [Fact]
    public void Rejects_tag_group_that_has_no_model_with_all_tags()
    {
        var configuration = Defaults();
        configuration["Routing:Models:m:Capabilities"] = "vision";
        configuration["Routing:Groups:default:Models"] = "";
        configuration["Routing:Groups:default:CapabilityTags"] = "vision, tool_use";

        var error = Assert.Throws<InvalidOperationException>(() =>
            RoutingConfiguration.Load(configuration.GetSection("Routing"), []));
        error.Message.Should().Contain("Routing:Groups:default");
    }

    [Fact]
    public void Reads_env_configuration_key_and_hashes_with_no_stored_raw_value()
    {
        var config = Configuration(("Bootstrap:ApiKey", "key"));
        var verifier = BootstrapCredential.ReadVerifier(config);
        verifier.Should().Be("2C70E12B7A0646F92279F427C7B38E7334D8E5389CFF167A1DC30E73F826B683");
    }

    [Fact]
    public void End_of_line_in_a_mounted_secret_is_removed()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "key\r\n");
            BootstrapCredential.ReadVerifier(Configuration(("Bootstrap:ApiKeyFile", path)))
                .Should().Be(BootstrapCredential.CreateVerifier("key"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Absent_bootstrap_setting_returns_no_verifier()
    {
        BootstrapCredential.ReadVerifier(Configuration()).Should().BeNull();
    }

    [Theory]
    [InlineData("bad key", null, "must be a nonempty bearer token")]
    [InlineData("alpha,beta", null, "must be a nonempty bearer token")]
    [InlineData("ümlaut", null, "must be a nonempty bearer token")]
    [InlineData("one=two", null, "must be a nonempty bearer token")]
    [InlineData("==", null, "must be a nonempty bearer token")]
    [InlineData("key", "/not-checked", "only one")]
    [InlineData(null, "/path/that/does/not/exist", "could not be read")]
    public void Rejects_invalid_bootstrap_settings(string? value, string? file, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            BootstrapCredential.ReadVerifier(Configuration(("Bootstrap:ApiKey", value), ("Bootstrap:ApiKeyFile", file))));
        error.Message.Should().Contain(expected).And.NotContain("bad key");
    }

    [Theory]
    [InlineData("key", "Bearer key")]
    [InlineData("token-A._~+/09==", "bearer token-A._~+/09==")]
    public void Bootstrap_and_HTTP_resolve_the_same_verifiers(string key, string authorization)
    {
        var headers = new HeaderDictionary { ["Authorization"] = authorization };
        BootstrapCredential.RequestVerifier(headers).Should().Be(BootstrapCredential.ReadVerifier(Configuration(("Bootstrap:ApiKey", key))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic key")]
    [InlineData("Bearer")]
    [InlineData("Bearer another key")]
    [InlineData("Bearer alpha,beta")]
    public void Does_not_verify_invalid_authorization(string? authorization)
    {
        var headers = new HeaderDictionary();
        if (authorization is not null)
        {
            headers["Authorization"] = authorization;
        }
        BootstrapCredential.RequestVerifier(headers).Should().BeNull();
    }

    [Fact]
    public void Does_not_verify_repeated_authorization()
    {
        var headers = new HeaderDictionary { ["Authorization"] = new StringValues(["Bearer one", "Bearer two"]) };
        BootstrapCredential.RequestVerifier(headers).Should().BeNull();
    }

    private static void WithRoutingFile(
        string json, Action<IConfigurationRoot> verify, params (string Key, string Value)[] variables)
    {
        var path = Path.GetTempFileName();
        var prefix = $"TOKUEUE_TEST_{Guid.NewGuid():N}_";
        try
        {
            File.WriteAllText(path, json);
            foreach (var (key, value) in variables)
            {
                Environment.SetEnvironmentVariable(prefix + key, value);
            }
            using var configuration = new ConfigurationManager();
            configuration.AddConfiguration(Defaults()).AddJsonFile(path).AddEnvironmentVariables(prefix);
            verify(configuration);
        }
        finally
        {
            foreach (var (key, _) in variables)
            {
                Environment.SetEnvironmentVariable(prefix + key, null);
            }
            File.Delete(path);
        }
    }

    private static IConfigurationRoot Defaults() => Configuration(
        ("Routing:Observation:PollIntervalMs", "2000"),
        ("Routing:Observation:ProbeTimeoutMs", "1500"),
        ("Routing:Observation:MaxConcurrentProbes", "4"),
        ("Routing:Nodes:local:BaseUrl", "http://localhost:8080"),
        ("Routing:Models:m:BackendModel", "file-model"),
        ("Routing:Models:m:Nodes", "local"),
        ("Routing:Groups:default:Models", "m"));

    private static IConfigurationRoot Configuration(params (string Name, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(pair =>
            new KeyValuePair<string, string?>(pair.Name, pair.Value))).Build();
}
