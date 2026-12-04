using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Tokueue.Api;
using Tokueue.Core;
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
            {"routing":{"nodes":{"local":{"BaseUrl":"http://file.example"}},"groups":{"staged":{"Enabled":false}}}}
            """, configuration =>
        {
            var runtime = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);
            runtime.Nodes["local"].BaseUrl.Should().Be(new Uri("http://runtime.example"));
            runtime.Groups.Should().NotContainKey("staged");

            var persisted = RoutingConfiguration.Load(configuration.GetSection("Routing"),
                new Dictionary<string, string> { ["ROUTING:NODES:LOCAL:BASEURL"] = "http://persisted.example" });
            persisted.Nodes["local"].BaseUrl.Should().Be(new Uri("http://persisted.example"));
        }, ("Routing__Nodes__LOCAL__BASEURL", "http://runtime.example"));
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

    [Theory]
    [InlineData("preferred", "preferred")]
    [InlineData("m", "preferred")]
    [InlineData("external", "preferred")]
    [InlineData(null, "preferred")]
    public void Group_membership_and_capabilities_take_precedence_over_the_specific_model(
        string? specific, string expected)
    {
        var configuration = Defaults();
        configuration["Routing:Nodes:second:BaseUrl"] = "http://second.example";
        configuration["Routing:Models:m:Capabilities"] = "vision";
        configuration["Routing:Models:preferred:BackendModel"] = "served";
        configuration["Routing:Models:preferred:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:preferred:Nodes"] = "second,local";
        configuration["Routing:Models:external:BackendModel"] = "other";
        configuration["Routing:Models:external:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:external:Nodes"] = "local";
        configuration["Routing:Groups:default:Models"] = "m,preferred";
        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);

        var target = routing.Resolve(new AdmissionInput(
            "DEFAULT", specific, LatencyClass.Conversation, false, null, [Capability.ToolUse], "unknown", null));

        target!.ModelId.Should().Be(expected);
        target.BaseUrl.Should().Be(new Uri("http://second.example"));
        target.BackendModel.Should().Be("served");
    }

    [Fact]
    public void Capability_groups_select_models_with_all_group_and_request_tags_and_honor_eligible_preferences()
    {
        var configuration = Defaults();
        configuration["Routing:Models:m:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:alt:Capabilities"] = "vision,tool_use";
        configuration["Routing:Models:alt:BackendModel"] = "alt-served";
        configuration["Routing:Models:alt:Nodes"] = "local";
        configuration["Routing:Groups:tool:CapabilityTags"] = "tool_use";
        var routing = RoutingConfiguration.Load(configuration.GetSection("Routing"), []);
        var input = new AdmissionInput(
            "tool", null, LatencyClass.Conversation, false, null, [Capability.Vision], "unknown", null);
        routing.Resolve(input)!.ModelId.Should().Be("alt");
        routing.Resolve(input with { SpecificModel = "M" })!.ModelId.Should().Be("m");
        routing.Resolve(input with { RequiredCapabilities = [Capability.Parse("audio")] }).Should().BeNull();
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
        ("Routing:Nodes:local:BaseUrl", "http://localhost:8080"),
        ("Routing:Models:m:BackendModel", "file-model"),
        ("Routing:Models:m:Nodes", "local"),
        ("Routing:Groups:default:Models", "m"));

    private static IConfigurationRoot Configuration(params (string Name, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(pair =>
            new KeyValuePair<string, string?>(pair.Name, pair.Value))).Build();
}
