using AwesomeAssertions;
using Xunit;

namespace Tokueue.Core.Tests;

public sealed class CapabilityTests
{
    [Fact]
    public void Known_capabilities_use_stable_external_tags()
    {
        Capability.Vision.Value.Should().Be("vision");
        Capability.ToolUse.Value.Should().Be("tool_use");
        Capability.Parse("vision").Should().Be(Capability.Vision);
        Capability.Parse("tool_use").Should().Be(Capability.ToolUse);
    }

    [Fact]
    public void Custom_capabilities_preserve_text_and_compare_ordinally()
    {
        const string tag = "Document.OCR:v1";
        Capability.TryParse(tag, out var custom).Should().BeTrue();
        custom.Value.Should().Be(tag);
        custom.ToString().Should().Be(tag);

        var capabilities = new HashSet<Capability> { Capability.Vision, custom };
        capabilities.Should().Contain(Capability.Parse(tag));
        capabilities.Should().NotContain(Capability.Parse("document.ocr:v1"));
        capabilities.Should().NotContain(Capability.Parse("Vision"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" vision ")]
    [InlineData("vision tool_use")]
    [InlineData("vision,tool_use")]
    [InlineData("vision\u0000")]
    [InlineData("vision\u00a0tool_use")]
    public void Invalid_text_does_not_create_a_capability(string? value)
    {
        Capability.TryParse(value, out _).Should().BeFalse();
        Assert.Throws<FormatException>(() => Capability.Parse(value));
    }

    [Fact]
    public void Default_capability_has_no_external_tag()
    {
        var capability = default(Capability);
        Assert.Throws<InvalidOperationException>(() => capability.Value);
    }
}
