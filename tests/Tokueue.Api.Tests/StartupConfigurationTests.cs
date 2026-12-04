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

    [Fact]
    public void Explicit_group_names_model_ids()
    {
        var routing = RoutingConfiguration.Load(Defaults().GetSection("Routing"), []);
        routing.Groups["default"].Models.Should().Equal("m");
        routing.Groups["default"].CapabilityTags.Should().BeEmpty();
        routing.Models["m"].Capabilities.Should().BeEmpty();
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

    private static IConfigurationRoot Defaults() => Configuration(
        ("Routing:Nodes:local:BaseUrl", "http://localhost:8080"),
        ("Routing:Models:m:BackendModel", "file-model"),
        ("Routing:Models:m:Nodes", "local"),
        ("Routing:Groups:default:Models", "m"));

    private static IConfigurationRoot Configuration(params (string Name, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(pair =>
            new KeyValuePair<string, string?>(pair.Name, pair.Value))).Build();
}
