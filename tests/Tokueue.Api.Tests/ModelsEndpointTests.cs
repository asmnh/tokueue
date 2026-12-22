using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class ModelsEndpointTests
{
    private static RoutingConfiguration WithGroups(params string[] ids) => new(
        new Dictionary<string, RoutingNode>(), new Dictionary<string, RoutingModel>(),
        ids.ToDictionary(id => id, _ => new ModelGroup([], [])),
        new ProbeSettings(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_catalog_projects_only_public_aliases_and_can_be_empty(bool hasGroups)
    {
        var result = ModelsEndpoint.CreateList(hasGroups ? WithGroups("zeta", "Alpha") : WithGroups());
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
        var result = await ModelsEndpoint.ListAsync(context, factory.Object, new(new(Guid.NewGuid())), NullLogger<ModelsEndpoint>.Instance);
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
        var result = await ModelsEndpoint.ListAsync(context, factory.Object, new(new(Guid.NewGuid())), NullLogger<ModelsEndpoint>.Instance);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var json = JsonSerializer.SerializeToElement(result.Should().BeAssignableTo<IValueHttpResult>().Which.Value);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("storage_unavailable");
        json.GetRawText().Should().NotContain("request-key").And.NotContain("private DB host");
    }
}
