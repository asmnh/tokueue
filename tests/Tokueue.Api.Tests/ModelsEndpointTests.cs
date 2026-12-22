using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using Tokueue.Core;
using Tokueue.Scheduler;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class ModelsEndpointTests
{
    private static RoutingConfiguration WithGroups(params string[] ids) => new(
        new Dictionary<string, RoutingNode>(), new Dictionary<string, RoutingModel>(),
        ids.ToDictionary(id => id, _ => new ModelGroup([], [])),
        new ProbeSettings(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1));

    [Fact]
    public void Input_and_output_have_independent_minima_and_do_not_imply_a_total()
    {
        var routing = WithGroups("alias") with
        {
            Nodes = new[] { "one", "two" }.ToDictionary(id => id, id => new RoutingNode(new Uri($"http://{id}"), 4, null)),
            Models = new Dictionary<string, RoutingModel>
            {
                ["pool"] = new("worker", ["one", "two"], [], null, null, null, null)
            }
        };
        var fleet = new Dictionary<DispatchPair, DispatchObservation>
        {
            [new("one", "pool")] = new(MachineReady: true) { MaxInputTokens = 100, MaxOutputTokens = 80 },
            [new("two", "pool")] = new(MachineReady: true) { MaxInputTokens = 200, MaxOutputTokens = 40 }
        };
        var result = ModelsEndpoint.CreateList(routing, fleet, DateTimeOffset.UtcNow);
        var alias = JsonSerializer.SerializeToElement(result.Should().BeAssignableTo<IValueHttpResult>().Which.Value)
            .GetProperty("data")[0];
        alias.TryGetProperty("context_length", out _).Should().BeFalse();
        alias.GetProperty("max_input_tokens").GetInt32().Should().Be(100);
        alias.GetProperty("max_output_tokens").GetInt32().Should().Be(40);
    }

    [Theory]
    [InlineData(2048, false, false, 2048)]
    [InlineData(16384, false, false, 4096)]
    [InlineData(null, false, false, null)]
    [InlineData(2048, true, false, null)]
    [InlineData(2048, false, true, 4096)]
    public void Alias_limits_require_all_eligible_targets_including_busy_and_unloaded_nodes(
        int? second, bool expired, bool mismatch, int? expected)
    {
        var now = DateTimeOffset.UtcNow;
        var routing = WithGroups("alias") with
        {
            Nodes = new[] { "one", "two" }.ToDictionary(id => id, id => new RoutingNode(new Uri($"http://{id}"), 4, 512)),
            Models = new Dictionary<string, RoutingModel>
            {
                ["fixed"] = new("private", ["one"], [Capability.Vision], null, 4096, 123, null),
                ["pool"] = new("worker", ["one", "two"], [Capability.Vision], null, null, null, null),
                ["large"] = new("large", ["two"], [Capability.Vision], 1024, 8, null, null),
                ["text"] = new("text", ["one"], [], null, 16, null, null)
            },
            Groups = new Dictionary<string, ModelGroup> { ["alias"] = new([], [Capability.Vision]) }
        };
        var fleet = new Dictionary<DispatchPair, DispatchObservation>
        {
            [new("one", "pool")] = new(ContextTokens: 8192, AvailableSlots: 0, MachineReady: true),
            [new("two", "pool")] = new(ContextTokens: second, FixedModelMismatch: mismatch, MachineReady: true,
                ValidUntil: expired ? now : now.AddMinutes(1))
        };
        var result = ModelsEndpoint.CreateList(routing, fleet, now);
        var alias = JsonSerializer.SerializeToElement(result.Should().BeAssignableTo<IValueHttpResult>().Which.Value)
            .GetProperty("data")[0];
        alias.TryGetProperty("context_length", out var context).Should().Be(expected.HasValue);
        if (expected.HasValue) context.GetInt32().Should().Be(expected.Value);
        alias.TryGetProperty("max_input_tokens", out _).Should().BeFalse();
        alias.TryGetProperty("max_output_tokens", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_catalog_projects_only_public_aliases_and_can_be_empty(bool hasGroups)
    {
        var result = ModelsEndpoint.CreateList(hasGroups ? WithGroups("zeta", "Alpha") : WithGroups(),
            new Dictionary<DispatchPair, DispatchObservation>(), DateTimeOffset.UtcNow);
        var json = JsonSerializer.SerializeToElement(result.Should().BeAssignableTo<IValueHttpResult>().Which.Value);
        json.GetProperty("object").GetString().Should().Be("list");
        json.GetProperty("data").EnumerateArray().Select(model => model.GetProperty("id").GetString())
            .Should().Equal(hasGroups ? ["Alpha", "zeta"] : Array.Empty<string>());
    }

    [Fact]
    public async Task Invalid_bearer_headers_are_rejected_without_opening_a_database_context()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = new StringValues(["Bearer first", "Bearer second"]);
        var factory = new Mock<IDbContextFactory<TokueueDbContext>>(MockBehavior.Strict);
        var result = await ModelsEndpoint.ListAsync(context, factory.Object,
            new DispatchObservations(new SynchronousScheduler(Guid.NewGuid())), TimeProvider.System, NullLogger<ModelsEndpoint>.Instance);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        context.Response.Headers.WWWAuthenticate.ToString().Should().Be("Bearer");
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Storage_failure_has_a_generic_error_envelope()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer request-key";
        var factory = new Mock<IDbContextFactory<TokueueDbContext>>();
        factory.Setup(database => database.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The private DB host had a timeout."));
        var result = await ModelsEndpoint.ListAsync(context, factory.Object,
            new DispatchObservations(new SynchronousScheduler(Guid.NewGuid())), TimeProvider.System, NullLogger<ModelsEndpoint>.Instance);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var json = JsonSerializer.SerializeToElement(result.Should().BeAssignableTo<IValueHttpResult>().Which.Value);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("storage_unavailable");
        json.GetRawText().Should().NotContain("request-key").And.NotContain("private DB host");
    }
}
