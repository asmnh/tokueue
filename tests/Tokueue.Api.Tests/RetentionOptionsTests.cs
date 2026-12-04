using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class RetentionOptionsTests
{
    [Fact]
    public void Files_without_retention_settings_keep_the_worker_disabled()
    {
        using var configuration = new ConfigurationManager();
        RetentionOptions.Load(configuration.GetSection("Retention"), []).Should().Be(new RetentionOptions(
            false, TimeSpan.FromDays(7), TimeSpan.FromDays(30), 500, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Database_overrides_replace_effective_runtime_values_case_insensitively()
    {
        using var configuration = new ConfigurationManager();
        configuration["Retention:Enabled"] = "true";
        configuration["Retention:FulfilledDays"] = "2";
        configuration["Retention:ExhaustedDays"] = "14";
        configuration["Retention:BatchSize"] = "50";
        configuration["Retention:PollIntervalSeconds"] = "90";
        var options = RetentionOptions.Load(configuration.GetSection("Retention"),
            [KeyValuePair.Create("retention:batchsize", "22"), KeyValuePair.Create("Retention:Enabled", "false")]);
        options.Should().Be(new RetentionOptions(false, TimeSpan.FromDays(2), TimeSpan.FromDays(14), 22, TimeSpan.FromSeconds(90)));
    }

    [Theory]
    [InlineData("Retention", "true")]
    [InlineData("Retention:Unknown", "7")]
    [InlineData("Retention:Enabled:Child", "true")]
    [InlineData("Retention:Enabled", "1")]
    [InlineData("Retention:Enabled", null)]
    [InlineData("Retention:FulfilledDays", "0")]
    [InlineData("Retention:ExhaustedDays", "3651")]
    [InlineData("Retention:BatchSize", "NaN")]
    [InlineData("Retention:BatchSize", "5001")]
    [InlineData("Retention:PollIntervalSeconds", "86401")]
    public void Malformed_settings_are_rejected(string key, string? value)
    {
        using var configuration = new ConfigurationManager();
        configuration[key] = value;
        var act = () => RetentionOptions.Load(configuration.GetSection("Retention"), []);
        act.Should().Throw<InvalidOperationException>().WithMessage("*Retention*");
    }

    [Theory]
    [InlineData("Retention:Unknown")]
    [InlineData("Retention:Enabled:Child")]
    [InlineData("retention:ENABLEd")]
    public void Unknown_nested_or_duplicate_overrides_are_rejected(string key)
    {
        using var configuration = new ConfigurationManager();
        var act = () => RetentionOptions.Load(configuration.GetSection("Retention"),
            [KeyValuePair.Create("Retention:Enabled", "true"), KeyValuePair.Create(key, "true")]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*override*");
    }
}
