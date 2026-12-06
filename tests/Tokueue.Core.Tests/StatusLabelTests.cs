using Tokueue.Core;
using Xunit;

namespace Tokueue.Core.Tests;

public class StatusLabelTests
{
    [Theory]
    [InlineData("West", "west")]
    [InlineData("PRIVATE/path", "private/path")]
    public void Routing_labels_match_scheduler_identity_across_case(string first, string second) =>
        Assert.Equal(StatusLabel.Routing(first, "rig"), StatusLabel.Routing(second, "rig"));

    [Theory]
    [InlineData("build-agent.v2", true, "build-agent.v2")]
    [InlineData("", false, "unknown")]
    [InlineData("unknown", false, "unknown")]
    public void Preserves_safe_explicit_labels_and_the_missing_source(string source, bool explicitSource, string expected) =>
        Assert.Equal(expected, StatusLabel.Source(source, explicitSource));

    [Theory]
    [InlineData("private-agent/4.0", false)]
    [InlineData("single-agent", false)]
    [InlineData("https://private.example/callback", true)]
    [InlineData("contains<script>", true)]
    public void Private_or_unstructured_values_have_stable_opaque_labels(string source, bool explicitSource)
    {
        var label = StatusLabel.Source(source, explicitSource);
        Assert.StartsWith(explicitSource ? "source-" : "agent-", label);
        Assert.DoesNotContain(source, label);
        Assert.Equal(label, StatusLabel.Source(source, explicitSource));
        Assert.NotEqual(label, StatusLabel.Source(source + "2", explicitSource));
    }
}
