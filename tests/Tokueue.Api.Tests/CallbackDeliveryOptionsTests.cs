using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class CallbackDeliveryOptionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly CallbackDeliveryOptions Options = new(
        MaxAttempts: 4, MaxConcurrentReceivers: 2, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    [InlineData(299)]
    public void Any_2xx_acknowledges_delivery(int code)
    {
        var update = Options.Resolve(new(CallbackSendOutcome.Response, (HttpStatusCode)code), 2, Now);
        update.Status.Should().Be(DeliveryStatus.Delivered);
        update.NextAttemptAt.Should().BeNull();
        update.CompletedAt.Should().Be(Now);
        update.Error.Should().BeNull();
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(599)]
    public void Transient_HTTP_reschedules_until_the_attempt_limit(int code)
    {
        var result = new CallbackSendResult(CallbackSendOutcome.Response, (HttpStatusCode)code);
        var retry = Options.Resolve(result, 1, Now);
        retry.Status.Should().Be(DeliveryStatus.Pending);
        retry.NextAttemptAt.Should().Be(Now.AddSeconds(4));
        retry.CompletedAt.Should().BeNull();
        retry.Error.Should().Be($"http_{code}");
        Options.Resolve(result, 2, Now).NextAttemptAt.Should().Be(Now.AddSeconds(8));
        Options.Resolve(result, 3, Now).NextAttemptAt.Should().Be(Now.AddSeconds(10));
        var exhausted = Options.Resolve(result, 4, Now);
        exhausted.Status.Should().Be(DeliveryStatus.Exhausted);
        exhausted.NextAttemptAt.Should().BeNull();
        exhausted.CompletedAt.Should().Be(Now);
        exhausted.Error.Should().Be($"http_{code}");
    }

    [Theory]
    [InlineData(302)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(409)]
    public void Other_HTTP_responses_permanently_fail_delivery(int code)
    {
        var update = Options.Resolve(new(CallbackSendOutcome.Response, (HttpStatusCode)code), 1, Now);
        update.Status.Should().Be(DeliveryStatus.Exhausted);
        update.NextAttemptAt.Should().BeNull();
        update.CompletedAt.Should().Be(Now);
        update.Error.Should().Be($"http_{code}");
    }

    [Theory]
    [InlineData(CallbackSendOutcome.TimedOut, "timeout")]
    [InlineData(CallbackSendOutcome.TransportFailure, "transport_failure")]
    public void Transport_failures_and_timeouts_are_retryable(CallbackSendOutcome outcome, string error)
    {
        var update = Options.Resolve(new(outcome), 1, Now);
        update.Status.Should().Be(DeliveryStatus.Pending);
        update.NextAttemptAt.Should().Be(Now.AddSeconds(4));
        update.Error.Should().Be(error);
    }

    [Fact]
    public void A_revoked_destination_is_terminal()
    {
        var update = Options.Resolve(new(CallbackSendOutcome.DestinationDenied), 1, Now);
        update.Status.Should().Be(DeliveryStatus.Exhausted);
        update.CompletedAt.Should().Be(Now);
        update.Error.Should().Be("destination_denied");
    }

    [Theory]
    [InlineData(CallbackSendOutcome.Response)]
    [InlineData((CallbackSendOutcome)int.MaxValue)]
    public void Invalid_transport_result_is_a_programming_error(CallbackSendOutcome outcome)
    {
        var act = () => Options.Resolve(new(outcome), 1, Now);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Database_settings_override_the_effective_file_and_runtime_settings()
    {
        using var configuration = DeliverySettings();
        var options = CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"),
            [KeyValuePair.Create("callbacks:delivery:maxattempts", "9"), KeyValuePair.Create("Callbacks:Delivery:PollIntervalMs", "40")]);
        options.MaxAttempts.Should().Be(9);
        options.MaxConcurrentReceivers.Should().Be(2);
        options.PollInterval.Should().Be(TimeSpan.FromMilliseconds(40));
        options.InitialBackoff.Should().Be(TimeSpan.FromMilliseconds(100));
        options.MaxBackoff.Should().Be(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public void Configuration_from_before_callback_delivery_uses_default_options()
    {
        using var configuration = new ConfigurationManager();
        var options = CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"), []);
        options.Should().Be(new CallbackDeliveryOptions(8, 4, TimeSpan.FromMilliseconds(250),
            TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData("Callbacks:Delivery")]
    [InlineData("Callbacks:Delivery:MaxAttempts:Nested")]
    [InlineData("Callbacks:Delivery:Unknown")]
    public void Malformed_delivery_section_is_rejected(string key)
    {
        using var configuration = DeliverySettings();
        configuration[key] = "3";
        var act = () => CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"), []);
        act.Should().Throw<InvalidOperationException>().WithMessage("*setting*");
    }

    [Fact]
    public void An_explicit_null_delivery_setting_is_rejected()
    {
        using var configuration = DeliverySettings();
        configuration["Callbacks:Delivery:MaxAttempts"] = null;
        var act = () => CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"), []);
        act.Should().Throw<InvalidOperationException>().WithMessage("*setting*");
    }

    [Theory]
    [InlineData("MaxAttempts", "0")]
    [InlineData("MaxAttempts", "33")]
    [InlineData("MaxConcurrentReceivers", "100")]
    [InlineData("PollIntervalMs", "invalid")]
    [InlineData("InitialBackoffMs", "0")]
    [InlineData("InitialBackoffMs", "600")]
    [InlineData("MaxBackoffMs", "99")]
    [InlineData("MaxBackoffMs", "86400001")]
    public void Invalid_settings_fail_startup(string field, string value)
    {
        using var configuration = DeliverySettings();
        var key = $"Callbacks:Delivery:{field}";
        configuration[key] = value;
        var act = () => CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"), []);
        act.Should().Throw<InvalidOperationException>().WithMessage("*Callbacks:Delivery*");
    }

    [Theory]
    [InlineData("Callbacks:Delivery:Unknown")]
    [InlineData("Callbacks:Delivery:MaxAttempts:Nested")]
    [InlineData("Routing:Downloads:Enabled")]
    public void Unknown_override_paths_are_rejected(string key)
    {
        using var configuration = DeliverySettings();
        var act = () => CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"), [KeyValuePair.Create(key, "3")]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*override*");
    }

    [Fact]
    public void Duplicate_case_insensitive_overrides_are_rejected()
    {
        using var configuration = DeliverySettings();
        var act = () => CallbackDeliveryOptions.Load(configuration.GetSection("Callbacks:Delivery"),
            [KeyValuePair.Create("Callbacks:Delivery:MaxAttempts", "3"), KeyValuePair.Create("Callbacks:Delivery:MAXATTEMPTS", "3")]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*override*");
    }

    private static ConfigurationManager DeliverySettings()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Callbacks:Delivery:MaxAttempts"] = "4",
            ["Callbacks:Delivery:MaxConcurrentReceivers"] = "2",
            ["Callbacks:Delivery:PollIntervalMs"] = "20",
            ["Callbacks:Delivery:InitialBackoffMs"] = "100",
            ["Callbacks:Delivery:MaxBackoffMs"] = "500"
        });
        return configuration;
    }
}
