using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Moq;
using Tokueue.Api;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class HttpTelemetryTests
{
    [Fact]
    public async Task A_fault_before_headers_is_reported_without_the_exception_or_its_text()
    {
        var log = new Mock<ILogger>();
        var context = new DefaultHttpContext();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/v1/models"),
            order: 0, EndpointMetadataCollection.Empty, "models"));
        var failure = new InvalidOperationException("test-only raw exception text");

        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpTelemetry.TrackAsync(context, _ => Task.FromException(failure), Guid.NewGuid(), TimeProvider.System, log.Object));

        observed.Should().BeSameAs(failure);
        var write = log.Invocations.Single(call => call.Method.Name == nameof(ILogger.Log));
        var fields = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(write.Arguments[2]);
        var state = fields.ToDictionary(pair => pair.Key, pair => pair.Value);
        state["Endpoint"].Should().Be("/v1/models");
        state["HttpOutcome"].Should().Be("failed");
        state["HttpStatusCode"].Should().Be(500);
        write.Arguments[3].Should().BeNull();
        state.Values.Should().NotContain(failure.Message);
    }
}
