using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using Tokueue.Api;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class CallbackDeliveryTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>, IAsyncLifetime
{
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string ChatRequestBody = """{"model":"default","messages":[{"role":"user","content":"Hello"}]}""";
    private readonly Mock<IInferenceClient> inference = new(MockBehavior.Strict);
    private string connectionString = null!;

    public async ValueTask InitializeAsync() => connectionString = await postgres.CreateDatabaseAsync(TestCancellation);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_admitted_async_request_delivers_the_persisted_outcome_after_the_caller_disconnects(
        bool inferenceFails, bool restartBeforeDelivery)
    {
        var received = new ConcurrentQueue<ReceivedCallback>();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            received.Enqueue(await ReadCallbackAsync(context));
            context.Response.StatusCode = received.Count == 1 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status204NoContent;
        });
        var destination = Destination(receiver, "/receive");
        var inferenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inferenceReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inference.Setup(client => client.CompleteChatAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (InferenceRequest _, CancellationToken cancellationToken) =>
            {
                inferenceStarted.TrySetResult();
                await inferenceReleased.Task.WaitAsync(Timeout, cancellationToken);
                return inferenceFails
                    ? InferenceResponse.Error(502, "backend_unavailable", "The inference backend is unavailable.")
                    : new InferenceResponse(200, """{"id":"completion","choices":[]}""");
            });
        await using var api = CreateApi(("receiver", destination)).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                if (restartBeforeDelivery)
                {
                    services.Remove(services.Single(service => service.ImplementationType == typeof(CallbackDeliveryWorker)));
                }
            }));
        Guid submissionId;
        using (var client = api.CreateClient())
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "callback-delivery-test-key");
            request.Headers.Add("X-Async", "true");
            request.Headers.Add("X-CallbackUrl", destination);
            request.Content = new StringContent(ChatRequestBody, Encoding.UTF8, "application/json");
            using var accepted = await client.SendAsync(request, TestCancellation);
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            submissionId = (await accepted.Content.ReadFromJsonAsync<JsonElement>(TestCancellation)).GetProperty("submission_id").GetGuid();
        }
        await inferenceStarted.Task.WaitAsync(Timeout, TestCancellation);
        CallbackDelivery waiting;
        await using (var database = OpenDatabase())
        {
            waiting = await database.CallbackDeliveries.SingleAsync(item => item.SubmissionId == submissionId, TestCancellation);
            waiting.Status.Should().Be(DeliveryStatus.WaitingForOutcome);
        }
        inferenceReleased.TrySetResult();
        if (restartBeforeDelivery)
        {
            var pending = await ObserveAsync(waiting.Id, DeliveryStatus.Pending);
            pending.AttemptCount.Should().Be(0);
            await api.DisposeAsync();
            await using var restarted = CreateApi(("receiver", destination));
            using var restartedClient = restarted.CreateClient();
            restarted.Services.GetRequiredService<IInferenceClient>().Should().BeSameAs(inference.Object);
            await ObserveAsync(waiting.Id, DeliveryStatus.Delivered);
        }

        var delivered = await ObserveAsync(waiting.Id, DeliveryStatus.Delivered);
        delivered.AttemptCount.Should().Be(2);
        delivered.LastError.Should().Be("http_429");
        var outcome = await ReadOutcomeAsync(submissionId);
        using var json = JsonDocument.Parse(outcome!);
        json.RootElement.TryGetProperty(inferenceFails ? "error" : "choices", out _).Should().BeTrue();
        received.Should().HaveCount(2).And.OnlyContain(callback => callback.DeliveryId == waiting.Id &&
            callback.SubmissionId == submissionId && callback.Body == outcome && callback.Authorization == "");
        inference.Verify(client => client.CompleteChatAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        inference.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task An_acknowledgment_survives_a_database_outage_in_process_and_is_replayed_after_a_restart(
        bool restart, int expectedAttempts)
    {
        var received = new ConcurrentQueue<ReceivedCallback>();
        using var logs = new DeliveryLogs();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            received.Enqueue(await ReadCallbackAsync(context));
            if (received.Count == 1)
            {
                await postgres.DisableConnectionsAsync(connectionString, context.RequestAborted);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var destination = Destination(receiver, "/receive");
        await using var api = CreateApi(("receiver", destination)).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        var delivery = await SeedOutcomeAsync(destination, """{"id":"completion","choices":[]}""");
        try
        {
            await logs.WriteFailure.Task.WaitAsync(Timeout, TestCancellation);
            if (restart)
            {
                await api.DisposeAsync().AsTask().WaitAsync(Timeout, TestCancellation);
            }
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }

        if (restart)
        {
            (await ReadDeliveryAsync(delivery.Id)).Status.Should().Be(DeliveryStatus.Delivering);
            await using var restarted = CreateApi(("receiver", destination));
            using var restartedClient = restarted.CreateClient();
            await ObserveAsync(delivery.Id, DeliveryStatus.Delivered);
        }
        else
        {
            await ObserveAsync(delivery.Id, DeliveryStatus.Delivered);
        }

        var outcome = await ReadOutcomeAsync(delivery.SubmissionId);
        received.Should().HaveCount(expectedAttempts).And.OnlyContain(callback =>
            callback.DeliveryId == delivery.Id && callback.SubmissionId == delivery.SubmissionId &&
            callback.ContentType == "application/json" && callback.Body == outcome &&
            callback.Authorization == "" && callback.Cookie == "");
        var stored = await ReadDeliveryAsync(delivery.Id);
        stored.AttemptCount.Should().Be(expectedAttempts);
        stored.LastError.Should().Be(restart ? "interrupted" : null);
        stored.CompletedAt.Should().NotBeNull();
        inference.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_lost_HTTP_acknowledgment_replays_the_same_body_and_identifiers()
    {
        var received = new ConcurrentQueue<ReceivedCallback>();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            received.Enqueue(await ReadCallbackAsync(context));
            if (received.Count == 1)
            {
                context.Abort();
                return;
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var destination = Destination(receiver, "/receive");
        await using var api = CreateApi(("receiver", destination));
        using var client = api.CreateClient();
        var delivery = await SeedOutcomeAsync(destination, """{"id":"completion","choices":[]}""");
        var delivered = await ObserveAsync(delivery.Id, DeliveryStatus.Delivered);
        delivered.AttemptCount.Should().Be(2);
        delivered.LastError.Should().Be("transport_failure");
        var first = received.First();
        first.DeliveryId.Should().Be(delivery.Id);
        first.SubmissionId.Should().Be(delivery.SubmissionId);
        first.Body.Should().Be(await ReadOutcomeAsync(delivery.SubmissionId));
        received.Should().Equal(first, first);
        inference.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Callback_failures_reuse_the_stored_error_envelope_and_keep_the_last_failure()
    {
        var received = new ConcurrentDictionary<string, ConcurrentQueue<ReceivedCallback>>();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            var path = context.Request.Path.Value!;
            var requests = received.GetOrAdd(path, _ => new ConcurrentQueue<ReceivedCallback>());
            requests.Enqueue(await ReadCallbackAsync(context));
            context.Response.StatusCode = path switch
            {
                "/eventual" when requests.Count == 1 => StatusCodes.Status503ServiceUnavailable,
                "/exhausted" => StatusCodes.Status503ServiceUnavailable,
                "/redirect" => StatusCodes.Status307TemporaryRedirect,
                _ => StatusCodes.Status204NoContent
            };
            if (path == "/redirect")
            {
                context.Response.Headers.Location = "/redirect-target";
            }
        });
        var eventual = Destination(receiver, "/eventual");
        var exhausted = Destination(receiver, "/exhausted");
        var redirect = Destination(receiver, "/redirect");
        await using var api = CreateApi(("eventual", eventual), ("exhausted", exhausted), ("redirect", redirect));
        using var client = api.CreateClient();
        const string error = """{"error":{"message":"Interrupted","type":"server_error","code":"inference_interrupted"}}""";
        var succeeded = await SeedOutcomeAsync(eventual, error, ExecutionStatus.Failed);
        var limited = await SeedOutcomeAsync(exhausted, error, ExecutionStatus.Failed);
        var permanent = await SeedOutcomeAsync(redirect, error, ExecutionStatus.Failed);

        var delivered = await ObserveAsync(succeeded.Id, DeliveryStatus.Delivered);
        var overBudget = await ObserveAsync(limited.Id, DeliveryStatus.Exhausted);
        var rejected = await ObserveAsync(permanent.Id, DeliveryStatus.Exhausted);
        delivered.AttemptCount.Should().Be(2);
        delivered.LastError.Should().Be("http_503");
        overBudget.AttemptCount.Should().Be(3);
        overBudget.LastError.Should().Be("http_503");
        rejected.AttemptCount.Should().Be(1);
        rejected.LastError.Should().Be("http_307");
        received.Keys.Should().BeEquivalentTo(["/eventual", "/exhausted", "/redirect"]);
        var outcome = await ReadOutcomeAsync(succeeded.SubmissionId);
        received["/eventual"].Should().HaveCount(2).And.OnlyContain(callback =>
            callback.DeliveryId == succeeded.Id && callback.SubmissionId == succeeded.SubmissionId && callback.Body == outcome);
        inference.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_old_destination_revoked_at_startup_is_exhausted_without_network_IO()
    {
        var received = new ConcurrentQueue<ReceivedCallback>();
        await using var receiver = await StartReceiverAsync(async context => received.Enqueue(await ReadCallbackAsync(context)));
        var destination = Destination(receiver, "/old");
        CallbackDelivery delivery;
        await using (var original = CreateApi(("old", destination)))
        {
            using var client = original.CreateClient();
            delivery = await SeedOutcomeAsync(destination, "{}", nextAttemptAt: DateTimeOffset.UtcNow.AddDays(1));
        }
        await using (var database = OpenDatabase())
        {
            database.RoutingOverrides.Add(new RoutingOverride { Key = "Callbacks:Destinations:old:Enabled", Value = "false" });
            await database.CallbackDeliveries.Where(item => item.Id == delivery.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.NextAttemptAt, DateTimeOffset.UtcNow), TestCancellation);
            await database.SaveChangesAsync(TestCancellation);
        }

        await using var restarted = CreateApi(("old", destination));
        using var restartedClient = restarted.CreateClient();
        var exhausted = await ObserveAsync(delivery.Id, DeliveryStatus.Exhausted);
        exhausted.LastError.Should().Be("destination_denied");
        exhausted.AttemptCount.Should().Be(1);
        received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_slow_receiver_and_its_backlog_leave_a_slot_for_an_unrelated_receiver()
    {
        var slowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCalls = 0;
        await using var receiver = await StartReceiverAsync(async context =>
        {
            if (context.Request.Path == "/slow")
            {
                Interlocked.Increment(ref slowCalls);
                slowEntered.TrySetResult();
                await releaseSlow.Task.WaitAsync(context.RequestAborted);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var slow = Destination(receiver, "/slow");
        var healthy = Destination(receiver, "/healthy");
        await using var api = CreateApi(("slow", slow), ("healthy", healthy));
        using var client = api.CreateClient();
        try
        {
            var older = DateTimeOffset.UtcNow.AddMinutes(-2);
            var firstSlow = await SeedOutcomeAsync(slow, "{}", nextAttemptAt: older);
            await slowEntered.Task.WaitAsync(Timeout, TestCancellation);
            var secondSlow = await SeedOutcomeAsync(slow, "{}", nextAttemptAt: older.AddSeconds(1));
            var healthyDelivery = await SeedOutcomeAsync(healthy, "{}");
            await ObserveAsync(healthyDelivery.Id, DeliveryStatus.Delivered);
            (await ReadDeliveryAsync(firstSlow.Id)).Status.Should().Be(DeliveryStatus.Delivering);
            (await ReadDeliveryAsync(secondSlow.Id)).Status.Should().Be(DeliveryStatus.Pending);
            Volatile.Read(ref slowCalls).Should().Be(1);
            releaseSlow.TrySetResult();
            await ObserveAsync(firstSlow.Id, DeliveryStatus.Delivered);
            await ObserveAsync(secondSlow.Id, DeliveryStatus.Delivered);
        }
        finally
        {
            releaseSlow.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task Startup_waits_for_an_unresolved_delivery_write_before_recovering_claims(bool acknowledged, int expectedAttempts)
    {
        var received = new ConcurrentQueue<ReceivedCallback>();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            received.Enqueue(await ReadCallbackAsync(context));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var destination = Destination(receiver, "/receive");
        CallbackDelivery seeded;
        await using (var original = CreateApi(("receiver", destination)))
        {
            using var client = original.CreateClient();
            seeded = await SeedOutcomeAsync(destination, "{}", nextAttemptAt: DateTimeOffset.UtcNow.AddDays(1));
        }

        await using var database = OpenDatabase();
        var delivery = database.CallbackDeliveries.Where(item => item.Id == seeded.Id);
        var now = DateTimeOffset.UtcNow;
        if (acknowledged)
        {
            await delivery.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, DeliveryStatus.Delivering)
                .SetProperty(item => item.AttemptCount, 1)
                .SetProperty(item => item.LastAttemptAt, now)
                .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null), TestCancellation);
        }

        await using var unresolved = await database.Database.BeginTransactionAsync(TestCancellation);
        await delivery.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Status, acknowledged ? DeliveryStatus.Delivered : DeliveryStatus.Delivering)
            .SetProperty(item => item.AttemptCount, 1)
            .SetProperty(item => item.LastAttemptAt, now)
            .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(item => item.CompletedAt, acknowledged ? now : (DateTimeOffset?)null), TestCancellation);
        await using var restarted = CreateApi(("receiver", destination));
        var starting = Task.Run(() => restarted.CreateClient(), TestCancellation);
        try
        {
            await ObserveStartupLockAsync();
            starting.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await unresolved.CommitAsync(TestCancellation);
        }
        using var restartedClient = await starting.WaitAsync(Timeout, TestCancellation);
        var delivered = await ObserveAsync(seeded.Id, DeliveryStatus.Delivered);
        delivered.AttemptCount.Should().Be(expectedAttempts);
        received.Should().HaveCount(acknowledged ? 0 : 1);
    }

    [Fact]
    public async Task The_host_starts_with_configuration_from_before_callback_delivery()
    {
        await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", "callback-delivery-test-key");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var legacy = configuration.Build().AsEnumerable().Where(setting =>
                    !setting.Key.StartsWith("Callbacks:Delivery", StringComparison.OrdinalIgnoreCase)).ToArray();
                configuration.Sources.Clear();
                configuration.AddInMemoryCollection(legacy);
            });
        });
        using var client = api.CreateClient();
        api.Services.GetRequiredService<CallbackDeliveryOptions>().Should().Be(new CallbackDeliveryOptions(
            8, 4, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));
    }

    private async Task ObserveStartupLockAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(Timeout);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND mode = 'ShareRowExclusiveLock'
                AND relation = '"CallbackDeliveries"'::regclass)
            """, connection);
        while (!(bool)(await command.ExecuteScalarAsync(timeout.Token))!)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private WebApplicationFactory<Program> CreateApi(params (string Name, string Destination)[] recipients) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", "callback-delivery-test-key");
            builder.ConfigureServices(services =>
            {
                var nodes = new Mock<IInferenceMachineClient>();
                nodes.Setup(client => client.ObserveAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new MachineObservation(DateTimeOffset.UtcNow, MachineMode.Fixed, MachineAvailability.Ready, 1,
                        [new MachineModel("local", [], MachineResidency.Loaded, TotalSlots: 1, BusySlots: 0, ContextTokens: 2048)]));
                services.AddSingleton(nodes.Object);
                services.AddSingleton(inference.Object);
            });
            var settings = new Dictionary<string, string?>
            {
                ["Callbacks:Delivery:MaxAttempts"] = "3",
                ["Callbacks:Delivery:PollIntervalMs"] = "20",
                ["Callbacks:Delivery:InitialBackoffMs"] = "40",
                ["Callbacks:Delivery:MaxBackoffMs"] = "80",
                ["Callbacks:Delivery:MaxConcurrentReceivers"] = "2"
            };
            foreach (var (name, destination) in recipients)
            {
                settings[$"Callbacks:Destinations:{name}:Url"] = destination;
                settings[$"Callbacks:Destinations:{name}:Addresses"] = IPAddress.Loopback.ToString();
            }
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        });

    private static async Task<WebApplication> StartReceiverAsync(RequestDelegate handle)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/{**path}", handle);
        try
        {
            await app.StartAsync(TestCancellation);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static string Destination(WebApplication receiver, string path) =>
        new UriBuilder(receiver.Urls.Single()) { Path = path }.Uri.AbsoluteUri;

    private static async Task<ReceivedCallback> ReadCallbackAsync(HttpContext context)
    {
        var request = context.Request;
        using var body = new StreamReader(request.Body);
        return new ReceivedCallback(
            Guid.Parse(request.Headers["X-Tokueue-Delivery-Id"].ToString()),
            Guid.Parse(request.Headers["X-Tokueue-Submission-Id"].ToString()),
            request.ContentType?.Split(';')[0], await body.ReadToEndAsync(context.RequestAborted),
            request.Headers.Authorization.ToString(), request.Headers.Cookie.ToString());
    }

    private async Task<CallbackDelivery> SeedOutcomeAsync(string destination, string outcome,
        ExecutionStatus status = ExecutionStatus.Succeeded, DateTimeOffset? nextAttemptAt = null)
    {
        await using var database = OpenDatabase();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var delivery = new CallbackDelivery
        {
            Id = Guid.NewGuid(), SubmissionId = id, Destination = destination,
            Status = DeliveryStatus.Pending, NextAttemptAt = nextAttemptAt ?? now
        };
        database.Submissions.Add(new Submission
        {
            Id = id,
            RequestId = Guid.NewGuid(),
            AcceptingInstanceId = Guid.NewGuid(),
            ApiKeyId = await database.ApiKeys.Select(key => key.Id).SingleAsync(TestCancellation),
            Mode = SubmissionMode.Asynchronous,
            Status = status,
            ModelGroup = "default",
            RequiredCapabilities = [],
            SourceSystem = "test",
            RequestBody = ChatRequestBody,
            InputBytes = Encoding.UTF8.GetByteCount(ChatRequestBody),
            EstimatedPromptTokens = 8,
            AcceptedAt = now,
            CompletedAt = now,
            Outcome = outcome,
            Callback = delivery
        });
        await database.SaveChangesAsync(TestCancellation);
        return delivery;
    }

    private async Task<CallbackDelivery> ObserveAsync(Guid id, DeliveryStatus expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(Timeout);
        while (true)
        {
            var delivery = await ReadDeliveryAsync(id);
            if (delivery.Status == expected)
            {
                return delivery;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private TokueueDbContext OpenDatabase() =>
        new(new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options);

    private async Task<CallbackDelivery> ReadDeliveryAsync(Guid id)
    {
        await using var database = OpenDatabase();
        return await database.CallbackDeliveries.SingleAsync(item => item.Id == id, TestCancellation);
    }

    private async Task<string?> ReadOutcomeAsync(Guid id)
    {
        await using var database = OpenDatabase();
        return await database.Submissions.Where(item => item.Id == id).Select(item => item.Outcome).SingleAsync(TestCancellation);
    }

    private sealed record ReceivedCallback(Guid DeliveryId, Guid SubmissionId, string? ContentType, string Body,
        string Authorization, string Cookie);

    private sealed class DeliveryLogs : ILoggerProvider, ILogger
    {
        public TaskCompletionSource WriteFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Unable to complete callback delivery", StringComparison.Ordinal))
            {
                WriteFailure.TrySetResult();
            }
        }
    }
}
