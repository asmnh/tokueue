using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class ModelListTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>, IAsyncLifetime
{
    private const string Key = "model-list-test-key";
    private string connectionString = null!;
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => connectionString = await postgres.CreateDatabaseAsync(TestCancellation);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Models_lists_enabled_public_aliases_in_stable_OpenAI_shape_across_restarts()
    {
        await using (var original = Start())
        {
            using var client = original.CreateClient();
            await ExecuteAsync("""
                INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES ('Routing:Groups:default:Enabled', 'false')
                """);
        }

        for (var restart = 0; restart < 2; restart++)
        {
            await using var api = Start();
            using var client = api.CreateClient();
            using var response = await ListAsync(client, $"Bearer {Key}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertRequestId(response);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
            json.EnumerateObject().Select(field => field.Name).Should().BeEquivalentTo(["object", "data"]);
            json.GetProperty("object").GetString().Should().Be("list");
            var models = json.GetProperty("data").EnumerateArray().ToArray();
            models.Select(model => model.GetProperty("id").GetString()).Should().Equal("AlphaVision", "zeta");
            foreach (var model in models)
            {
                model.EnumerateObject().Select(field => field.Name).Should().BeEquivalentTo(["id", "object", "created", "owned_by"]);
                model.GetProperty("object").GetString().Should().Be("model");
                model.GetProperty("created").GetInt64().Should().Be(0);
                model.GetProperty("owned_by").GetString().Should().Be("tokueue");
            }
        }
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var count = new NpgsqlCommand("""SELECT COUNT(*) FROM "Submissions" """, connection);
        (await count.ExecuteScalarAsync(TestCancellation)).Should().Be(0L);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic model-list-test-key")]
    [InlineData("Bearer wrong-key")]
    public async Task Missing_malformed_or_unknown_credentials_are_rejected(string? authorization)
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var response = await ListAsync(client, authorization);
        await AssertUnauthorizedAsync(response);
    }

    [Fact]
    public async Task Revoking_a_key_immediately_removes_model_access()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var before = await ListAsync(client, $"bearer {Key}");
        before.StatusCode.Should().Be(HttpStatusCode.OK);
        await ExecuteAsync("""UPDATE "ApiKeys" SET "RevokedAt" = now() """);
        using var after = await ListAsync(client, $"Bearer {Key}");
        await AssertUnauthorizedAsync(after);
    }

    [Fact]
    public async Task A_database_outage_returns_an_OpenAI_error_without_disclosing_storage_details()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        try
        {
            using var response = await ListAsync(client, $"Bearer {Key}");
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            AssertRequestId(response);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
            var error = json.GetProperty("error");
            error.GetProperty("type").GetString().Should().Be("server_error");
            error.GetProperty("code").GetString().Should().Be("storage_unavailable");
            error.GetProperty("message").GetString().Should().Be("Model listing is temporarily unavailable.");
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }
    }

    private WebApplicationFactory<Program> Start() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseUrls("http://127.0.0.1:0");
        builder.UseSetting("ConnectionStrings:Postgres", connectionString);
        builder.UseSetting("Bootstrap:ApiKey", Key);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Routing:Groups:zeta:Models"] = "local",
            ["Routing:Groups:AlphaVision:CapabilityTags"] = "vision",
            ["Routing:Models:local:BackendModel"] = "private-backend-model",
            ["Routing:Models:local:Capabilities"] = "vision"
        }));
    });

    private static async Task<HttpResponseMessage> ListAsync(HttpClient client, string? authorization)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.Authorization = authorization is null ? null : AuthenticationHeaderValue.Parse(authorization);
        return await client.SendAsync(request, TestCancellation);
    }

    private static async Task AssertUnauthorizedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Select(header => header.Scheme).Should().Equal("Bearer");
        AssertRequestId(response);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        var error = json.GetProperty("error");
        error.GetProperty("type").GetString().Should().Be("authentication_error");
        error.GetProperty("code").GetString().Should().Be("invalid_api_key");
        error.GetProperty("param").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static void AssertRequestId(HttpResponseMessage response) =>
        Guid.TryParse(response.Headers.GetValues("X-Request-Id").Should().ContainSingle().Which, out _).Should().BeTrue();

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestCancellation);
    }
}
