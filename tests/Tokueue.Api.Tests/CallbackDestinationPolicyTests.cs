using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Tokueue.Api;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class CallbackDestinationPolicyTests
{
    private const string Url = "https://receiver.test:9443/hook?token=private";
    private const string Destination = "Callbacks:Destinations:receiver:";

    [Fact]
    public void Empty_policy_denies_all_destinations()
    {
        Load().Allows(Url).Should().BeFalse();
    }

    [Theory]
    [InlineData(Url, true)]
    [InlineData("https://receiver.test:9443/hook?token=other", false)]
    [InlineData("https://receiver.test:9443/hook?token=private&extra=1", false)]
    [InlineData("https://receiver.test:9443/hook/private?token=private", false)]
    [InlineData("http://receiver.test:9443/hook?token=private", false)]
    [InlineData("https://receiver.test/hook?token=private", false)]
    [InlineData("https://Receiver.test:9443/hook?token=private", false)]
    [InlineData("https://receiver.test:9443/hook?token=private#", false)]
    public void Policy_matches_the_exact_configured_endpoint(string requested, bool allowed)
    {
        Load(Url, "10.1.2.3, ::1").Allows(requested).Should().Be(allowed);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000/hook", "127.0.0.1")]
    [InlineData("https://[::1]:8000/hook", "::1")]
    [InlineData("http://１２７。０。０。１/hook", "127.0.0.1")]
    [InlineData(Url, "192.168.10.2, 172.16.0.55, fd31::1, 2001:4860::2")]
    [InlineData(Url, "::ffff:127.0.0.1")]
    [InlineData("https://bücher.example/hook", "127.0.0.1")]
    public void Accepts_explicit_private_and_loopback_pins(string url, string address)
    {
        Load(url, address).Allows(url).Should().BeTrue();
    }

    [Theory]
    [InlineData("http://10.1.2.3:8000/hook", "10.1.2.0/24")]
    [InlineData("http://10.1.2.3:8000/hook", "10.1.2.4/24")]
    [InlineData("https://[fd31::4]:8000/hook", "fd31::/64")]
    [InlineData("https://[::ffff:10.1.2.3]/hook", "10.1.2.0/24")]
    [InlineData("https://10.1.2.3/hook", "::ffff:10.1.2.0/120")]
    [InlineData("https://10.1.2.3/hook", "0.0.0.0/0")]
    [InlineData("https://[fd31::4]/hook", "::/0")]
    [InlineData("https://[fd31::4]/hook", "192.168.10.0/24, fd31::/64")]
    public void Literal_endpoint_must_be_contained_in_an_operator_configured_network(string url, string addresses)
    {
        Load(url, addresses).Allows(url).Should().BeTrue();
    }

    [Theory]
    [InlineData("ftp://receiver.test/hook", "10.1.2.3")]
    [InlineData("https://user:password@receiver.test/hook", "10.1.2.3")]
    [InlineData("https://@receiver.test/hook", "10.1.2.3")]
    [InlineData("https://receiver.test/hook#fragment", "10.1.2.3")]
    [InlineData("https://receiver.test/hook#", "10.1.2.3")]
    [InlineData("https://receiver.test:0/hook", "10.1.2.3")]
    [InlineData("https://\u0301receiver.test/hook", "10.1.2.3")]
    [InlineData("https://receiver.test/hook", null)]
    [InlineData("https://receiver.test/hook", "")]
    [InlineData("https://receiver.test/hook", "10.1.2.3,")]
    [InlineData("https://receiver.test/hook", "receiver.test")]
    [InlineData("https://[fe80::a%25en0]/hook", "fe80::/64")]
    [InlineData("http://127.0.0.1:9000/hook", "127.0.0.2/32")]
    [InlineData("https://[fd31::4]/hook", "fd30::/64")]
    [InlineData(Url, "10.1.2.0/33")]
    [InlineData(Url, "fd31::/129")]
    [InlineData(Url, "10.1.2.0/255.255.255.0")]
    [InlineData(Url, "10.1.2.0/")]
    [InlineData(Url, "fe80::1%1/128")]
    [InlineData(Url, "127.1/32")]
    [InlineData("http://0.0.0.0/hook", "0.0.0.0/0")]
    [InlineData("http://０。０。０。０/hook", "0.0.0.0/0")]
    [InlineData("http://[::]/hook", "::/0")]
    public void Invalid_destination_configuration_fails_startup_without_exposing_values(string url, string? address)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Load(url, address));

        error.Message.Should().Contain("Callbacks:Destinations:receiver");
        error.Message.Should().NotContain(url);
        if (!string.IsNullOrEmpty(address))
        {
            error.Message.Should().NotContain(address);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    public void DNS_hostname_length_is_validated_before_the_system_resolver(string root)
    {
        var label = new string('a', 63);
        var longest = $"https://{label}.{label}.{label}.{new string('b', 61)}{root}/hook";
        var oversized = $"https://{label}.{label}.{label}.{label}{root}/hook";

        Load(longest, "127.0.0.1").Allows(longest).Should().BeTrue();
        var error = Assert.Throws<InvalidOperationException>(() => Load(oversized, "127.0.0.1"));
        error.Message.Should().Contain("Callbacks:Destinations:receiver:Url");
        error.Message.Should().NotContain(oversized);
    }

    [Fact]
    public void Database_override_replaces_runtime_and_can_revoke_existing_destination()
    {
        var first = Load(Url, "127.0.0.1",
            new KeyValuePair<string, string>("CALLBACKS:DESTINATIONS:RECEIVER:URL", "http://127.0.0.1/callback"));
        first.Allows(Url).Should().BeFalse();
        first.Allows("http://127.0.0.1/callback").Should().BeTrue();

        var revoked = Load(Url, "127.0.0.1", new KeyValuePair<string, string>(Destination + "Enabled", "false"));
        revoked.Allows(Url).Should().BeFalse();
    }

    [Theory]
    [InlineData("Callbacks:TimeoutMs", "0")]
    [InlineData("Callbacks:TimeoutMs", "60001")]
    [InlineData("Callbacks:TimeoutMs", "slow")]
    [InlineData(Destination + "Enabled", "maybe")]
    [InlineData(Destination + "Address", "127.0.0.1")]
    [InlineData("Callbacks:Destinations:bad name:Enabled", "false")]
    public void Invalid_override_settings_fail_startup(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Load(Url, "127.0.0.1", new KeyValuePair<string, string>(key, value)));
        error.Message.ToLowerInvariant().Should().Contain("callback");
    }

    [Fact]
    public void Duplicate_exact_urls_and_case_insensitive_override_keys_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => Load(Url, "127.0.0.1",
            new("Callbacks:Destinations:other:Url", Url), new("Callbacks:Destinations:other:Addresses", "::1")));
        Assert.Throws<InvalidOperationException>(() => Load(Url, "127.0.0.1",
            new(Destination + "Enabled", "true"), new(Destination.ToUpperInvariant() + "ENABLED", "false")));
    }

    [Theory]
    [InlineData("Callbacks")]
    [InlineData("Callbacks:Destinations")]
    [InlineData("Callbacks:Destinations:receiver")]
    [InlineData("Callbacks:Destinations:receiver:Unexpected")]
    [InlineData("Callbacks:Destinations:bad name:Enabled")]
    [InlineData("Callbacks:Destinations:receiver:Url:Nested")]
    [InlineData("Callbacks:Unknown")]
    public void Malformed_runtime_setting_shapes_are_rejected(string key)
    {
        using var configuration = new ConfigurationManager();
        configuration[key] = "unexpected";
        Assert.Throws<InvalidOperationException>(() => CallbackDestinationPolicy.Load(configuration.GetSection("Callbacks"), []));
    }

    private static CallbackDestinationPolicy Load(string? url = null, string? addresses = null,
        params KeyValuePair<string, string>[] overrides)
    {
        using var configuration = new ConfigurationManager();
        if (url is not null)
        {
            configuration[Destination + "Url"] = url;
        }
        if (addresses is not null)
        {
            configuration[Destination + "Addresses"] = addresses;
        }
        return CallbackDestinationPolicy.Load(configuration.GetSection("Callbacks"), overrides);
    }
}
