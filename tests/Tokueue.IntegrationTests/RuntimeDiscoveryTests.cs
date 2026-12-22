using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tokueue.Api;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class RuntimeDiscoveryTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    private const string Small = "gpt-oss-20b-mxfp4";
    private const string Third = "gpt-oss-120b-mxfp4";
    private const string PathMarker = "private-path";
    private static CancellationTokenSource Deadline()
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        return limit;
    }

    [Fact]
    public async Task Hot_inventory_auth_capacity_dashboard_and_active_removal()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var router = new Router();
        await using var host = Start(await postgres.CreateDatabaseAsync(token), router);
        using var client = Client(host);
        using var admin = host.CreateClient();
        admin.Login();
        var observations = host.Services.GetRequiredService<DispatchObservations>();
        await Until(() => observations.Current.Nodes.Any(n => n.Ready), token);
        Assert.Equal(0, observations.Current.Nodes.Single().Resident);
        Assert.Equal(["default", "qwen3.8-flash-coder"], await List(client, token));
        router.Registered[Small] = 17;
        var automatic = await Find(client, Small, token);
        var models = (await client.GetFromJsonAsync<JsonElement>("/v1/models", token)).GetProperty("data");
        var cold = models.EnumerateArray().Single(item => item.GetProperty("id").GetString() == automatic);
        Assert.Equal(8192, cold.GetProperty("context_length").GetInt32());
        Assert.Empty(router.Resident);
        using var first = await Complete(client, automatic, token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var coder = await Complete(client, "qwen3.8-flash-coder", token);
        Assert.Equal(HttpStatusCode.OK, coder.StatusCode);
        Assert.Equal(["coder", Small], router.Resident.Keys.Order());
        await Until(() => observations.Current.Nodes.Single().Resident == 2, token);
        var live = await admin.GetStringAsync("/api/status/v1/live", token);
        Assert.DoesNotContain(PathMarker, live);
        Assert.DoesNotContain("private-token", live);
        using var doc = JsonDocument.Parse(live);
        var entries = doc.RootElement.GetProperty("inventory")[0].GetProperty("inventory").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Count(m => m.GetProperty("state").GetString() == "resident"));
        Assert.Contains(entries, e => e.GetProperty("origin").GetString() == "automatic" &&
            e.GetProperty("measuredMiB").GetInt32() == 17408);
        Assert.Contains(entries, e => e.GetProperty("reason").GetString() == "unsafe_id");

        router.ExternalBusy = true;
        router.Registered[Third] = 75;
        var third = await Find(client, Third, token);
        using var large = await Complete(client, third, token);
        Assert.Equal(HttpStatusCode.OK, large.StatusCode);
        Assert.Equal(["coder"], router.Unloaded);
        Assert.True(router.Resident.ContainsKey(Small));
        router.ExternalBusy = false;
        router.Hold = Small;
        var active = Complete(client, automatic, token);
        await router.Entered.Task.WaitAsync(token);
        var waiting = Complete(client, automatic, token);
        await using var database = await host.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>().CreateDbContextAsync(token);
        while (!await database.Submissions.AnyAsync(s => s.Status == ExecutionStatus.Queued, token)) await Task.Delay(20, token);
        router.Registered.TryRemove(Small, out _);
        while ((await List(client, token)).Contains(automatic)) await Task.Delay(20, token);
        using var gone = await Complete(client, automatic, token);
        Assert.Equal(HttpStatusCode.BadRequest, gone.StatusCode);
        using var rejected = await waiting;
        Assert.Contains("model_removed", await rejected.Content.ReadAsStringAsync(token));
        router.Release.TrySetResult();
        using var completed = await active;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Empty(router.Errors);
    }

    [Fact]
    public async Task A_replacement_during_validation_cannot_receive_the_original_request()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var router = new Router();
        router.Registered[Small] = 17;
        await using var host = Start(await postgres.CreateDatabaseAsync(token), router);
        using var client = Client(host);
        using var admin = host.CreateClient();
        admin.Login();
        var automatic = await Find(client, Small, token);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var validator = builder.Build();
        validator.MapPost("/check", async (HttpContext http) =>
        {
            Assert.Equal(Small, http.Request.Headers["X-Tokueue-Model"].ToString());
            Assert.False(http.Request.Headers.ContainsKey("Authorization"));
            router.Revision = 'b';
            while ((await List(client, token)).Contains(automatic)) await Task.Delay(20, token);
            return Results.NoContent();
        });
        await validator.StartAsync(token);
        var key = Assert.Single((await admin.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", token))!).GetProperty("id");
        using var configured = await admin.PutAsJsonAsync($"/api/status/v1/keys/{key}", new
        {
            name = "checked", requestValidator = validator.Urls.Single() + "/check"
        }, token);
        configured.EnsureSuccessStatusCode();
        using var response = await Complete(client, automatic, token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("model_unavailable", await response.Content.ReadAsStringAsync(token));
        Assert.Empty(router.Errors);
    }

    [Fact]
    public async Task Removal_during_preparation_releases_the_waiter_without_inference()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var router = new Router { RemoveAtLoad = true };
        router.Registered[Small] = 17;
        await using var host = Start(await postgres.CreateDatabaseAsync(token), router);
        using var client = Client(host);
        var automatic = await Find(client, Small, token);
        using var reply = await Complete(client, automatic, token);
        Assert.Contains("model_removed", await reply.Content.ReadAsStringAsync(token));
        Assert.Empty(router.Resident);
        Assert.Empty(router.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queued_exact_revision_survives_restart_or_is_refused_when_replaced(bool replaced)
    {
        using var limit = Deadline();
        var token = limit.Token;
        var db = await postgres.CreateDatabaseAsync(token);
        var router = new Router { MissingMemory = true };
        router.Registered[Small] = 17;
        string id;
        await using (var first = Start(db, router))
        {
            using var client = Client(first);
            id = await Find(client, Small, token);
            client.DefaultRequestHeaders.Add("X-Async", "true");
            client.DefaultRequestHeaders.Add("X-CallbackUrl", "https://callbacks.example");
            using var accepted = await Complete(client, id, token);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
            Assert.Empty(router.Resident);
        }
        var second = new Router { Revision = replaced ? 'b' : 'a', Partial = true };
        second.Registered[Small] = 17;
        await using var restarted = Start(db, second);
        using var recovered = Client(restarted);
        var factory = restarted.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>();
        await using var database = await factory.CreateDbContextAsync(token);
        await Until(() => restarted.Services.GetRequiredService<DispatchStatus>().Latest != null, token);
        Assert.Equal(ExecutionStatus.Queued, (await database.Submissions.AsNoTracking().SingleAsync(token)).Status);
        second.Partial = false;
        var current = await Find(recovered, Small, token);
        Assert.Equal(replaced, id != current);
        Submission row;
        do
        {
            await Task.Delay(20, token);
            row = await database.Submissions.AsNoTracking().SingleAsync(token);
        } while (row.Status is ExecutionStatus.Queued or ExecutionStatus.Dispatching);
        if (replaced)
        {
            Assert.Contains("model_removed", row.Outcome);
            Assert.Empty(second.Resident);
        }
        else Assert.Equal(ExecutionStatus.Succeeded, row.Status);
        Assert.Empty(second.Errors);
    }

    private static async Task Until(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(20, token);
    }

    private static async Task<string[]> List(HttpClient client, CancellationToken token) =>
        (await client.GetFromJsonAsync<JsonElement>("/v1/models", token)).GetProperty("data")
            .EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();

    private static async Task<string> Find(HttpClient client, string name, CancellationToken token)
    {
        while (true)
        {
            if ((await List(client, token)).SingleOrDefault(id => id.Contains(name)) is { } found) return found;
            await Task.Delay(30, token);
        }
    }

    private static Task<HttpResponseMessage> Complete(HttpClient client, string model, CancellationToken token) =>
        client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model, messages = new[] { new { role = "user", content = "fixture" } }
        }, token);

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "discovery-key");
        return client;
    }

    private static WebApplicationFactory<Program> Start(string database, Router router) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            DashboardIdentity.Configure(builder);
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", database);
            builder.UseSetting("Bootstrap:ApiKey", "discovery-key");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Observation:PollIntervalMs"] = "75",
                ["Routing:Nodes:local:BaseUrl"] = "https://router.example",
                ["BackendAuth:local:BaseUrl"] = "https://router.example",
                ["BackendAuth:local:Token"] = "private-token",
                ["Routing:Nodes:local:MemoryBudgetMiB"] = "96256",
                ["Routing:Nodes:local:MaxSlots"] = "2",
                ["Routing:Nodes:local:DiscoverModels"] = "true",
                ["Routing:Models:local:BackendModel"] = "coder",
                ["Routing:Models:local:EstimatedMemoryMiB"] = "77824",
                ["Routing:Groups:qwen3.8-flash-coder:Models"] = "local",
                ["Callbacks:Destinations:test:Url"] = "https://callbacks.example",
                ["Callbacks:Destinations:test:Addresses"] = "127.0.0.1"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.Remove(services.Single(s => s.ImplementationType == typeof(CallbackDeliveryWorker)));
                foreach (var name in new[] { nameof(IInferenceMachineClient), nameof(IInferenceClient) })
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => router);
            });
        });

    private sealed class Router : HttpMessageHandler
    {
        public ConcurrentDictionary<string,int> Registered { get; } = new() { ["coder"] = 76 };
        public ConcurrentDictionary<string,int> Resident { get; } = new();
        public ConcurrentQueue<string> Unloaded { get; } = new();
        public ConcurrentQueue<string> Errors { get; } = new();
        public volatile bool ExternalBusy;
        public volatile bool Partial;
        public bool MissingMemory;
        public bool RemoveAtLoad;
        public char Revision = 'a';
        public string? Hold;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Authorization?.ToString() != "Bearer private-token") Errors.Enqueue("auth");
            var url = request.RequestUri!;
            static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            var busy = Entered.Task.IsCompleted && !Release.Task.IsCompleted;
            if (url.Query != "" && !url.Query.Contains("autoload=0")) Errors.Enqueue("autoload");
            switch (url.AbsolutePath)
            {
                case "/props":
                    return url.Query == "" ? Reply(new { role = "router", max_instances = 2, models_autoload = false })
                        : Reply(new { is_sleeping = false, total_slots = 1 });
                case "/models":
                    var rows = Registered.Append(new KeyValuePair<string,int>("/" + PathMarker, 1)).Select(m =>
                    {
                        var loaded = Resident.ContainsKey(m.Key);
                        return new
                        {
                            id = m.Key, context_length = 8192,
                            status = new { value = loaded ? "loaded" : "unloaded",
                                args = new[] { "llama-server", "--offline", "/" + PathMarker }, preset = $"[{m.Key}]\noffline = 1\n" },
                            tokueue = new { kind = "chat", local = true, complete = true, revision = new string(Revision, 64),
                                context = 16384, quantization = m.Key == "coder" ? "iq1_m" : "mxfp4",
                                estimated_mib = m.Value * 1024, measured_mib = m.Value * 1024 }
                        };
                    }).ToArray();
                    return Reply(new { data = rows, tokueue = new { count = rows.Length, complete = !Partial, revision_guard = true,
                        sampled_at = DateTimeOffset.UtcNow, available_mib = MissingMemory ? (int?)null : (94 - Resident.Values.Sum()) * 1024 } });
                case "/slots":
                    return Reply(new[] { new { id = 0, is_processing = (busy || ExternalBusy) && url.Query.Contains(Small), n_ctx = 16384 } });
            }
            var model = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("model").GetString()!;
            if (model != "coder" && (!request.Headers.TryGetValues("X-Tokueue-Revision", out var revisions) ||
                revisions.Single() != new string(Revision, 64))) Errors.Enqueue("missing revision");
            switch (url.AbsolutePath)
            {
                case "/models/load":
                    if (RemoveAtLoad)
                    {
                        Registered.TryRemove(model, out _);
                        return Reply(new { success = true });
                    }
                    Resident[model] = Registered[model];
                    if (Resident.Count > 2 || Resident.Values.Sum() > 94) Errors.Enqueue("over budget");
                    return Reply(new { success = true });
                case "/models/unload":
                    if ((busy || ExternalBusy) && model == Small) Errors.Enqueue("busy");
                    Unloaded.Enqueue(model);
                    Resident.TryRemove(model, out _);
                    return Reply(new { success = true });
                case "/v1/chat/completions":
                    if (!Resident.ContainsKey(model) || url.Query != "?autoload=0") Errors.Enqueue("wrong target");
                    if (model == Hold)
                    {
                        Entered.TrySetResult();
                        await Release.Task.WaitAsync(token);
                    }
                    return Reply(new { model, @object = "chat.completion", id = "test", created = 1,
                        choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = "ok" } } } });
                default: throw new InvalidOperationException();
            }
        }
    }
}
