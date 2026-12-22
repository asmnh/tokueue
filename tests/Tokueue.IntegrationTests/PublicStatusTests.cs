using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Tokueue.IntegrationTests;

public partial class PublicStatusTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    [Fact]
    public async Task Processed_disconnect_has_frozen_timings_and_history_size_follows_host_settings()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        var backend = new FleetBackend();
        await using var api = CreateFleetApi(await postgres.CreateDatabaseAsync(token), backend)
            .WithWebHostBuilder(builder => builder.UseSetting("Status:RequestHistorySize", "1"));
        using var client = api.CreateClient();
        client.Login();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = Submit(client, "first", "default", disconnect.Token);
        await backend.EastStarted.Task.WaitAsync(token);
        await disconnect.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        using var past = await Observe(client, "running?past=true", data =>
            data.GetProperty("requests").EnumerateArray().Any(row => row.GetProperty("phase").GetString() == "abandoned"), token);
        var job = Assert.Single(past.RootElement.GetProperty("requests").EnumerateArray());
        var total = job.GetProperty("totalSeconds").GetDouble();
        Assert.Equal(total, job.GetProperty("queueWaitSeconds").GetDouble() + job.GetProperty("executionSeconds").GetDouble(), tolerance: 0.000002);
        using var history = await Observe(client, "history", data => data.GetProperty("totals").GetProperty("abandoned").GetInt32() == 1, token);
        var drops = history.RootElement.GetProperty("totals").GetProperty("drops");
        Assert.Equal(total, drops.GetProperty("totalSeconds").GetDouble(), tolerance: 0.000002);
        Assert.Equal(job.GetProperty("executionSeconds").GetDouble(), drops.GetProperty("executionSeconds").GetDouble(), tolerance: 0.000002);
        Assert.Equal(0, drops.GetProperty("firstTokenSamples").GetInt32());
        backend.ReleaseInference.TrySetResult();
        using var next = await Submit(client, "second", "default", token);
        next.EnsureSuccessStatusCode();
        using var latest = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/running?past=true", token));
        var success = Assert.Single(latest.RootElement.GetProperty("requests").EnumerateArray());
        Assert.Equal("second", success.GetProperty("source").GetString());
        Assert.Equal(24, success.GetProperty("generatedTokens").GetInt32());
    }

    [Fact]
    public async Task Routes_keep_sources_and_rig_model_destinations_joined_from_queue_through_completion()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        var connection = await postgres.CreateDatabaseAsync(token);
        var backend = new FleetBackend();
        await using var api = CreateFleetApi(connection, backend);
        using var client = api.CreateClient();
        client.Login();
        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(token);
        var east = Submit(client, "alpha", "default", token);
        await backend.EastStarted.Task.WaitAsync(token);
        var west = Submit(client, "beta", "default", token);
        await backend.WestStarted.Task.WaitAsync(token);
        var preparing = Submit(client, "alpha", "cold", token);
        await backend.ColdStarted.Task.WaitAsync(token);
        var waiting = Submit(client, "beta", "default", abandoned.Token);
        try
        {
            using var live = await Observe(client, "live", result => result.GetProperty("queued").GetInt64() == 2, token);
            var fleet = live.RootElement;
            Assert.Equal(1, fleet.GetProperty("preparing").GetInt64());
            Assert.Equal(2, fleet.GetProperty("running").GetInt64());
            var routes = fleet.GetProperty("routes").EnumerateArray().ToArray();
            Assert.Equal(4, routes.Length);
            AssertRoute(routes, "alpha", "local", "local", "running");
            AssertRoute(routes, "beta", "west", "local", "running");
            AssertRoute(routes, "alpha", "cold", "cold", "preparing");
            AssertRoute(routes, "beta", null, null, "queued");

            using var queued = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/running?queued=true", token));
            var jobs = queued.RootElement.GetProperty("requests").EnumerateArray().ToArray();
            Assert.Equal(4, jobs.Length);
            var pending = Assert.Single(jobs, job => job.GetProperty("phase").GetString() == "queued");
            Assert.True(pending.GetProperty("inputBytes").GetInt32() > 0);
            Assert.Equal(JsonValueKind.Null, pending.GetProperty("executionSeconds").ValueKind);
            using var alpha = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/running?source=alpha", token));
            Assert.Equal(2, alpha.RootElement.GetProperty("requests").GetArrayLength());
            using var beta = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/running?source=beta&rig=west&model=local", token));
            var running = Assert.Single(beta.RootElement.GetProperty("requests").EnumerateArray());
            Assert.Equal("west", running.GetProperty("rig").GetString());
            Assert.Equal("local", running.GetProperty("model").GetString());
            Assert.Equal(JsonValueKind.Null, running.GetProperty("generatedTokens").ValueKind);
            Assert.Equal(JsonValueKind.Null, running.GetProperty("outputTokensPerSecond").ValueKind);

            using var queue = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/queue?modelGroup=cold&mode=sync", token));
            var conversation = queue.RootElement.GetProperty("classes").EnumerateArray().Single(row => row.GetProperty("latencyClass").GetString() == "Conversation");
            Assert.Equal(1, conversation.GetProperty("depth").GetInt64());
            Assert.Equal(1, conversation.GetProperty("preparing").GetInt64());
            Assert.Equal("insufficient_timing_data", conversation.GetProperty("forecast").GetProperty("unavailableReason").GetString());

            await abandoned.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
            using var afterAbandon = await Observe(client, "live", result => result.GetProperty("routes").EnumerateArray()
                .All(route => route.GetProperty("phase").GetString() != "queued"), token);
        }
        finally
        {
            backend.ReleaseLoad.TrySetResult();
            backend.ReleaseInference.TrySetResult();
        }
        foreach (var request in new[] { east, west, preparing })
        {
            using var response = await request;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var completed = await Observe(client, "live", result => result.GetProperty("routes").GetArrayLength() == 0, token);
        using var models = await Observe(client, "models", result => result.GetProperty("rows").EnumerateArray().Any(row =>
            row.GetProperty("coldLoad").GetProperty("count").GetInt64() == 1), token);
        var measured = models.RootElement.GetProperty("rows").EnumerateArray().Single(row =>
            row.GetProperty("rig").GetString() == "west" && row.GetProperty("model").GetString() == "local");
        Assert.Equal(1, measured.GetProperty("attempts").GetInt64());
        Assert.Equal(40, measured.GetProperty("decode").GetProperty("medianTokensPerSecond").GetDouble());
        var factory = api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>();
        await using var database = await factory.CreateDbContextAsync(token);
        var history = await database.StatusAdmissions.ToListAsync(token);
        Assert.Equal(4, history.Count);
        Assert.Equal(3, history.Count(item => item.Outcome == ExecutionStatus.Succeeded));
        Assert.Single(history, item => item.Outcome == ExecutionStatus.Abandoned);
        Assert.Equal(3, await database.StatusExecutions.CountAsync(token));
        using var past = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/running?past=true", token));
        var finished = past.RootElement.GetProperty("requests").EnumerateArray().ToArray();
        Assert.Equal(3, finished.Length);
        Assert.All(finished, job => Assert.Equal("succeeded", job.GetProperty("phase").GetString()));
        var retention = api.Services.GetRequiredService<RetentionStore>();
        var cutoff = DateTimeOffset.UtcNow;
        Assert.Equal(4, await retention.PurgeBatchAsync(cutoff, cutoff, 10, token));
        await api.DisposeAsync();
        await using var restarted = CreateFleetApi(connection, new FleetBackend());
        using var restartedClient = restarted.CreateClient();
        restartedClient.Login();
        using var afterRestart = JsonDocument.Parse(await restartedClient.GetStringAsync("/api/status/v1/models?period=allTime", token));
        var persisted = afterRestart.RootElement.GetProperty("rows").EnumerateArray().Single(row =>
            row.GetProperty("rig").GetString() == "west" && row.GetProperty("model").GetString() == "local");
        Assert.Equal(40, persisted.GetProperty("decode").GetProperty("medianTokensPerSecond").GetDouble());
        using var retained = JsonDocument.Parse(await restartedClient.GetStringAsync("/api/status/v1/history?period=allTime", token));
        var totals = retained.RootElement.GetProperty("totals");
        Assert.Equal(4, totals.GetProperty("volume").GetInt64());
        Assert.Equal(3, totals.GetProperty("succeeded").GetInt64());
        Assert.Equal(1, totals.GetProperty("abandoned").GetInt64());
        var drops = totals.GetProperty("drops");
        Assert.True(drops.GetProperty("inputBytes").GetDouble() > 0);
        Assert.Equal(drops.GetProperty("totalSeconds").GetDouble(), drops.GetProperty("queueSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, drops.GetProperty("firstTokenSeconds").ValueKind);
        using var empty = JsonDocument.Parse(await restartedClient.GetStringAsync("/api/status/v1/running?past=true", token));
        Assert.Empty(empty.RootElement.GetProperty("requests").EnumerateArray());
    }

    [Fact]
    public async Task Database_loss_is_visible_separately_from_fleet_availability()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, new FleetBackend());
        using var client = api.CreateClient();
        client.Login();
        using var ready = await Observe(client, "health", status => status.GetProperty("routerReady").GetBoolean() &&
            status.GetProperty("fleet").GetProperty("availability").GetString() == "available", token);

        await postgres.DisableConnectionsAsync(connection, token);
        try
        {
            using var health = await Observe(client, "health", status => !status.GetProperty("databaseAvailable").GetBoolean(), token);
            Assert.False(health.RootElement.GetProperty("routerReady").GetBoolean());
            Assert.Equal("available", health.RootElement.GetProperty("fleet").GetProperty("availability").GetString());
            using var live = await client.GetAsync("/api/status/v1/live", token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, live.StatusCode);
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connection, TestContext.Current.CancellationToken);
        }

        using var recovered = await Observe(client, "health", status => status.GetProperty("routerReady").GetBoolean(), token);
    }

    [Fact]
    public async Task Concurrent_output_uses_union_of_measured_wall_time_and_exposes_incomplete_coverage()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, new FleetBackend());
        using var client = api.CreateClient();
        client.Login();
        var factory = api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>();
        await using var database = await factory.CreateDbContextAsync(token);
        var time = DateTimeOffset.UtcNow.AddMinutes(-1);
        database.StatusExecutions.AddRange(
            Sample(time, 4, 80, 20, 1),
            Sample(time.AddSeconds(2), 4, 120, 40, 2),
            Sample(time.AddSeconds(16), 5, null, null, null));
        await database.SaveChangesAsync(token);

        using var response = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/models", token));
        var item = response.RootElement.GetProperty("rows").EnumerateArray().Single(row =>
            row.GetProperty("rig").GetString() == "west" && row.GetProperty("model").GetString() == "local");
        Assert.Equal(3, item.GetProperty("attempts").GetInt64());
        var decode = item.GetProperty("decode");
        var aggregate = item.GetProperty("aggregate");
        Assert.Equal(30, decode.GetProperty("medianTokensPerSecond").GetDouble());
        Assert.Equal(2d / 3, decode.GetProperty("coverage").GetDouble(), 9);
        Assert.Equal(200, aggregate.GetProperty("outputTokens").GetDouble());
        Assert.Equal(6, aggregate.GetProperty("wallSeconds").GetDouble());
        Assert.Equal(200d / 6, aggregate.GetProperty("tokensPerSecond").GetDouble(), 9);
        Assert.Equal(4, item.GetProperty("execution").GetProperty("p50Seconds").GetDouble());
        Assert.Equal(4.9, item.GetProperty("execution").GetProperty("p95Seconds").GetDouble(), 9);
        Assert.Equal(1.5, item.GetProperty("firstToken").GetProperty("p50Seconds").GetDouble());
        var trend = response.RootElement.GetProperty("trend").EnumerateArray().ToArray();
        Assert.Equal(24, trend.Length);
        Assert.Equal(3, trend.Sum(bucket => bucket.GetProperty("execution").GetProperty("samples").GetInt64()));
        Assert.Contains(trend, bucket => bucket.GetProperty("decode").GetProperty("medianTokensPerSecond").ValueKind == JsonValueKind.Null);

        static StatusExecution Sample(DateTimeOffset start, double seconds, long? tokens, double? decode, double? firstToken) => new()
        {
            Id = Guid.NewGuid(), Rig = "west", Model = "local", ModelGroup = "default", AssignedAt = start,
            DispatchedAt = start, FinishedAt = start.AddSeconds(seconds), ExecutionSeconds = seconds,
            QueueSeconds = 3, OutputTokens = tokens, DecodeTokensPerSecond = decode, FirstTokenSeconds = firstToken
        };
    }

    private static void AssertRoute(JsonElement[] routes, string source, string? rig, string? model, string phase)
    {
        var route = Assert.Single(routes, route => route.GetProperty("source").GetString() == source &&
            route.GetProperty("rig").GetString() == rig && route.GetProperty("model").GetString() == model);
        Assert.Equal(phase, route.GetProperty("phase").GetString());
        Assert.Equal(1, route.GetProperty("count").GetInt64());
    }

    private static async Task<JsonDocument> Observe(HttpClient client, string path, Func<JsonElement, bool> condition, CancellationToken token)
    {
        while (true)
        {
            var document = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/" + path, token));
            if (condition(document.RootElement))
            {
                return document;
            }
            document.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
    }

    private sealed class RetentionFactory(DbContextOptions<TokueueDbContext> options) : IDbContextFactory<TokueueDbContext>
    {
        public TokueueDbContext CreateDbContext() => new(options);
    }

    private const string FleetKey = "status-fleet-test-key";

    private static WebApplicationFactory<Program> CreateFleetApi(string connection, FleetBackend backend) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            DashboardIdentity.Configure(builder);
            builder.UseSetting("ConnectionStrings:Postgres", connection);
            builder.UseSetting("Bootstrap:ApiKey", FleetKey);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:local:BaseUrl"] = "http://local-fleet",
                ["Routing:Nodes:west:BaseUrl"] = "http://west-fleet",
                ["Routing:Nodes:cold:BaseUrl"] = "http://cold-fleet",
                ["Routing:Models:local:Nodes"] = backend.Slots == 1 ? "local,west" : "local",
                ["Routing:Nodes:local:MaxSlots"] = backend.Slots.ToString(),
                ["Routing:Observation:PollIntervalMs"] = "100",
                ["Routing:Models:cold:BackendModel"] = "cold",
                ["Routing:Models:cold:Nodes"] = "cold",
                ["Routing:Groups:cold:Models"] = "cold"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IInferenceMachineClient>();
                services.RemoveAll<IInferenceClient>();
                services.AddSingleton<IInferenceMachineClient>(backend);
                services.AddSingleton<IInferenceClient>(backend);
            });
        });

    private static async Task<HttpResponseMessage> Submit(HttpClient client, string source, string model, CancellationToken token)
    {
        var body = new { model, messages = new[] { new { role = "user", content = "private-status-test-prompt" } }, max_tokens = 13 };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(body) };
        request.Headers.Add("Authorization", "Bearer " + FleetKey);
        request.Headers.Add("X-SourceSystem", source);
        return await client.SendAsync(request, token);
    }

    [Fact]
    public async Task Forecast_uses_fleet_timings_but_observed_wait_is_key_scoped()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var backend = new FleetBackend(2);
        await using var api = CreateFleetApi(await postgres.CreateDatabaseAsync(token), backend);
        using var owner = api.CreateClient();
        using var member = api.CreateClient();
        owner.Login();
        member.Login("member");
        const string root = "/api/status/v1/";
        var created = await owner.PostAsJsonAsync(root + "keys", new { name = "other" }, token);
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id");
        var account = await member.GetFromJsonAsync<JsonElement>(root + "me", token);
        (await owner.PutAsJsonAsync(root + "accounts/" + account.GetProperty("id"),
            new { globalAdmin = false, keyIds = new[] { key } }, token)).EnsureSuccessStatusCode();
        await using var db = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>().CreateDbContextAsync(token);
        var now = DateTimeOffset.UtcNow;
        db.StatusExecutions.Add(new StatusExecution
        {
            Id = Guid.NewGuid(), Rig = "local", Model = "local", ModelGroup = "default",
            AssignedAt = now.AddSeconds(-12), DispatchedAt = now.AddSeconds(-10), FinishedAt = now,
            QueueSeconds = 2, ExecutionSeconds = 10, ApiKeyId = (await db.ApiKeys.SingleAsync(k => k.Name == "Bootstrap", token)).Id,
            Mode = SubmissionMode.Synchronous, LatencyClass = LatencyClass.Conversation
        });
        await db.SaveChangesAsync(token);
        var first = Submit(owner, "first", "default", token);
        var second = Submit(owner, "second", "default", token);
        try
        {
            using var active = await Observe(owner, "live", x => x.GetProperty("running").GetInt32() == 2, token);
            static JsonElement Row(JsonElement x) => x.GetProperty("classes").EnumerateArray()
                .Single(c => c.GetProperty("latencyClass").GetString() == "Conversation");
            const string path = "queue?modelGroup=default";
            using var baseline = await Observe(owner, path, x => Row(x).GetProperty("forecast").GetProperty("seconds").ValueKind == JsonValueKind.Number, token);
            Assert.Equal(1, Row(baseline.RootElement).GetProperty("observedWait").GetProperty("samples").GetInt32());
            var scoped = Row(await member.GetFromJsonAsync<JsonElement>(root + path, token));
            Assert.Equal(0, scoped.GetProperty("observedWait").GetProperty("samples").GetInt32());
            Assert.True(scoped.GetProperty("forecast").GetProperty("seconds").GetDouble() > 0);
        }
        finally
        {
            backend.ReleaseInference.TrySetResult();
            await Task.WhenAll(first, second);
        }
    }

    [Fact]
    public async Task Staggered_requests_fill_both_slots_and_the_dashboard_explains_the_next_waiter()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var backend = new FleetBackend(2);
        await using var api = CreateFleetApi(await postgres.CreateDatabaseAsync(token), backend);
        using var client = api.CreateClient();
        client.Login();
        static JsonElement Local(JsonElement live) => live.GetProperty("rigs").EnumerateArray()
            .Single(rig => rig.GetProperty("rig").GetString() == "local");
        static JsonElement Model(JsonElement live) => Local(live).GetProperty("models")[0];
        static JsonElement Conversation(JsonElement queue) => queue.GetProperty("classes").EnumerateArray()
            .Single(row => row.GetProperty("latencyClass").GetString() == "Conversation");
        var first = Submit(client, "alpha", "default", token);
        try
        {
            using var one = await Observe(client, "live", live =>
                Local(live).GetProperty("slots").GetProperty("busy").ToString() == "1", token);
            var second = Submit(client, "beta", "default", token);
            using var two = await Observe(client, "live", live => live.GetProperty("running").GetInt32() == 2, token);
            Assert.Equal(1, Model(one.RootElement).GetProperty("dispatchableSlots").GetInt32());
            Assert.Equal(0, Model(two.RootElement).GetProperty("dispatchableSlots").GetInt32());
            Assert.Equal("rig_full", Model(two.RootElement).GetProperty("blockedReason").GetString());
            var third = Submit(client, "gamma", "default", token);
            using var queued = await Observe(client, "queue?modelGroup=default&mode=sync", data =>
                Conversation(data).GetProperty("waitReasons").EnumerateArray().Any(reason => reason.GetString() == "rig_full"), token);
            Assert.Equal(1, Conversation(queued.RootElement).GetProperty("depth").GetInt32());
            using var filtered = await Observe(client, "queue?mode=async", _ => true, token);
            Assert.Empty(Conversation(filtered.RootElement).GetProperty("waitReasons").EnumerateArray());
            backend.ReleaseInference.TrySetResult();
            using var secondResult = await second;
            using var thirdResult = await third;
            Assert.True(secondResult.IsSuccessStatusCode && thirdResult.IsSuccessStatusCode);
        }
        finally
        {
            backend.ReleaseInference.TrySetResult();
        }
        using var firstResult = await first;
        Assert.True(firstResult.IsSuccessStatusCode);
    }

    private sealed class FleetBackend(int slots = 1) : IInferenceMachineClient, IInferenceClient
    {
        public int Slots => slots;
        private int busy;
        public TaskCompletionSource EastStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ColdStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInference { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLoad { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<MachineObservation> ObserveAsync(Uri address, CancellationToken token)
        {
            var cold = address.Host == "cold-fleet";
            var loaded = !cold || ReleaseLoad.Task.IsCompleted;
            return Task.FromResult(new MachineObservation(DateTimeOffset.UtcNow, cold ? MachineMode.Router : MachineMode.Fixed,
                MachineAvailability.Ready, 1,
                [new(cold ? "cold" : "local", [], loaded ? MachineResidency.Loaded : MachineResidency.Registered,
                    loaded ? slots : null, loaded ? Volatile.Read(ref busy) : null, 2048, ColdStartAllowed: cold)]));
        }

        public async Task<MachineOperationResult> LoadModelAsync(Uri address, string model, CancellationToken token)
        {
            ColdStarted.TrySetResult();
            await ReleaseLoad.Task.WaitAsync(token);
            return MachineOperationResult.Accepted;
        }

        public Task<MachineOperationResult> UnloadModelAsync(Uri address, string model, CancellationToken token) =>
            Task.FromResult(MachineOperationResult.Unsupported);

        public async Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken token)
        {
            if (request.BaseUrl.Host == "local-fleet") EastStarted.TrySetResult();
            if (request.BaseUrl.Host == "west-fleet") WestStarted.TrySetResult();
            if (slots > 1) Interlocked.Increment(ref busy);
            try { await ReleaseInference.Task.WaitAsync(token); }
            finally { if (slots > 1) Interlocked.Decrement(ref busy); }
            return new InferenceResponse(200, """{"result":"private-status-test-response"}""")
            {
                Usage = new InferenceUsage(8, 24, 32),
                DecodeTokensPerSecond = 40
            };
        }
    }

    [Fact]
    public async Task Status_views_are_read_only_and_history_survives_source_retention_and_restart()
    {
        var cancellation = TestContext.Current.CancellationToken;
        const string key = "public-status-private-key";
        const string rawUserAgent = "private-user-agent/1.0";
        const string privatePrompt = "private-prompt-fixture";
        const string privateCache = "private-cache-fixture";
        const string privateRig = "http://localhost:55443";
        var connectionString = await postgres.CreateDatabaseAsync(cancellation);

        WebApplicationFactory<Program> CreateApi() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            DashboardIdentity.Configure(builder);
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", key);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Routing:Nodes:local:BaseUrl"] = privateRig }));
        });

        await using (var api = CreateApi())
        {
            using var client = api.CreateClient();
            client.Login();
            foreach (var path in new[] { "/status", "/api/status/v1/health", "/api/status/v1/live", "/api/status/v1/running",
                         "/api/status/v1/queue", "/api/status/v1/history", "/api/status/v1/models" })
            {
                using var response = await client.GetAsync(path, cancellation);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var write = await client.PostAsync(path, null, cancellation);
                Assert.False(write.IsSuccessStatusCode);
            }

            var notices = await client.GetStringAsync("/status/THIRD-PARTY-NOTICES.txt", cancellation);
            Assert.Contains("pinia", notices);
            Assert.Contains("@vue/runtime-core", notices);
            Assert.Contains("Permission is hereby granted", notices);
            using var shell = await client.GetAsync("/status", cancellation);
            Assert.Equal("no-cache", shell.Headers.CacheControl?.ToString());
            using var index = await client.GetAsync("/status/index.html", cancellation);
            index.EnsureSuccessStatusCode();
            const string policy = "Content-Security-Policy";
            Assert.Contains("frame-ancestors 'none'", shell.Headers.GetValues(policy).Single());
            Assert.Equal(shell.Headers.GetValues(policy), index.Headers.GetValues(policy));
            var html = await shell.Content.ReadAsStringAsync(cancellation);
            Assert.Contains("id=\"app\"", html);
            var assetUrls = System.Text.RegularExpressions.Regex.Matches(html, """(?:src|href)="(/status/assets/[^"]+)(?=")""")
                .Select(match => match.Groups[1].Value).ToArray();
            Assert.Contains(assetUrls, path => path.EndsWith(".js", StringComparison.Ordinal));
            Assert.Contains(assetUrls, path => path.EndsWith(".css", StringComparison.Ordinal));
            foreach (var assetUrl in assetUrls)
            {
                using var asset = await client.GetAsync(assetUrl, cancellation);
                Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
                Assert.Contains("immutable", asset.Headers.CacheControl!.ToString());
                Assert.NotEqual("text/html", asset.Content.Headers.ContentType?.MediaType);
            }

            var body = new { model = "default", messages = new[] { new { role = "user", content = privatePrompt } }, prompt_cache_key = privateCache };
            using var anonymous = await client.PostAsJsonAsync("/v1/chat/completions", body, cancellation);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(body) };
            request.Headers.Add("Authorization", "Bearer " + key);
            request.Headers.Add("User-Agent", rawUserAgent);
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var pending = client.SendAsync(request, requestCancellation.Token);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    using var live = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/live", cancellation));
                    if (live.RootElement.GetProperty("queued").GetInt64() == 1) break;
                    Assert.True(attempt < 100);
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellation);
                }
                await using var database = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>()
                    .CreateDbContextAsync(cancellation);
                var queued = await database.Submissions.AsNoTracking().SingleAsync(cancellation);
                Assert.Null(queued.RequestBody);
                Assert.Null(queued.Outcome);
                Assert.Null(queued.PromptCacheKey);
                foreach (var endpoint in new[] { "health", "live", "running", "queue", "history", "models" })
                {
                    var json = await client.GetStringAsync("/api/status/v1/" + endpoint, cancellation);
                    foreach (var forbidden in new[] { key, rawUserAgent, privatePrompt, privateCache, privateRig })
                        Assert.DoesNotContain(forbidden, json);
                }
                using var history = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/history", cancellation));
                Assert.Equal(288, history.RootElement.GetProperty("buckets").GetArrayLength());
                Assert.Equal(1, history.RootElement.GetProperty("totals").GetProperty("volume").GetInt64());
            }
            finally
            {
                await requestCancellation.CancelAsync();
                try { using var response = await pending; }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested) { }
            }
        }

        var options = new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options;
        var retention = new RetentionStore(new RetentionFactory(options));
        Assert.Equal(1, await retention.PurgeBatchAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 10, cancellation));

        await using var restarted = CreateApi();
        using var restartedClient = restarted.CreateClient();
        restartedClient.Login();
        using var retained = JsonDocument.Parse(await restartedClient.GetStringAsync("/api/status/v1/history?period=allTime", cancellation));
        var totals = retained.RootElement.GetProperty("totals");
        Assert.Equal(1, totals.GetProperty("volume").GetInt64());
        Assert.Equal(1, totals.GetProperty("abandoned").GetInt64());
    }
}
