using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class ResidencyDispatchTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    [Fact]
    public async Task Cold_dispatch_commits_before_controls_and_defers_contention_without_inference()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString);
        await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", "residency-test-key");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Routing:Observation:PollIntervalMs"] = "100",
                    ["Routing:Nodes:local:BaseUrl"] = "http://router.example",
                    ["Routing:Nodes:local:MemoryBudgetMiB"] = "10",
                    ["Routing:Models:local:BackendModel"] = "alpha",
                    ["Routing:Models:local:EstimatedMemoryMiB"] = "6",
                    ["Routing:Models:beta:BackendModel"] = "beta",
                    ["Routing:Models:beta:EstimatedMemoryMiB"] = "7",
                    ["Routing:Models:beta:Nodes"] = "local",
                    ["Routing:Groups:second:Models"] = "beta"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IInferenceMachineClient>(backend);
                services.AddSingleton<IInferenceClient>(backend);
            });
        });
        using var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "residency-test-key");

        using var alpha = await Complete(client, "default", token);
        alpha.StatusCode.Should().Be(HttpStatusCode.OK, await alpha.Content.ReadAsStringAsync(token));
        using var beta = await Complete(client, "second", token);
        beta.StatusCode.Should().Be(HttpStatusCode.OK, await beta.Content.ReadAsStringAsync(token));

        backend.Controls.Should().Equal("load:alpha", "infer:alpha", "defer-unload:alpha",
            "unload:alpha", "load:beta", "infer:beta");
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT COUNT(*) FROM "DispatchAttempts" a
            JOIN "Submissions" s ON a."SubmissionId" = s."Id"
            WHERE a."ModelId" = 'beta' AND a."Status" = 'Deferred' AND a."CompletedAt" IS NOT NULL
                AND a."InferenceDuration" IS NULL AND s."Status" = 'Succeeded'
            """, database);
        (await command.ExecuteScalarAsync(token)).Should().Be(1L);
    }

    private static Task<HttpResponseMessage> Complete(HttpClient client, string model, CancellationToken token) =>
        client.PostAsJsonAsync("/v1/chat/completions",
            new { model, messages = new[] { new { role = "user", content = "Hello." } } }, token);

    private sealed class RouterBackend(string connectionString) : IInferenceMachineClient, IInferenceClient
    {
        private readonly ConcurrentDictionary<string, MachineResidency> states = new(StringComparer.Ordinal)
        {
            ["alpha"] = MachineResidency.Registered,
            ["beta"] = MachineResidency.Registered
        };
        private int rejectUnload = 1;

        public ConcurrentQueue<string> Controls { get; } = new();

        public Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken) =>
            Task.FromResult(new MachineObservation(DateTimeOffset.UtcNow, MachineMode.Router, MachineAvailability.Ready, 1,
                states.Select(entry => new MachineModel(entry.Key, [], entry.Value, 1, 0, 1024)).ToArray()));

        public async Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken token)
        {
            await VerifyClaimAsync(model == "alpha" ? "local" : "beta", token);
            Controls.Enqueue($"load:{model}");
            states[model] = MachineResidency.Loaded;
            return MachineOperationResult.Accepted;
        }

        public async Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken token)
        {
            await VerifyClaimAsync("beta", token);
            if (Interlocked.Exchange(ref rejectUnload, 0) != 0)
            {
                Controls.Enqueue($"defer-unload:{model}");
                return MachineOperationResult.Rejected;
            }
            Controls.Enqueue($"unload:{model}");
            states[model] = MachineResidency.Registered;
            return MachineOperationResult.Accepted;
        }

        public Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken token)
        {
            states[request.Model].Should().Be(MachineResidency.Loaded);
            Controls.Enqueue($"infer:{request.Model}");
            return Task.FromResult(new InferenceResponse(200, """
                {"id":"fake-completion","object":"chat.completion","created":42,"model":"resident",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}]}
                """));
        }

        private async Task VerifyClaimAsync(string model, CancellationToken token)
        {
            await using var database = new NpgsqlConnection(connectionString);
            await database.OpenAsync(token);
            await using var command = new NpgsqlCommand("""
                SELECT COUNT(*) FROM "DispatchAttempts" a
                JOIN "Submissions" s ON a."SubmissionId" = s."Id"
                WHERE a."ModelId" = @model AND a."Status" = 'Started' AND s."Status" = 'Dispatching'
                """, database);
            command.Parameters.AddWithValue("model", model);
            (await command.ExecuteScalarAsync(token)).Should().Be(1L);
        }
    }
}
