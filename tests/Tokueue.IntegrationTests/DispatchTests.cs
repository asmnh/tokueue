using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class DispatchTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>, IAsyncLifetime
{
    private const string Key = "dispatch-test-key";
    private const string Body = """
        {"model":"default","messages":[{"role":"user","content":"Hello"}],"max_tokens":12,"temperature":0.2}
        """;
    private const string Completion = """
        {"id":"fake-completion","object":"chat.completion","created":42,"model":"backend-model",
         "choices":[{"index":0,"message":{"role":"assistant","content":"Hello back"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}
        """;
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private string connectionString = null!;

    public async ValueTask InitializeAsync() => connectionString = await postgres.CreateDatabaseAsync(TestCancellation);

    public ValueTask DisposeAsync()
    {
        using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("unloaded", 8192)]
    [InlineData("loaded", 2048)]
    public async Task Model_list_and_dashboard_agree_on_per_request_limits_without_inference(string residency, int expected)
    {
        var machine = new FakeMachine(Router: true, Slots: 4, Residency: residency, Advertised: 262144);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => machine);
        await using var api = Start(backend).WithWebHostBuilder(DashboardIdentity.Configure)
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Routing:Models:local:ContextTokens"] = "8192" })));
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        await Observe(() => Task.FromResult(observations.Snapshot.Values.Any(item => item.MachineReady)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", Key);
        using var list = JsonDocument.Parse(await client.GetStringAsync("/v1/models", TestCancellation));
        var alias = list.RootElement.GetProperty("data")[0];
        alias.GetProperty("context_length").GetInt32().Should().Be(expected);
        alias.GetProperty("max_input_tokens").GetInt32().Should().Be(Math.Min(expected, 4096));
        alias.GetProperty("max_output_tokens").GetInt32().Should().Be(1024);
        client.Login();
        using var live = JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/live", TestCancellation));
        var group = live.RootElement.GetProperty("modelLimits")[0];
        group.GetProperty("contextLength").GetInt32().Should().Be(expected);
        group.GetProperty("maxInputTokens").GetInt32().Should().Be(Math.Min(expected, 4096));
        group.GetProperty("maxOutputTokens").GetInt32().Should().Be(1024);
        live.RootElement.GetProperty("rigs")[0].GetProperty("models")[0].GetProperty("contextLength").GetInt32().Should().Be(expected);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Immediate_completion_preserves_the_OpenAI_payload_and_is_committed_before_the_HTTP_reply()
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        using var logs = new TraceLogs();
        await using var api = Start(backend).WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var response = await Complete(client, cancellationToken: TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestCancellation);
        using var expected = JsonDocument.Parse(Completion);
        using var actual = JsonDocument.Parse(body);
        JsonElement.DeepEquals(expected.RootElement, actual.RootElement).Should().BeTrue();
        var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());

        var call = await backend.NextAsync();
        call.Authorization.Should().BeEmpty();
        call.Query.Should().Be("?autoload=0");
        using var sent = JsonDocument.Parse(call.Body);
        sent.RootElement.GetProperty("model").GetString().Should().Be("backend-model");
        sent.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(12);
        sent.RootElement.GetProperty("temperature").GetDouble().Should().Be(0.2);

        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions"
            WHERE "RequestId" = @id AND "Status" = 'Succeeded' AND "CompletedAt" >= "AcceptedAt"
                AND "NextAttemptAt" IS NULL AND "RequestBody" IS NULL AND "Outcome" IS NULL
            """, requestId)).Should().Be(1);
        var outcome = logs.Require("DispatchOutcome", "RequestId", requestId);
        var ranking = logs.Require("ScanRankingDuration", "RequestId", requestId);
        outcome["DispatchAttemptId"].Should().Be(ranking["DispatchAttemptId"]);
        outcome["SubmissionId"].Should().Be(await Scalar<Guid>("""SELECT "Id" FROM "Submissions" WHERE "RequestId" = @id """, requestId));
        outcome["RouterInstanceId"].Should().Be(await Scalar<Guid>(
            """SELECT "AcceptingInstanceId" FROM "Submissions" WHERE "RequestId" = @id """, requestId));
        outcome["NodeId"].Should().Be("local");
        outcome["ModelId"].Should().Be("local");
        outcome["ResponseStatusCode"].Should().Be(200);
        ((TimeSpan)outcome["InferenceDuration"]!).Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Asynchronous_acceptance_outlives_the_client_and_commits_the_outcome_with_the_pending_callback(bool succeeds)
    {
        const string backendError = """{"error":{"message":"Unsupported grammar","type":"invalid_request_error","code":"grammar_error"}}""";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return succeeds ? (200, Completion) : (422, backendError);
        });
        await using var api = Start(backend);
        var client = api.CreateClient();
        Guid submissionId;
        using (client)
        using (var response = await Complete(client, asynchronous: true, cancellationToken: TestCancellation))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            submissionId = await ReadSubmissionId(response);
        }

        Guid deliveryId;
        try
        {
            var call = await backend.NextAsync();
            call.Aborted.IsCancellationRequested.Should().BeFalse();
            deliveryId = await Scalar<Guid>(
                """
                SELECT c."Id" FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
                WHERE s."Id" = @id AND s."Status" = 'Dispatching' AND c."Status" = 'WaitingForOutcome'
                    AND c."NextAttemptAt" IS NULL AND s."Outcome" IS NULL
                """, submissionId);
        }
        finally
        {
            release.TrySetResult();
        }

        await Observe(async () => await Scalar<long>(
            """
            SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
            WHERE c."Id" = @id AND c."Status" = 'Pending' AND c."NextAttemptAt" = s."CompletedAt"
                AND s."Outcome" = @outcome::jsonb AND s."Status" = CASE WHEN @outcome::jsonb ? 'error' THEN 'Failed' ELSE 'Succeeded' END
                AND s."NextAttemptAt" IS NULL AND c."AttemptCount" = 0
            """, deliveryId, succeeds ? Completion : backendError) == 1);
        backend.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Restart_interrupts_an_uncertain_asynchronous_attempt_and_resumes_only_the_queued_submission()
    {
        var calls = 0;
        await using var backend = await FakeBackend.StartAsync(async call =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                await WaitForCancellation(call.Aborted);
            }
            return (200, Completion);
        });
        using var logs = new TraceLogs();
        Guid interrupted;
        Guid queued;
        Guid queuedRequest;
        Guid interruptedDelivery;
        Guid queuedDelivery;
        await using (var api = Start(backend))
        {
            using var client = api.CreateClient();
            using var active = await Complete(client, "uncertain", asynchronous: true, cancellationToken: TestCancellation);
            interrupted = await ReadSubmissionId(active);
            interruptedDelivery = await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" WHERE "SubmissionId" = @id """, interrupted);
            var call = await backend.NextAsync();

            var queuedBody = Body.Replace("Hello", "survives restart", StringComparison.Ordinal);
            using var accepted = await Complete(client, "queued", asynchronous: true, cancellationToken: TestCancellation, body: queuedBody);
            queued = await ReadSubmissionId(accepted);
            queuedRequest = Guid.Parse(accepted.Headers.GetValues("X-Request-Id").Single());
            queuedDelivery = await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" WHERE "SubmissionId" = @id """, queued);
            backend.CallCount.Should().Be(1);
            await api.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            await WaitForCancellation(call.Aborted);
        }

        await using (var restarted = Start(backend).WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs))))
        {
            using var client = restarted.CreateClient();
            var call = await backend.NextAsync();
            call.Body.Should().Contain("survives restart");
            await Observe(async () => await Scalar<long>("""
                SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
                WHERE c."Id" = @id AND c."Status" = 'Pending' AND s."Status" = 'Succeeded'
                """, queuedDelivery) == 1);
            await Observe(() => Task.FromResult(logs.Has("DispatchOutcome", "RequestId", queuedRequest)));
            var outcome = logs.Require("DispatchOutcome", "RequestId", queuedRequest);
            outcome["SubmissionId"].Should().Be(queued);
            outcome["RouterInstanceId"].Should().NotBe(outcome["AcceptingRouterInstanceId"]);
            (await Scalar<long>("""
                SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
                WHERE c."Id" = @id AND c."Status" = 'Pending' AND c."NextAttemptAt" = s."CompletedAt"
                    AND s."Status" = 'Failed' AND s."Outcome"->'error'->>'code' = 'execution_interrupted'
                """, interruptedDelivery)).Should().Be(1);
        }

        await using var afterCompletion = Start(backend);
        using var lastClient = afterCompletion.CreateClient();
        (await Scalar<long>("""
            SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
            WHERE c."Id" = @id AND c."Status" = 'Pending' AND s."Status" = 'Succeeded' AND s."Outcome" = @outcome::jsonb
            """, queuedDelivery, Completion)).Should().Be(1);
        backend.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task Opted_in_uncertain_retries_are_capped_by_the_persisted_submission_count()
    {
        await using var backend = await FakeBackend.StartAsync(async call =>
        {
            await WaitForCancellation(call.Aborted);
            return (200, Completion);
        });
        Guid submissionId;
        Guid deliveryId;
        await using (var original = Start(backend))
        {
            using var client = original.CreateClient();
            using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
            submissionId = await ReadSubmissionId(accepted);
            deliveryId = await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" WHERE "SubmissionId" = @id """, submissionId);
            var call = await backend.NextAsync();
            await original.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            await WaitForCancellation(call.Aborted);
        }

        await Scalar<string>("""
            INSERT INTO "RoutingOverrides" ("Key", "Value")
            VALUES ('Routing:AsyncExecution:MaxInterruptedRetries', '1') RETURNING "Key"
            """);
        await using (var retry = Start(backend))
        {
            using var client = retry.CreateClient();
            var call = await backend.NextAsync();
            (await Scalar<long>("""
                SELECT COUNT(*) FROM "Submissions"
                WHERE "Id" = @id AND "Status" = 'Dispatching' AND "InterruptedRetries" = 1 AND "Outcome" IS NULL
                """, submissionId)).Should().Be(1);
            (await Scalar<long>("""
                SELECT COUNT(*) FROM "CallbackDeliveries"
                WHERE "Id" = @id AND "Status" = 'WaitingForOutcome' AND "NextAttemptAt" IS NULL
                """, deliveryId)).Should().Be(1);
            await retry.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            await WaitForCancellation(call.Aborted);
        }

        await using var exhausted = Start(backend);
        using var connected = exhausted.CreateClient();
        (await Scalar<long>("""
            SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
            WHERE c."Id" = @id AND c."Status" = 'Pending' AND c."NextAttemptAt" = s."CompletedAt"
                AND s."Status" = 'Failed' AND s."Outcome"->'error'->>'code' = 'execution_interrupted' AND s."InterruptedRetries" = 1
            """, deliveryId)).Should().Be(1);
        backend.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Asynchronous_outcome_storage_failure_preserves_a_committed_result_or_queues_an_error(bool loseAcknowledgment)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgement = new LoseDispatchCommitAcknowledgment(ExecutionStatus.Succeeded);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        using var logs = new TraceLogs();
        await using var api = Start(backend, loseAcknowledgment ? acknowledgement : null).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var response = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
        var submission = await ReadSubmissionId(response);
        var delivery = await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" WHERE "SubmissionId" = @id """, submission);
        await backend.NextAsync();
        var attempt = logs.Require("ScanRankingDuration", "SubmissionId", submission)["DispatchAttemptId"];
        var operation = loseAcknowledgment ? "complete" : "confirm";

        if (!loseAcknowledgment)
        {
            await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        }
        try
        {
            release.TrySetResult();
            await Observe(() => Task.FromResult(logs.Entries.Any(entry =>
                Equals(entry.GetValueOrDefault("StorageOperation"), operation) && Equals(entry.GetValueOrDefault("DispatchAttemptId"), attempt))));
        }
        finally
        {
            if (!loseAcknowledgment)
            {
                await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
            }
        }

        await Observe(async () => await Scalar<long>("""
            SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
            WHERE c."Id" = @id AND c."Status" = 'Pending' AND c."AttemptCount" = 0 AND c."NextAttemptAt" = s."CompletedAt"
                AND ((s."Status" = 'Succeeded' AND s."Outcome" = @outcome::jsonb)
                    OR (@outcome = 'null' AND s."Status" = 'Failed' AND s."Outcome"->'error'->>'code' = 'storage_unavailable'))
            """, delivery, loseAcknowledgment ? Completion : "null") == 1);
        logs.Entries.Where(entry => Equals(entry.GetValueOrDefault("SubmissionId"), submission) &&
            entry.ContainsKey("ScanRankingDuration")).Should().ContainSingle();
        backend.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Synchronous_and_asynchronous_requests_rank_together_and_share_the_last_slot()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        await using var api = Start(backend);
        using var client = api.CreateClient();
        var first = Complete(client, "active", cancellationToken: TestCancellation);
        await backend.NextAsync();
        Guid batch;
        var foregroundBody = Body.Replace("Hello", "foreground", StringComparison.Ordinal);
        Task<HttpResponseMessage> immediate;
        try
        {
            using var accepted = await Complete(client, "batch", asynchronous: true, expectedLatency: "batch",
                cancellationToken: TestCancellation);
            batch = await ReadSubmissionId(accepted);
            immediate = Complete(client, "foreground", expectedLatency: "immediate",
                cancellationToken: TestCancellation, body: foregroundBody);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, 2);
            backend.CallCount.Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
        }

        (await backend.NextAsync()).Body.Should().Contain("foreground");
        using var firstResponse = await first;
        using var immediateResponse = await immediate;
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        immediateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        await Observe(async () => await Scalar<long>("""
            SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "SubmissionId" = @id AND "Status" = 'Pending'
            """, batch) == 1);
        backend.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task Legacy_payloads_are_measured_individually_and_bad_rows_do_not_block_later_work()
    {
        var state = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref state));
        await using (var offline = Start(backend))
        {
            using var client = offline.CreateClient();
            foreach (var source in new[] { "corrupt", "unsupported", "valid" })
            {
                using var accepted = await Complete(client, source, asynchronous: true, cancellationToken: TestCancellation);
                accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            }
        }

        (await Scalar<long>("""
            WITH legacy AS (
                UPDATE "Submissions" SET "InputBytes" = NULL, "EstimatedPromptTokens" = NULL, "RequestedCompletionTokens" = NULL,
                    "RequestBody" = CASE "SourceSystem" WHEN 'corrupt' THEN '{'
                        WHEN 'unsupported' THEN '{"model":"default","messages":[{"role":"user","content":"legacy"}],"grammar":"unsafe"}'
                        ELSE "RequestBody" END
                RETURNING "Id")
            SELECT COUNT(*) FROM legacy
            """)).Should().Be(3);

        Volatile.Write(ref state, new FakeMachine());
        var queries = new SubmissionReadQueries();
        await using var restarted = Start(backend, queries);
        using var restartedClient = restarted.CreateClient();
        await Observe("""SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "Status" = 'Pending' """, 3);
        (await Scalar<long>("""
            SELECT COUNT(*) FROM "Submissions" WHERE
                ("SourceSystem" = 'valid' AND "Status" = 'Succeeded' AND "InputBytes" > 0 AND "EstimatedPromptTokens" > 0
                    AND "RequestedCompletionTokens" = 12)
             OR ("SourceSystem" = 'unsupported' AND "Status" = 'Failed' AND "Outcome"->'error'->>'code' = 'unsupported_option')
             OR ("SourceSystem" = 'corrupt' AND "Status" = 'Failed' AND "Outcome"->'error'->>'code' = 'invalid_json')
            """)).Should().Be(3);
        backend.CallCount.Should().Be(1);
        queries.Commands.Where(sql => sql.Contains("RequestBody", StringComparison.Ordinal))
            .Should().HaveCount(4).And.OnlyContain(sql => sql.Contains("s.\"Id\" =", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_legacy_row_repaired_before_the_payload_read_dispatches_from_the_next_snapshot()
    {
        var state = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref state));
        Guid id;
        await using (var offline = Start(backend))
        {
            using var client = offline.CreateClient();
            using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
            id = await ReadSubmissionId(accepted);
        }

        await Scalar<Guid>("""
            UPDATE "Submissions" SET "InputBytes" = NULL, "EstimatedPromptTokens" = NULL, "RequestedCompletionTokens" = NULL
            WHERE "Id" = @id RETURNING "Id"
            """, id);
        var paused = new PauseSelectedRead();
        Volatile.Write(ref state, new FakeMachine());
        await using var restarted = Start(backend, paused);
        using var connected = restarted.CreateClient();
        try
        {
            await paused.Started.Task.WaitAsync(Deadline, TestCancellation);
            await Scalar<Guid>("""
                UPDATE "Submissions" SET "InputBytes" = 512, "EstimatedPromptTokens" = 17, "RequestedCompletionTokens" = 12
                WHERE "Id" = @id RETURNING "Id"
                """, id);
        }
        finally
        {
            paused.Resume.TrySetResult();
        }

        await Observe(async () => await Scalar<long>("""
            SELECT COUNT(*) FROM "Submissions" WHERE "Id" = @id AND "Status" = 'Succeeded' AND "InputBytes" = 512
            """, id) == 1);
        backend.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Removing_a_model_group_after_acceptance_queues_the_refusal_for_delivery_without_inference()
    {
        var state = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref state));
        Guid id;
        await using (var offline = Start(backend))
        {
            using var client = offline.CreateClient();
            using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
            id = await ReadSubmissionId(accepted);
        }

        await Scalar<string>("""
            INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES ('Routing:Groups:default:Enabled', 'false') RETURNING "Key"
            """);
        Volatile.Write(ref state, new FakeMachine());
        await using var restarted = Start(backend);
        using var restartedClient = restarted.CreateClient();
        await Observe(async () => await Scalar<long>("""
            SELECT COUNT(*) FROM "CallbackDeliveries" c JOIN "Submissions" s ON c."SubmissionId" = s."Id"
            WHERE s."Id" = @id AND s."Status" = 'Failed' AND s."Outcome"->'error'->>'code' = 'model_not_eligible'
                AND c."Status" = 'Pending' AND c."NextAttemptAt" = s."CompletedAt"
            """, id) == 1);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task A_backlog_of_incompatible_async_jobs_cannot_fill_the_database_pool_or_block_eligible_work()
    {
        var state = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref state));
        await using (var offline = Start(backend))
        {
            using var client = offline.CreateClient();
            for (var index = 0; index < 6; index++)
            {
                using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
                accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            }
        }

        await Scalar<long>("""
            WITH configs AS (
                INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES
                    ('Routing:Groups:default:Enabled', 'false'), ('Routing:Groups:available:Models', 'local')
                RETURNING "Key")
            SELECT COUNT(*) FROM configs
            """);
        var stopRefusals = new PauseRefusals();
        Volatile.Write(ref state, new FakeMachine());
        await using var restarted = Start(backend, stopRefusals);
        using var connected = restarted.CreateClient();
        try
        {
            await stopRefusals.Started.Task.WaitAsync(Deadline, TestCancellation);
            var available = Body.Replace("\"default\"", "\"available\"", StringComparison.Ordinal);
            using var accepted = await Complete(connected, "eligible", asynchronous: true, body: available,
                cancellationToken: TestCancellation);
            var id = await ReadSubmissionId(accepted);
            await backend.NextAsync();
            await Observe(async () => await Scalar<long>("""
                SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "SubmissionId" = @id AND "Status" = 'Pending'
                """, id) == 1);
            stopRefusals.Count.Should().Be(1);
        }
        finally
        {
            stopRefusals.Resume.TrySetResult();
        }
        await Observe("""SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "Status" = 'Pending' """, 7);
        backend.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Backend_error_reaches_the_client_without_persisting_its_body_or_holding_the_slot()
    {
        const string backendError = """{"error":{"message":"Unsupported grammar","type":"invalid_request_error","code":"grammar_error","param":"response_format"}}""";
        var requests = 0;
        await using var backend = await FakeBackend.StartAsync(_ =>
            Task.FromResult(Interlocked.Increment(ref requests) == 1 ? (422, backendError) : (200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        using var failed = await Complete(client, cancellationToken: TestCancellation);
        failed.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await failed.Content.ReadAsStringAsync(TestCancellation)).Should().Be(backendError);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions"
            WHERE "Status" = 'Failed' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL AND "RequestBody" IS NULL
            """)).Should().Be(1);
        using var recovered = await Complete(client, cancellationToken: TestCancellation);
        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task Async_result_outside_JSONB_numeric_range_delivers_a_gateway_error()
    {
        var oversizedNumber = Completion[..^1] + ",\"extra_stats\":{\"ratio\":1e200000}}";
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, oversizedNumber)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
        accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = await ReadSubmissionId(accepted);
        await Observe(async () => await Scalar<long>(
            """
            SELECT count(*) FROM "Submissions" s JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
            WHERE s."Id" = @id AND s."Status" = 'Failed' AND d."Status" = 'Pending'
                AND s."Outcome"->'error'->>'code' = 'invalid_backend_response'
            """, id) == 1);
        backend.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Synchronous_responses_accept_valid_JSON_beyond_PostgreSQL_numeric_range()
    {
        var requests = 0;
        var oversizedNumber = Completion[..^1] + ",\"extra_stats\":{\"ratio\":1e200000}}";
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult(
            Interlocked.Increment(ref requests) == 1 ? (200, oversizedNumber) : (200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();

        using var large = await Complete(client, cancellationToken: TestCancellation);
        large.StatusCode.Should().Be(HttpStatusCode.OK);
        (await large.Content.ReadAsStringAsync(TestCancellation)).Should().Be(oversizedNumber);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions"
            WHERE "Status" = 'Succeeded' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
            """)).Should().Be(1);

        using var valid = await Complete(client, cancellationToken: TestCancellation);
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"grammar":"unsafe backend option"}""", "unsupported_option")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"file:///tmp/image.png"}}]}]}""", "unsupported_option")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://images.example/file"}}]}]}""", "unsupported_option")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}]}]}""", "model_not_eligible")]
    public async Task Unsafe_options_and_ineligible_requests_never_create_synchronous_work(string body, string code)
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();

        using var rejected = await Complete(client, cancellationToken: TestCancellation, body: body);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadErrorCode(rejected)).Should().Be(code);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Unsupported_options_are_rejected_before_asynchronous_acceptance()
    {
        const string unsupported = """{"model":"default","messages":[{"role":"user","content":"Hello"}],"grammar":"unsafe backend option"}""";
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        using var rejected = await Complete(client, asynchronous: true, cancellationToken: TestCancellation, body: unsupported);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadErrorCode(rejected)).Should().Be("unsupported_option");
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
    }

    [Fact]
    public async Task Queued_disconnect_during_an_outage_never_dispatches_after_the_slot_and_database_recover()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        using var logs = new DispatchLogs();
        await using var api = Start(backend).WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        var first = Complete(client, "first", cancellationToken: TestCancellation);
        await backend.NextAsync();
        try
        {
            var cancelled = Complete(client, "cancelled", cancellationToken: disconnect.Token);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'cancelled' AND "Status" = 'Queued' """, 1);
            var second = Complete(client, "second", body: Body.Replace("Hello", "queued second", StringComparison.Ordinal),
                cancellationToken: TestCancellation);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'second' AND "Status" = 'Queued' """, 1);
            var third = Complete(client, "third", body: Body.Replace("Hello", "queued third", StringComparison.Ordinal),
                cancellationToken: TestCancellation);
            using var durable = await Complete(client, "async", asynchronous: true, cancellationToken: TestCancellation);
            durable.StatusCode.Should().Be(HttpStatusCode.Created);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 3);
            backend.CallCount.Should().Be(1);
            await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
            try
            {
                await disconnect.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
                await Observe(() => Task.FromResult(logs.Messages.Any(message => message.Contains("Unable to abandon"))));
                release.TrySetResult();
                await Observe(() => Task.FromResult(logs.Messages.Any(message => message.Contains("Dispatch storage failed for confirm"))));
                backend.CallCount.Should().Be(1);
            }
            finally
            {
                await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
            }

            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'cancelled' AND "Status" = 'Abandoned' """, 1);
            using var firstResponse = await first;
            using var secondResponse = await second;
            using var thirdResponse = await third;
            firstResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadErrorCode(firstResponse)).Should().Be("storage_unavailable");
            secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            thirdResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            await Observe("""
                SELECT COUNT(*) FROM "Submissions" s JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
                WHERE s."SourceSystem" = 'async' AND s."Status" = 'Succeeded' AND d."Status" = 'Pending'
                """, 1);
            backend.CallCount.Should().Be(4);
            var calls = new List<string>();
            for (var index = 0; index < 3; index++)
            {
                calls.Add((await backend.NextAsync()).Body);
            }
            calls.Where(body => body.Contains("queued ", StringComparison.Ordinal)).Should().HaveCount(2).And.SatisfyRespectively(
                secondBody => secondBody.Should().Contain("queued second"), thirdBody => thirdBody.Should().Contain("queued third"));
            (await Scalar<bool>("""SELECT "Outcome" IS NULL FROM "Submissions" WHERE "SourceSystem" = 'cancelled' """))
                .Should().BeTrue();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task An_offline_machine_leaves_the_submission_queued_until_a_ready_probe_wakes_dispatch()
    {
        var machine = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref machine));
        await using var api = Start(backend);
        var pair = new DispatchPair("local", "local");
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        var pending = Complete(client, "offline-wait", cancellationToken: TestCancellation);

        await Observe(() => Task.FromResult(backend.ProbeCount > 0));
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'offline-wait' AND "Status" = 'Queued' """, 1);
        pending.IsCompleted.Should().BeFalse();
        backend.CallCount.Should().Be(0);

        Volatile.Write(ref machine, new FakeMachine(Busy: 1));
        await Observe(() => Task.FromResult(observations.Snapshot.GetValueOrDefault(pair) is { CanDispatch: true, AvailableSlots: 0 }));
        pending.IsCompleted.Should().BeFalse();
        backend.CallCount.Should().Be(0);

        Volatile.Write(ref machine, new FakeMachine());
        using var response = await pending;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.CallCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fresh_fixed_model_or_context_incompatibility_refuses_without_an_inference_attempt(bool wrongModel)
    {
        var machine = new FakeMachine(Online: false);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref machine));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        var pending = Complete(client, "before-incompatibility", cancellationToken: TestCancellation);
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, 1);

        Volatile.Write(ref machine, wrongModel ? new FakeMachine(ModelAlias: "other-model") : new FakeMachine(Context: 8));
        using var rejected = await pending;
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var outcome = await rejected.Content.ReadAsStringAsync(TestCancellation);
        using var json = JsonDocument.Parse(outcome);
        var error = json.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(wrongModel ? "model_not_eligible" : "context_length_exceeded");
        error.GetProperty("type").GetString().Should().Be("invalid_request_error");
        error.GetProperty("param").GetString().Should().Be("model");

        using var rejectedAtAdmission = await Complete(client, "after-incompatibility", cancellationToken: TestCancellation);
        rejectedAtAdmission.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var admission = JsonDocument.Parse(await rejectedAtAdmission.Content.ReadAsStringAsync(TestCancellation));
        JsonElement.DeepEquals(json.RootElement, admission.RootElement).Should().BeTrue();
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Failed' AND "Outcome" IS NULL """)).Should().Be(1);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(1);
        backend.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("Routing:Models:local:MaxInputBytes", "2")]
    [InlineData("Routing:Models:local:ContextTokens", "12")]
    [InlineData("Routing:Models:local:EstimatedMemoryMiB", "513")]
    public async Task Hard_static_limits_reject_without_creating_work(string option, string value)
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:local:MemoryBudgetMiB"] = "512",
                [option] = value
            })));
        using var client = api.CreateClient();
        using var rejected = await Complete(client, cancellationToken: TestCancellation);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadErrorCode(rejected)).Should().Be(option.EndsWith("ContextTokens", StringComparison.Ordinal)
            ? "context_length_exceeded" : "model_not_eligible");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Router_models_that_are_still_downloading_wait_and_dispatch_with_autoload_disabled()
    {
        var machine = new FakeMachine(Router: true, Residency: "downloading");
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref machine));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        var pending = Complete(client, "router-wait", cancellationToken: TestCancellation);

        await Observe(() => Task.FromResult(backend.ProbeCount > 0));
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'router-wait' AND "Status" = 'Queued' """, 1);
        pending.IsCompleted.Should().BeFalse();
        backend.CallCount.Should().Be(0);

        Volatile.Write(ref machine, new FakeMachine(Router: true));
        using var response = await pending;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await backend.NextAsync()).Query.Should().Be("?autoload=0");
    }

    [Fact]
    public async Task A_selected_target_that_loses_availability_before_inference_is_deferred_to_an_alternate()
    {
        var primaryState = new FakeMachine();
        var alternateState = new FakeMachine(Online: false);
        var paused = new PauseSelectedRead();
        using var logs = new TraceLogs();
        await using var primary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref primaryState));
        await using var secondary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)), () => Volatile.Read(ref alternateState));
        await using var api = Start(primary, paused).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:secondary:BaseUrl"] = secondary.Address,
                ["Routing:Models:local:Nodes"] = "local,secondary",
                ["Routing:Observation:PollIntervalMs"] = "100"
            }));
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        var pending = Complete(client, "rerouted", cancellationToken: TestCancellation);
        try
        {
            await paused.Started.Task.WaitAsync(Deadline, TestCancellation);
            Volatile.Write(ref primaryState, new FakeMachine(Online: false));
            Volatile.Write(ref alternateState, new FakeMachine());
            await Observe(() => Task.FromResult(
                observations.Snapshot[new DispatchPair("local", "local")].CanDispatch == false &&
                observations.Snapshot[new DispatchPair("secondary", "local")].CanDispatch == true));
        }
        finally
        {
            paused.Resume.TrySetResult();
        }

        using var result = await pending;
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.CallCount.Should().Be(0);
        secondary.CallCount.Should().Be(1);
        var requestId = Guid.Parse(result.Headers.GetValues("X-Request-Id").Single());
        var deferred = logs.Require("NextAttemptAt", "RequestId", requestId);
        deferred["NodeId"].Should().Be("local");
        deferred.Should().NotContainKey("InferenceDuration");
        var dispatched = logs.Require("DispatchOutcome", "RequestId", requestId);
        dispatched["NodeId"].Should().Be("secondary");
        dispatched["DispatchAttemptId"].Should().NotBe(deferred["DispatchAttemptId"]);
    }

    [Fact]
    public async Task Independent_nodes_run_concurrently_with_one_inference_per_waiter()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(int, string)> Hold(BackendCall _)
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        }

        await using var primary = await FakeBackend.StartAsync(Hold);
        await using var secondary = await FakeBackend.StartAsync(Hold);
        await using var api = Start(primary).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:secondary:BaseUrl"] = secondary.Address,
                ["Routing:Models:local:Nodes"] = "local,secondary",
                ["Routing:Observation:PollIntervalMs"] = "100"
            })));
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        await Observe(() => Task.FromResult(
            observations.Snapshot[new DispatchPair("local", "local")].CanDispatch == true &&
            observations.Snapshot[new DispatchPair("secondary", "local")].CanDispatch == true));
        var first = Complete(client, "concurrent-first", cancellationToken: TestCancellation);
        var second = Complete(client, "concurrent-second", cancellationToken: TestCancellation);
        try
        {
            await Task.WhenAll(primary.NextAsync(), secondary.NextAsync()).WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            for (var index = 0; index < 5; index++)
            {
                api.Services.GetRequiredService<SynchronousScheduler>().Wake();
            }
            await using var database = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>()
                .CreateDbContextAsync(TestCancellation);
            var snapshot = await DispatchStore.ReadOutstandingAsync(database, TestCancellation);
            snapshot.Select(row => (row.Mode, row.Status)).Should().BeEquivalentTo(
                [(SubmissionMode.Synchronous, ExecutionStatus.Dispatching),
                    (SubmissionMode.Synchronous, ExecutionStatus.Dispatching)]);
            first.IsCompleted.Should().BeFalse();
            second.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        using var firstResult = await first;
        using var secondResult = await second;
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Succeeded' """)).Should().Be(2);
        primary.CallCount.Should().Be(1);
        secondary.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Repeated_scans_reserve_a_still_queued_submission_once_and_dispatch_other_work()
    {
        var claim = new PauseDispatchCommit(ExecutionStatus.Dispatching);
        await using var primary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var secondary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(primary, claim).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:secondary:BaseUrl"] = secondary.Address,
                ["Routing:Models:local:Nodes"] = "local,secondary",
                ["Routing:Observation:PollIntervalMs"] = "100"
            })));
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        await Observe(() => Task.FromResult(
            observations.Snapshot.GetValueOrDefault(new DispatchPair("local", "local"))?.CanDispatch == true &&
            observations.Snapshot.GetValueOrDefault(new DispatchPair("secondary", "local"))?.CanDispatch == true));
        var first = Complete(client, "uncommitted-claim", cancellationToken: TestCancellation);

        try
        {
            await claim.Started.Task.WaitAsync(Deadline, TestCancellation);
            const string firstIsQueued = """
                SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'uncommitted-claim' AND "Status" = 'Queued'
                """;
            (await Scalar<long>(firstIsQueued)).Should().Be(1);
            var scheduler = api.Services.GetRequiredService<SynchronousScheduler>();
            scheduler.Wake();
            scheduler.Wake();

            using var second = await Complete(client, "independent-claim", cancellationToken: TestCancellation)
                .WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            second.StatusCode.Should().Be(HttpStatusCode.OK);
            first.IsCompleted.Should().BeFalse();
            (primary.CallCount + secondary.CallCount).Should().Be(1);
            (await Scalar<long>(firstIsQueued)).Should().Be(1);
        }
        finally
        {
            claim.Resume.TrySetResult();
        }

        using var result = await first;
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        (primary.CallCount + secondary.CallCount).Should().Be(2);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Succeeded' """)).Should().Be(2);
    }

    [Fact]
    public async Task A_newer_immediate_waiter_runs_before_a_recent_batch_waiter_when_the_slot_frees()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        var queries = new SubmissionReadQueries();
        await using var api = Start(backend, queries);
        using var client = api.CreateClient();

        var active = Complete(client, "active", cancellationToken: TestCancellation);
        await backend.NextAsync();
        try
        {
            var batch = Complete(client, "batch", body: Body.Replace("Hello", "batch priority", StringComparison.Ordinal),
                cancellationToken: TestCancellation, expectedLatency: "batch");
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'batch' AND "Status" = 'Queued' AND "RequestBody" IS NULL """, 1);
            var immediate = Complete(client, "immediate", body: Body.Replace("Hello", "immediate priority", StringComparison.Ordinal),
                cancellationToken: TestCancellation, expectedLatency: "immediate");
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, 2);

            backend.CallCount.Should().Be(1);
            release.TrySetResult();
            using var activeResponse = await active;
            using var batchResponse = await batch;
            using var immediateResponse = await immediate;
            activeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            batchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            immediateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            (await backend.NextAsync()).Body.Should().Contain("immediate priority");
            (await backend.NextAsync()).Body.Should().Contain("batch priority");

            var queueReads = queries.Commands.Where(sql => sql.Contains("'Dispatching'", StringComparison.Ordinal));
            queueReads.Should().NotBeEmpty().And.OnlyContain(sql =>
                sql.Contains("'Queued'", StringComparison.Ordinal) &&
                !sql.Contains("RequestBody", StringComparison.Ordinal) &&
                !sql.Contains("Outcome", StringComparison.Ordinal) &&
                !sql.Contains("SourceSystem", StringComparison.Ordinal));
            var payloadReads = queries.Commands.Where(sql => sql.Contains("RequestBody", StringComparison.Ordinal));
            payloadReads.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_batch_submission_eventually_runs_despite_a_new_immediate_submission_at_every_slot_release()
    {
        var clock = new StepClock();
        using var release = new SemaphoreSlim(0);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.WaitAsync(TestCancellation);
            return (200, Completion);
        });
        await using var api = Start(backend).WithWebHostBuilder(builder => builder
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(clock))
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Observation:PollIntervalMs"] = "100"
            })));
        using var client = api.CreateClient();
        var started = new List<Task<HttpResponseMessage>>();
        try
        {
            started.Add(Complete(client, "initial", cancellationToken: TestCancellation));
            await backend.NextAsync();
            var batchBody = Body.Replace("Hello", "waiting-batch", StringComparison.Ordinal);
            started.Add(Complete(client, "waiting-batch", cancellationToken: TestCancellation, body: batchBody, expectedLatency: "batch"));
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'waiting-batch' AND "Status" = 'Queued' """, 1);
            var overtaken = 0;
            var batchRan = false;
            for (var step = 0; step < 12; step++)
            {
                clock.Advance(TimeSpan.FromSeconds(8));
                var label = $"new-immediate-{step}";
                started.Add(Complete(client, label, cancellationToken: TestCancellation, expectedLatency: "immediate"));
                await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, 2);
                release.Release();
                var call = await backend.NextAsync();
                if (call.Body.Contains("waiting-batch", StringComparison.Ordinal))
                {
                    batchRan = true;
                    break;
                }
                overtaken++;
            }
            overtaken.Should().BeGreaterThan(0);
            batchRan.Should().BeTrue();
        }
        finally
        {
            release.Release(started.Count + 1);
        }
        foreach (var completion in started)
        {
            using var response = await completion;
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_finished_HTTP_call_releases_capacity_while_its_outcome_commit_is_still_pending()
    {
        var paused = new PauseDispatchCommit(ExecutionStatus.Succeeded);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, paused);
        using var client = api.CreateClient();
        var first = Complete(client, "pending-outcome", cancellationToken: TestCancellation);
        try
        {
            await paused.Started.Task.WaitAsync(Deadline, TestCancellation);
            using var second = await Complete(client, "free-slot", cancellationToken: TestCancellation)
                .WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            second.StatusCode.Should().Be(HttpStatusCode.OK);
            backend.CallCount.Should().Be(2);
            first.IsCompleted.Should().BeFalse();
            (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Dispatching' """)).Should().Be(1);
        }
        finally
        {
            paused.Resume.TrySetResult();
        }

        using var result = await first;
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Succeeded' """)).Should().Be(2);
    }

    [Fact]
    public async Task Dispatch_uses_observations_published_after_admission_and_keeps_affinity_scoped_to_the_caller()
    {
        const string otherKey = "another-dispatch-key";
        var hits = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var primary = await FakeBackend.StartAsync(async _ =>
        {
            if (Interlocked.Increment(ref hits) == 1)
            {
                await release.Task.WaitAsync(Deadline, TestCancellation);
            }
            return (200, Completion);
        });
        await using var secondary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        using var logs = new TraceLogs();
        await using var api = Start(primary).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.Remove(
                    services.Single(service => service.ImplementationType == typeof(Tokueue.Api.FleetObserver))))
                .ConfigureLogging(logging => logging.AddProvider(logs))
                .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Routing:Nodes:secondary:BaseUrl"] = secondary.Address,
                    ["Routing:Models:local:Nodes"] = "local,secondary"
                })));
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        observations.Publish(new Dictionary<DispatchPair, DispatchObservation>
        {
            [new DispatchPair("SECONDARY", "LOCAL")] = new(AvailableSlots: 0)
        });
        var active = Complete(client, "active", cancellationToken: TestCancellation);
        await primary.NextAsync();

        try
        {
            var body = Body[..^1] + ",\"prompt_cache_key\":\"shared-prefill\"}";
            var queued = Complete(client, "queued", cancellationToken: TestCancellation, body: body);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'queued' AND "Status" = 'Queued' """, 1);

            observations.Publish(new Dictionary<DispatchPair, DispatchObservation>
            {
                [new DispatchPair("LOCAL", "LOCAL")] = new(AvailableSlots: 0),
                [new DispatchPair("SECONDARY", "LOCAL")] = new(AvailableSlots: 1)
            });
            release.TrySetResult();
            using var activeResponse = await active;
            using var queuedResponse = await queued;
            activeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            queuedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            primary.CallCount.Should().Be(1);
            secondary.CallCount.Should().Be(1);

            observations.Publish(new Dictionary<DispatchPair, DispatchObservation>());
            using var followUp = await Complete(client, "different-source", cancellationToken: TestCancellation, body: body);
            followUp.StatusCode.Should().Be(HttpStatusCode.OK);
            secondary.CallCount.Should().Be(2);

            await Scalar<Guid>(
                """
                INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt")
                    VALUES (gen_random_uuid(), upper(encode(sha256(convert_to('another-dispatch-key','UTF8')), 'hex')), now())
                RETURNING "Id"
                """);
            using var other = await Complete(client, "other-caller", cancellationToken: TestCancellation, body: body, key: otherKey);
            other.StatusCode.Should().Be(HttpStatusCode.OK);
            primary.CallCount.Should().Be(2);
            secondary.CallCount.Should().Be(2);

            using var oneshot = await Complete(client, "oneshot", cancellationToken: TestCancellation, body: body, oneShot: true);
            oneshot.StatusCode.Should().Be(HttpStatusCode.OK);
            primary.CallCount.Should().Be(3);
            secondary.CallCount.Should().Be(2);
            foreach (var response in new[] { queuedResponse, followUp })
            {
                var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
                var dispatched = logs.Require("DispatchOutcome", "RequestId", requestId);
                dispatched["NodeId"].Should().Be("secondary");
                dispatched["ModelId"].Should().Be("local");
            }

            var explained = logs.Entries.Single(entry => entry.GetValueOrDefault("CacheHit") is true);
            explained.Keys.Should().Contain(
                ["RoutingScore", "QueueAge", "UrgencyBoost", "PreferredModel", "CacheHit",
                 "IsResident", "LoadCost", "AvailableSlots", "MemoryPressure"]);
            explained.Values.Should().NotContain(value => Equals(value, "shared-prefill") || Equals(value, "different-source"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Disconnect_cancels_the_upstream_request_and_durable_abandonment_wins_over_a_late_result()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        await using var api = Start(backend);
        api.UseKestrel();
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        var pending = Complete(client, cancellationToken: disconnect.Token);
        var call = await backend.NextAsync();
        try
        {
            await disconnect.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await WaitForCancellation(call.Aborted);
            await Observe("""
                SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL
                """, 1);
            release.TrySetResult();
            using var next = await Complete(client, cancellationToken: TestCancellation);
            next.StatusCode.Should().Be(HttpStatusCode.OK);
            (await Scalar<long>(
                """
                SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "Outcome" IS NULL
                """)).Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task An_unstored_synchronous_result_returns_503_and_only_a_new_submission_can_retry()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async _ =>
        {
            await release.Task.WaitAsync(Deadline, TestCancellation);
            return (200, Completion);
        });
        await using var api = Start(backend);
        using var client = api.CreateClient();
        var pending = Complete(client, "first-call", cancellationToken: TestCancellation);
        await backend.NextAsync();

        await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        try
        {
            release.TrySetResult();
            using var response = await pending;
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadErrorCode(response)).Should().Be("storage_unavailable");
            api.Services.GetRequiredService<DispatchCapacity>().IsReserved(new Uri(backend.Address), "backend-model")
                .Should().BeFalse();
            api.Services.GetRequiredService<SynchronousScheduler>().Wake();
            backend.CallCount.Should().Be(1);
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }

        await Observe("""
            SELECT COUNT(*) FROM "Submissions"
            WHERE "SourceSystem" = 'first-call' AND "Status" = 'Failed'
                AND "Outcome" IS NULL
            """, 1);
        var cutoff = DateTimeOffset.UtcNow.AddDays(1);
        (await api.Services.GetRequiredService<RetentionStore>().PurgeBatchAsync(cutoff, cutoff, 10, TestCancellation))
            .Should().Be(1);
        using var retry = await Complete(client, "manual-retry", cancellationToken: TestCancellation);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData(ExecutionStatus.Dispatching)]
    [InlineData(ExecutionStatus.Succeeded)]
    public async Task Lost_commit_acknowledgment_rechecks_the_submission_without_redispatching(ExecutionStatus status)
    {
        var interceptor = new LoseDispatchCommitAcknowledgment(status);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        using var logs = new TraceLogs();
        await using var api = Start(backend, interceptor).WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var response = await Complete(client, cancellationToken: TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        interceptor.Triggered.Should().BeTrue();
        backend.CallCount.Should().Be(1);
        var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
        var failure = logs.Require("StorageOperation", "RequestId", requestId);
        failure["StorageOperation"].Should().Be(status == ExecutionStatus.Dispatching ? "mark_dispatching" : "complete");
        failure["DispatchAttemptId"].Should().Be(logs.Require("DispatchOutcome", "RequestId", requestId)["DispatchAttemptId"]);
        (await Scalar<long>("""
            SELECT COUNT(*) FROM "Submissions"
            WHERE "RequestId" = @id AND "Status" = 'Succeeded' AND "Outcome" IS NULL AND "InterruptedRetries" = 0
            """, requestId)).Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ExecutionStatus.Dispatching)]
    [InlineData(ExecutionStatus.Succeeded)]
    public async Task Disconnect_during_a_database_write_releases_the_client_and_abandons_without_committing_a_late_result(
        ExecutionStatus? inProgress)
    {
        var admission = new PauseAdmissionSave();
        var transition = inProgress is { } status ? new PauseDispatchWrite(status) : null;
        var capture = new CaptureRequestCancellation();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, transition is null ? admission : transition).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(capture)));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);

        var pending = Complete(client, cancellationToken: disconnect.Token);
        try
        {
            await (transition?.Started.Task ?? admission.Started.Task).WaitAsync(Deadline, TestCancellation);
            var cancellation = await capture.Token.Task.WaitAsync(Deadline, TestCancellation);
            if (transition is null)
            {
                (await Scalar<bool>(
                    "SELECT pg_try_advisory_xact_lock(hashtextextended(@id::uuid::text, 0))",
                    admission.AdmissionId)).Should().BeFalse();
            }
            else
            {
                var id = await Scalar<Guid>("""SELECT "Id" FROM "Submissions" """);
                var waiter = api.Services.GetRequiredService<SynchronousScheduler>().GetLive(id)!;
                cancellation = waiter.Cancellation;
                (await Scalar<string>("""SELECT "Status" FROM "Submissions" WHERE "Id" = @id """, id))
                    .Should().Be(inProgress == ExecutionStatus.Dispatching ? "Queued" : "Dispatching");
            }

            await disconnect.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await WaitForCancellation(cancellation);
        }
        finally
        {
            (transition?.Resume ?? admission.Resume).TrySetResult();
        }

        await Observe("""
            SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
            """, 1);
        var reachedBackend = inProgress == ExecutionStatus.Succeeded;
        backend.CallCount.Should().Be(reachedBackend ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_during_the_selected_state_check_abandons_queued_work_without_calling_the_backend(bool afterRead)
    {
        var paused = new PauseSelectedRead(afterRead);
        var capture = new CaptureRequestCancellation();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, paused).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(capture)));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);

        var pending = Complete(client, "payload-disconnect", cancellationToken: disconnect.Token);
        try
        {
            await paused.Started.Task.WaitAsync(Deadline, TestCancellation);
            (await Scalar<long>(
                """
                SELECT COUNT(*) FROM "Submissions"
                WHERE "SourceSystem" = 'payload-disconnect' AND "Status" = 'Queued'
                """)).Should().Be(1);

            await disconnect.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await WaitForCancellation(await capture.Token.Task.WaitAsync(Deadline, TestCancellation));
            await Observe("""
                SELECT COUNT(*) FROM "Submissions"
                WHERE "SourceSystem" = 'payload-disconnect' AND "Status" = 'Abandoned'
                """, 1);
            backend.CallCount.Should().Be(0);

            using var next = await Complete(client, "after-payload-disconnect", cancellationToken: TestCancellation)
                .WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            next.StatusCode.Should().Be(HttpStatusCode.OK);
            backend.CallCount.Should().Be(1);
        }
        finally
        {
            paused.Resume.TrySetResult();
        }
    }

    [Fact]
    public async Task Shutdown_cancels_the_selected_state_check_and_releases_the_waiter()
    {
        var paused = new PauseSelectedRead();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, paused);
        using var client = api.CreateClient();
        var pending = Complete(client, "shutdown-during-read", cancellationToken: TestCancellation);
        try
        {
            await paused.Started.Task.WaitAsync(Deadline, TestCancellation);
            api.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            using var result = await pending;
            result.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadErrorCode(result)).Should().Be("router_stopping");
            await api.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            backend.CallCount.Should().Be(0);
        }
        finally
        {
            paused.Resume.TrySetResult();
        }
    }

    [Fact]
    public async Task Disconnect_frees_capacity_while_abandonment_waits_on_the_claim_lock()
    {
        var beforeCommit = new PauseDispatchCommit(ExecutionStatus.Dispatching);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, beforeCommit);
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);

        var pending = Complete(client, cancellationToken: disconnect.Token);
        await beforeCommit.Started.Task.WaitAsync(Deadline, TestCancellation);
        try
        {
            await disconnect.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await Observe("""
                SELECT COUNT(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                    AND query LIKE '%UPDATE "Submissions" AS s%' AND query LIKE '%FROM unnest%'
                """, 1);
            backend.CallCount.Should().Be(0);

            var nextBody = Body.Replace("Hello", "uses the released slot", StringComparison.Ordinal);
            using var next = await Complete(client, "after-claim-disconnect", cancellationToken: TestCancellation, body: nextBody)
                .WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            next.StatusCode.Should().Be(HttpStatusCode.OK);
            (await backend.NextAsync()).Body.Should().Contain("uses the released slot");
        }
        finally
        {
            beforeCommit.Resume.TrySetResult();
        }

        await Observe("""
            SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
            """, 1);
        backend.CallCount.Should().Be(1);
        (await Scalar<long>("""
            SELECT count(*) FROM "StatusAdmissions" WHERE "Outcome" = 'Abandoned' AND "DroppedInQueue"
                AND "DispatchedAt" IS NULL AND "CompletedAt" > "AcceptedAt"
            """)).Should().Be(1);
    }

    [Fact]
    public async Task Abandonment_waits_for_an_unresolved_admission_transaction_before_reconciling_a_late_insert()
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        var id = Guid.NewGuid();
        var instanceId = api.Services.GetRequiredService<SynchronousScheduler>().InstanceId;
        await using var committing = new NpgsqlConnection(connectionString);
        await committing.OpenAsync(TestCancellation);
        await using var transaction = await committing.BeginTransactionAsync(TestCancellation);
        await using (var pauseAdmission = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@id::uuid::text, 0))", committing, transaction))
        {
            pauseAdmission.Parameters.AddWithValue("id", id);
            await pauseAdmission.ExecuteNonQueryAsync(TestCancellation);
        }

        await using var store = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>()
            .CreateDbContextAsync(TestCancellation);
        var recover = SubmissionStore.AbandonDisconnectedAsync(store, instanceId, [new(id, DateTimeOffset.UtcNow)], TestCancellation);
        await Observe("""
            SELECT COUNT(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%pg_advisory_xact_lock%'
            """, 1);

        await using (var admit = new NpgsqlCommand(
            """
            INSERT INTO "Submissions" (
                "Id", "RequestId", "AcceptingInstanceId", "ApiKeyId", "Mode", "Status", "ModelGroup", "ExpectedLatency",
                "OneShot", "RequiredCapabilities", "SourceSystem", "RequestBody", "AcceptedAt", "NextAttemptAt"
            )
            SELECT @id, gen_random_uuid(), @instance, "Id", 'Synchronous', 'Queued', 'default', 'Conversation',
                false, ARRAY[]::text[], 'late-commit', NULL, now(), now()
            FROM "ApiKeys"
            """, committing, transaction))
        {
            admit.Parameters.AddWithValue("id", id);
            admit.Parameters.AddWithValue("instance", instanceId);
            await admit.ExecuteNonQueryAsync(TestCancellation);
        }
        await transaction.CommitAsync(TestCancellation);
        await recover.WaitAsync(Deadline, TestCancellation);

        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" WHERE "Id" = @id AND "Status" = 'Abandoned' AND "NextAttemptAt" IS NULL
            """, id)).Should().Be(1);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task An_admission_with_a_lost_acknowledgment_is_abandoned_without_calling_the_backend()
    {
        var lostAcknowledgment = new LoseAdmissionAcknowledgment();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, lostAcknowledgment);
        using var client = api.CreateClient();

        using var response = await Complete(client, cancellationToken: TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' """, 1);
        backend.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Unexpected_adapter_exception_is_a_durable_gateway_error()
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IInferenceClient>(new CrashingAdapter())));
        using var client = api.CreateClient();
        using var response = await Complete(client, cancellationToken: TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await ReadErrorCode(response)).Should().Be("backend_unavailable");
        (await Scalar<long>("""
            SELECT COUNT(*) FROM "Submissions"
            WHERE "Status" = 'Failed' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
            """)).Should().Be(1);
    }

    [Fact]
    public async Task A_result_returned_by_an_adapter_that_ignores_cancellation_does_not_finish_the_cancelled_submission()
    {
        var adapter = new UncooperativeAdapter();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IInferenceClient>(adapter)));
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        var pending = Complete(client, cancellationToken: disconnect.Token);

        try
        {
            await adapter.Started.Task.WaitAsync(Deadline, TestCancellation);
            await disconnect.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "Outcome" IS NULL """, 1);
        }
        finally
        {
            adapter.Release.TrySetResult();
        }

        using var next = await Complete(client, cancellationToken: TestCancellation);
        next.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "Outcome" IS NULL """))
            .Should().Be(1);
    }

    [Fact]
    public async Task Restart_during_active_inference_abandons_the_sync_submission_without_redispatching()
    {
        await using var backend = await FakeBackend.StartAsync(async call =>
        {
            await WaitForCancellation(call.Aborted);
            return (200, Completion);
        });

        await using (var api = Start(backend))
        {
            api.UseKestrel();
            using var client = api.CreateClient();
            var pending = Complete(client, cancellationToken: TestCancellation);
            var call = await backend.NextAsync();
            await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
            try
            {
                api.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                using var response = await pending;
                response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                await WaitForCancellation(call.Aborted);
                await api.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            }
            finally
            {
                await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
            }
        }

        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Dispatching' """)).Should().Be(1);
        await using var restarted = Start(backend);
        using var restartedClient = restarted.CreateClient();
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
            """)).Should().Be(1);
        backend.CallCount.Should().Be(1);
    }

    private WebApplicationFactory<Program> Start(
        FakeBackend backend, IInterceptor? interceptor = null, string callbackDestination = "https://callbacks.example",
        bool deliverCallbacks = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // The deferred host can start before WebApplicationFactory configures the bound port.
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", Key);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Routing:Nodes:local:BaseUrl"] = backend.Address,
                    ["Routing:Models:local:BackendModel"] = "backend-model",
                    ["Callbacks:Destinations:integration:Url"] = callbackDestination,
                    ["Callbacks:Destinations:integration:Addresses"] = "127.0.0.1"
                }));

            builder.ConfigureServices(services =>
            {
                if (!deliverCallbacks)
                {
                    services.Remove(services.Single(service => service.ImplementationType == typeof(Tokueue.Api.CallbackDeliveryWorker)));
                }
                if (interceptor is not null)
                {
                    services.ConfigureDbContext<TokueueDbContext>(options => options.AddInterceptors(interceptor));
                }
            });
        });

    private static async Task<HttpResponseMessage> Complete(
        HttpClient client, string source = "integration", bool asynchronous = false,
        CancellationToken cancellationToken = default, string body = Body, string? expectedLatency = null,
        string key = Key, bool oneShot = false, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        string callbackDestination = "https://callbacks.example")
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TestCancellation);
        deadline.CancelAfter(Deadline);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("X-SourceSystem", source);
        if (expectedLatency is not null)
        {
            request.Headers.Add("X-ExpectedLatency", expectedLatency);
        }
        if (oneShot)
        {
            request.Headers.Add("X-Oneshot", "true");
        }
        if (asynchronous)
        {
            request.Headers.Add("X-Async", "true");
            request.Headers.Add("X-CallbackUrl", callbackDestination);
        }
        return await client.SendAsync(request, completion, deadline.Token);
    }

    private static async Task<string?> ReadErrorCode(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestCancellation));
        return body.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private static async Task<Guid> ReadSubmissionId(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestCancellation));
        return body.RootElement.GetProperty("submission_id").GetGuid();
    }

    private async Task<T> Scalar<T>(string sql, Guid? id = null, string? outcome = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        if (id.HasValue)
        {
            command.Parameters.AddWithValue("id", id.Value);
        }
        if (outcome is not null)
        {
            command.Parameters.AddWithValue("outcome", outcome);
        }
        return (T)(await command.ExecuteScalarAsync(TestCancellation))!;
    }

    private Task Observe(string sql, long expected) => Observe(async () => await Scalar<long>(sql) == expected);

    private static async Task Observe(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(Deadline);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private static async Task WaitForCancellation(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(Deadline, TestCancellation);
    }

    private sealed class CaptureRequestCancellation : IStartupFilter
    {
        public TaskCompletionSource<CancellationToken> Token { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, inner) =>
            {
                Token.TrySetResult(context.RequestAborted);
                return inner(context);
            });
            next(app);
        };
    }

    private sealed class PauseAdmissionSave : SaveChangesInterceptor
    {
        public Guid? AdmissionId { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            var admission = tracker.Entries<Submission>().SingleOrDefault(entry => entry.State == EntityState.Added);
            if (admission is not null)
            {
                AdmissionId = admission.Entity.Id;
                Started.TrySetResult();
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class PauseDispatchWrite(ExecutionStatus status) : DbCommandInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result > 0 && DispatchTransactionInterceptor.IsSubmissionTransition(command, status) && Started.TrySetResult())
            {
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class PauseSelectedRead(bool afterRead = false) : DbCommandInterceptor
    {
        private int paused;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!afterRead)
            {
                await PauseAsync(command, cancellationToken);
            }
            return result;
        }

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (afterRead)
            {
                await PauseAsync(command, CancellationToken.None);
            }
            return result;
        }

        private async Task PauseAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if ((command.CommandText.StartsWith("SELECT s.\"RequestBody\"", StringComparison.Ordinal) ||
                command.CommandText.StartsWith("-- Check selected synchronous submission", StringComparison.Ordinal)) &&
                Interlocked.Exchange(ref paused, 1) == 0)
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
        }
    }

    private sealed class PauseRefusals : DbCommandInterceptor
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"Submissions\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"Outcome\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("'Queued'", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref count);
                Started.TrySetResult();
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class PauseDispatchCommit(ExecutionStatus status) : DispatchTransactionInterceptor(status)
    {
        private int paused;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (TakeTransition(eventData.TransactionId) && Interlocked.Exchange(ref paused, 1) == 0)
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class StepClock : TimeProvider
    {
        private long ticks = DateTimeOffset.UtcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public void Advance(TimeSpan interval) => Interlocked.Add(ref ticks, interval.Ticks);
    }

    private sealed class LoseAdmissionAcknowledgment : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Submission>().Any())
            {
                throw new NpgsqlException("Lost admission acknowledgment.");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class CrashingAdapter : IInferenceClient
    {
        public Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected adapter failure.");
    }

    private sealed class UncooperativeAdapter : IInferenceClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(Deadline, TestCancellation);
            return new InferenceResponse(200, Completion);
        }
    }

    private sealed class LoseDispatchCommitAcknowledgment(ExecutionStatus status) : DispatchTransactionInterceptor(status)
    {
        public bool Triggered { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (TakeTransition(eventData.TransactionId) && !Triggered)
            {
                Triggered = true;
                throw new NpgsqlException("Lost dispatch commit acknowledgment.");
            }
            return Task.CompletedTask;
        }
    }

    private sealed record BackendCall(string Body, string Authorization, CancellationToken Aborted, string Query);
    private sealed record FakeMachine(
        bool Online = true, int Slots = 1, int Busy = 0, int Context = 2048, bool Router = false,
        string Residency = "loaded", string ModelAlias = "backend-model", int? Advertised = null);

    private sealed class FakeBackend : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly Channel<BackendCall> calls = Channel.CreateUnbounded<BackendCall>();
        private int callCount;
        private int probeCount;

        private FakeBackend(
            WebApplication app, Func<HttpContext, BackendCall, Task> reply, Func<FakeMachine> observe)
        {
            this.app = app;
            app.MapGet("/props", (HttpContext context) =>
            {
                Interlocked.Increment(ref probeCount);
                var node = observe();
                if (!node.Online)
                {
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
                if (node.Router && !context.Request.Query.ContainsKey("model"))
                {
                    return Results.Json(new { role = "router", max_instances = 2 });
                }
                return Results.Json(new
                {
                    role = "instance", model_alias = node.ModelAlias, is_sleeping = false,
                    total_slots = node.Slots, default_generation_settings = new { n_ctx = node.Context }
                });
            });
            app.MapGet("/models", () =>
            {
                var node = observe();
                return Results.Json(new { data = new[] { new { id = node.ModelAlias, status = new { value = node.Residency },
                    context_length = node.Advertised, max_input_tokens = 4096, max_output_tokens = 1024 } } });
            });
            app.MapGet("/slots", () =>
            {
                var node = observe();
                return Results.Json(Enumerable.Range(0, node.Slots)
                    .Select(id => new { id, is_processing = id < node.Busy, n_ctx = node.Context }));
            });
            app.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var call = new BackendCall(await reader.ReadToEndAsync(context.RequestAborted),
                    context.Request.Headers.Authorization.ToString(), context.RequestAborted, context.Request.QueryString.ToString());
                Interlocked.Increment(ref callCount);
                calls.Writer.TryWrite(call);
                await reply(context, call);
            });
        }

        public string Address => app.Urls.Single();
        public int CallCount => Volatile.Read(ref callCount);
        public int ProbeCount => Volatile.Read(ref probeCount);

        public async Task<BackendCall> NextAsync() =>
            await calls.Reader.ReadAsync(TestCancellation).AsTask().WaitAsync(Deadline, TestCancellation);

        public static Task<FakeBackend> StartAsync(
            Func<BackendCall, Task<(int Status, string Body)>> reply, Func<FakeMachine>? observe = null) =>
            StartAsync(async (context, call) =>
            {
                var (status, body) = await reply(call);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(body, context.RequestAborted);
            }, observe);

        public static async Task<FakeBackend> StartAsync(
            Func<HttpContext, BackendCall, Task> reply, Func<FakeMachine>? observe = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var server = new FakeBackend(app, reply, observe ?? (() => new FakeMachine()));
            await app.StartAsync(TestCancellation);
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(TestCancellation);
            await app.DisposeAsync();
        }
    }

    private sealed class SubmissionReadQueries : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) &&
                command.CommandText.Contains("FROM \"Submissions\" AS s", StringComparison.Ordinal))
            {
                Commands.Enqueue(command.CommandText);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DispatchLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ConcurrentQueue<IReadOnlyList<KeyValuePair<string, object?>>> Fields { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
            if (state is IReadOnlyList<KeyValuePair<string, object?>> fields &&
                fields.Any(field => field.Key == "RoutingScore"))
            {
                Fields.Enqueue(fields.ToArray());
            }
        }
    }
}
