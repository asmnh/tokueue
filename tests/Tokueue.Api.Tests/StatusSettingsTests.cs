using Microsoft.Extensions.Configuration;
using Tokueue.Api.Status;
using Xunit;

namespace Tokueue.Api.Tests;

public class StatusSettingsTests
{
    [Theory]
    [InlineData(null, 50)]
    [InlineData("7", 7)]
    [InlineData("0", 0)]
    public void Request_history_size_can_be_overridden(string? size, int expected)
    {
        var section = new ConfigurationManager().GetSection("Status");
        section["RequestHistorySize"] = size;
        Assert.Equal(expected, StatusSettings.Load(section, null).RequestHistorySize);
    }

    [Fact]
    public void Negative_size_is_rejected()
    {
        var section = new ConfigurationManager().GetSection("Status");
        section["RequestHistorySize"] = "-1";
        Assert.Throws<InvalidOperationException>(() => StatusSettings.Load(section, null));
    }
}
