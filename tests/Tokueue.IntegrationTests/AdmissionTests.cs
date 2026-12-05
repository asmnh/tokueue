using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class AdmissionTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>, IAsyncLifetime
{
    private const string BootstrapKey = "first-initialization-key";
    private const string BasicBody = """{"model":"default","messages":[{"role":"user","content":"Hello"}]}""";
    private string connectionString = null!;
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => connectionString = await postgres.CreateDatabaseAsync(TestCancellation);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Async_admission_is_denied_by_default_without_writing_a_submission_or_delivery()
    {
        await using var api = Start(configureCallbacks: false);
        using var client = api.CreateClient();

        using var response = await SubmitAsync(client);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("callback_not_allowed");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
    }

    [Fact]
    public async Task Persisted_callback_policy_replaces_runtime_policy_without_deleting_old_deliveries()
    {
        await using (var original = Start())
        {
            using var client = original.CreateClient();
            using var accepted = await SubmitAsync(client);
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        await Execute("""
            INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES
                ('Callbacks:Destinations:default:Enabled', 'false'),
                ('Callbacks:Destinations:new:Url', 'http://127.0.0.1:8123/delivery'),
                ('Callbacks:Destinations:new:Addresses', '127.0.0.0/8');
            """);
        await using var restarted = Start();
        using var next = restarted.CreateClient();
        using var rejected = await SubmitAsync(next);
        using var acceptedAfterRestart = await Submit(next, BasicBody, BootstrapKey,
            ("X-Async", "true"), ("X-CallbackUrl", "http://127.0.0.1:8123/delivery"));

        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        acceptedAfterRestart.StatusCode.Should().Be(HttpStatusCode.Created);
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(2);

        var policy = restarted.Services.GetRequiredService<Tokueue.Api.CallbackDestinationPolicy>();
        policy.Allows("https://callbacks.example").Should().BeFalse();
        policy.Allows("http://127.0.0.1:8123/delivery").Should().BeTrue();
        restarted.Services.GetRequiredService<Tokueue.Api.CallbackTransport>().Should().NotBeNull();
    }

    [Fact]
    public async Task A_well_formed_callback_with_a_different_query_is_rejected_without_leaking_it()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var response = await Submit(client, BasicBody, BootstrapKey,
            ("X-Async", "true"), ("X-CallbackUrl", "https://callbacks.example/receive?q=should-not-leak"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(TestCancellation)).Should().NotContain("should-not-leak");
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
    }

    [Fact]
    public async Task Valid_async_request_commits_the_payload_and_destination_and_rejects_an_invalid_key()
    {
        await using var api = Start();
        using var client = api.CreateClient();

        using var unauthorized = await Submit(client, BasicBody, "the-wrong-key");
        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unauthorized.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(unauthorized)).GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_api_key");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);

        const string body = """
            {
              "model":"default",
              "messages":[{"role":"user","content":"Hello"}],
              "prompt_cache_key":"cache-1",
              "temperature":0.2,
              "response_format":{"type":"json_object"}
            }
            """;
        using var accepted = await Submit(
            client, body, BootstrapKey, ("X-Async", "true"), ("X-CallbackUrl", "https://callbacks.example/receive?q=1"),
            ("X-ExpectedLatency", "reactive_job"), ("X-SpecificModel", "preferred"), ("X-Capabilities", "vision, vision, tool_use, OCR:v2"),
            ("X-SourceSystem", " "), ("User-Agent", "Integration/1"));
        accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        var requestId = Guid.Parse(accepted.Headers.GetValues("X-Request-Id").Single());
        var submissionId = (await ReadJson(accepted)).GetProperty("submission_id").GetGuid();

        await using var connection = await OpenConnection();
        await using var command = new NpgsqlCommand(
            """
            SELECT s."RequestId", s."AcceptingInstanceId", s."Mode", s."Status", s."ModelGroup",
                   s."SpecificModel", s."ExpectedLatency", s."RequiredCapabilities", s."SourceSystem",
                   s."PromptCacheKey", s."RequestBody", d."Destination", d."Status", k."Verifier"
            FROM "Submissions" s
            JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
            JOIN "ApiKeys" k ON k."Id" = s."ApiKeyId"
            WHERE s."Id" = @id
            """, connection);
        command.Parameters.AddWithValue("id", submissionId);
        await using var reader = await command.ExecuteReaderAsync(TestCancellation);
        (await reader.ReadAsync(TestCancellation)).Should().BeTrue();
        reader.GetGuid(0).Should().Be(requestId);
        reader.GetGuid(1).Should().NotBeEmpty();
        reader.GetString(2).Should().Be("Asynchronous");
        reader.GetString(3).Should().Be("Queued");
        reader.GetString(4).Should().Be("default");
        reader.GetString(5).Should().Be("preferred");
        reader.GetString(6).Should().Be("ReactiveJob");
        reader.GetFieldValue<string[]>(7).Should().Equal("vision", "tool_use", "OCR:v2");
        reader.GetString(8).Should().Be("Integration/1");
        reader.GetString(9).Should().Be("cache-1");
        JsonElement.DeepEquals(JsonDocument.Parse(reader.GetString(10)).RootElement, JsonDocument.Parse(body).RootElement)
            .Should().BeTrue();
        reader.GetString(11).Should().Be("https://callbacks.example/receive?q=1");
        reader.GetString(12).Should().Be("WaitingForOutcome");
        reader.GetString(13).Should().HaveLength(64).And.NotBe(BootstrapKey);
        (await reader.ReadAsync(TestCancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task Materializes_capabilities_from_the_existing_PostgreSQL_text_array_format()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        await Execute("""
            INSERT INTO "Submissions" (
                "Id", "RequestId", "AcceptingInstanceId", "ApiKeyId", "Mode", "Status",
                "ModelGroup", "ExpectedLatency", "OneShot", "RequiredCapabilities", "SourceSystem", "RequestBody", "AcceptedAt"
            )
            SELECT gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), "Id", 'Asynchronous', 'Queued',
                'default', 'Conversation', false, ARRAY['vision', 'OCR:v2', 'Vision', 'tool_use']::text[],
                'unknown', '{"model":"default","messages":[{"role":"user","content":"Hello"}]}', now()
            FROM "ApiKeys"
            """);

        await using var database = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>()
            .CreateDbContextAsync(TestCancellation);
        var submission = await database.Submissions.SingleAsync(
            stored => stored.RequiredCapabilities.Contains(Capability.Vision), TestCancellation);
        submission.RequiredCapabilities.Should().Equal(
            Capability.Vision, Capability.Parse("OCR:v2"), Capability.Parse("Vision"), Capability.ToolUse);
    }

    [Theory]
    [InlineData(BasicBody, "X-ExpectedLatency", "immediately", "invalid_header")]
    [InlineData(BasicBody, "X-Async", "sometimes", "invalid_header")]
    [InlineData(BasicBody, "X-Async", "true", "invalid_callback")]
    [InlineData(BasicBody, "X-CallbackUrl", "https://callbacks.example", "invalid_callback")]
    [InlineData("""{"model":"missing","messages":[{"role":"user","content":"Hello"}]}""", "", "", "model_not_found")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream_options":{}}""", "", "", "unsupported_option")]
    [InlineData("""{"model":"default","model":"second","messages":[{"role":"user","content":"Hello"}]}""", "", "", "invalid_json")]
    [InlineData("""{"model":"\ud800","messages":[{"role":"user","content":"Hello"}]}""", "", "", "invalid_json")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"\ud800"}]}""", "", "", "invalid_json")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"\ud800":"unknown option"}""", "", "", "invalid_json")]
    [InlineData("{", "", "", "invalid_json")]
    public async Task Rejected_requests_return_the_error_envelope_and_leave_no_work(
        string body, string header, string value, string errorCode)
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var response = await Submit(client, body, BootstrapKey, header == "" ? [] : [(header, value)]);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be(errorCode);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        await using var database = await api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>()
            .CreateDbContextAsync(TestCancellation);
        (await database.CallbackDeliveries.CountAsync(TestCancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Non_JSON_content_type_returns_415_without_creating_work()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var request = Request(BasicBody, BootstrapKey);
        request.Content!.Headers.ContentType = new MediaTypeHeaderValue("text/plain");

        using var response = await client.SendAsync(request, TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_content_type");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
    }

    [Fact]
    public async Task Kestrels_request_size_limit_returns_413_with_the_error_envelope()
    {
        await using var api = Start().WithWebHostBuilder(builder =>
            builder.UseKestrel(options => options.Limits.MaxRequestBodySize = 32));
        api.UseKestrel();
        using var client = api.CreateClient();

        using var response = await SubmitAsync(client);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_request");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
    }

    [Fact]
    public async Task Invalid_UTF8_in_a_preserved_option_returns_400_without_creating_work()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BootstrapKey);
        var prefix = Encoding.UTF8.GetBytes(BasicBody[..^1] + ",\"extra_option\":\"");
        request.Content = new ByteArrayContent([.. prefix, 0xC0, 0xAF, (byte)'"', (byte)'}']);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await client.SendAsync(request, TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_json");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
    }

    [Fact]
    public async Task Synchronous_admission_waits_then_abandons_after_client_disconnect()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        using var request = Request(BasicBody, BootstrapKey);
        var pending = client.SendAsync(request, disconnect.Token);

        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 1);
        pending.IsCompleted.Should().BeFalse();
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
        await disconnect.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL """, 1);
    }

    [Fact]
    public async Task Disconnects_during_an_outage_finish_the_HTTP_requests_and_reconcile_after_Postgres_recovers()
    {
        using var logs = new TraceLogs();
        await using var api = Start().WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var disconnectFirst = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        using var disconnectSecond = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        using var first = Request(BasicBody, BootstrapKey);
        first.Headers.Add("X-SourceSystem", "disconnect-first");
        using var second = Request(BasicBody, BootstrapKey);
        second.Headers.Add("X-SourceSystem", "disconnect-second");
        using var connectedCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        using var connected = Request(BasicBody, BootstrapKey);
        connected.Headers.Add("X-SourceSystem", "connected");
        var firstResponse = client.SendAsync(first, disconnectFirst.Token);
        var secondResponse = client.SendAsync(second, disconnectSecond.Token);
        var connectedResponse = client.SendAsync(connected, connectedCancellation.Token);
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 3);
        using var durable = await SubmitAsync(client);
        durable.StatusCode.Should().Be(HttpStatusCode.Created);
        var acceptedRequest = Guid.Parse(durable.Headers.GetValues("X-Request-Id").Single());
        await Observe(() => Task.FromResult(logs.Has("CallerMilliseconds", "RequestId", acceptedRequest)));
        logs.Require("CallerMilliseconds", "RequestId", acceptedRequest)["HttpOutcome"].Should().Be("accepted");

        await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        DateTime firstDisconnectedBefore;
        DateTime recoveredAfter;
        try
        {
            await disconnectFirst.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstResponse);
            await Observe(() => Task.FromResult(logs.Messages.Any(
                message => message.Contains("Unable to abandon", StringComparison.Ordinal))));
            firstDisconnectedBefore = DateTime.UtcNow;

            await disconnectSecond.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondResponse);
            await Observe(() => Task.FromResult(
                logs.Entries.Count(entry => Equals(entry.GetValueOrDefault("HttpOutcome"), "disconnected")) == 2));
            recoveredAfter = DateTime.UtcNow;
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }

        await Observe("""
            SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" LIKE 'disconnect-%'
                AND "Status" = 'Abandoned' AND "NextAttemptAt" IS NULL
            """, 2);
        (await Scalar<DateTime>("""SELECT "CompletedAt" FROM "Submissions" WHERE "SourceSystem" = 'disconnect-first' """))
            .Should().BeOnOrBefore(firstDisconnectedBefore);
        (await Scalar<DateTime>("""SELECT "CompletedAt" FROM "Submissions" WHERE "SourceSystem" = 'disconnect-second' """))
            .Should().BeOnOrAfter(firstDisconnectedBefore).And.BeOnOrBefore(recoveredAfter);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'connected' AND "Status" = 'Queued' """))
            .Should().Be(1);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Asynchronous' AND "Status" = 'Queued' """))
            .Should().Be(1);
        connectedResponse.IsCompleted.Should().BeFalse();
        await connectedCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectedResponse);
    }

    [Fact]
    public async Task Shutdown_during_an_outage_releases_the_caller_and_startup_abandons_its_work()
    {
        await using (var api = Start())
        {
            api.UseKestrel();
            using var client = api.CreateClient();
            using var request = Request(BasicBody, BootstrapKey);
            var pending = client.SendAsync(request, TestCancellation);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 1);

            await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
            api.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("router_stopping");
            await api.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), TestCancellation);
        }

        await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """)).Should().Be(1);
        await using var restarted = Start(null);
        using var restartedClient = restarted.CreateClient();
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' """)).Should().Be(1);
    }

    [Fact]
    public async Task Shutdown_finishes_stopping_services_when_an_in_flight_abandonment_does_not_observe_cancellation()
    {
        var blockedWrite = new BlockedAbandonment();
        await using var api = Start().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<TokueueDbContext>(options => options.AddInterceptors(blockedWrite))));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var request = Request(BasicBody, BootstrapKey);
        var pending = client.SendAsync(request, TestCancellation);
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 1);

        var lifetime = api.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStopped = lifetime.ApplicationStopped.Register(() => stopped.TrySetResult());
        Task? disposal = null;
        try
        {
            lifetime.StopApplication();
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            await blockedWrite.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
            disposal = api.DisposeAsync().AsTask();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
        }
        finally
        {
            blockedWrite.Release.TrySetResult();
            if (disposal is not null)
            {
                await disposal.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
            }
        }
    }

    [Fact]
    public async Task Shutting_down_releases_a_connected_sync_caller_with_a_service_unavailable_error()
    {
        await using var api = Start();
        api.UseKestrel();
        using var client = api.CreateClient();
        using var request = Request(BasicBody, BootstrapKey);
        var pending = client.SendAsync(request, TestCancellation);

        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Queued' """, 1);

        api.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        using var response = await pending;
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        (await ReadJson(response)).GetProperty("error").GetProperty("code").GetString().Should().Be("router_stopping");
        await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' """, 1);
    }

    [Fact]
    public async Task Failure_to_write_the_callback_rolls_back_admission_and_keeps_sensitive_details_out_of_errors()
    {
        const string privatePrompt = "private-prompt-marker";
        using var logs = new CapturedLogs();
        var detailedConnection = new NpgsqlConnectionStringBuilder(connectionString) { IncludeErrorDetail = true };
        await using var api = Start().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", detailedConnection.ConnectionString);
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });
        using var client = api.CreateClient();
        await Execute(
            """
            CREATE FUNCTION refuse_callback() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Storage rejected the request' USING
                    DETAIL = (SELECT "RequestBody" FROM "Submissions" WHERE "Id" = NEW."SubmissionId");
            END;
            $$;
            CREATE TRIGGER reject_callback BEFORE INSERT ON "CallbackDeliveries"
                FOR EACH ROW EXECUTE FUNCTION refuse_callback();
            """);

        using var response = await Submit(client, BasicBody.Replace("Hello", privatePrompt, StringComparison.Ordinal), BootstrapKey,
            ("X-Async", "true"), ("X-CallbackUrl", "https://callbacks.example"));
        await AssertStorageError(response);
        (await response.Content.ReadAsStringAsync(TestCancellation)).Should().NotContain(privatePrompt).And.NotContain(BootstrapKey);
        logs.Messages.Should().Contain(message => message.Contains("Admission storage failed"));
        logs.Messages.Should().NotContain(message => message.Contains(privatePrompt) || message.Contains(BootstrapKey));
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
    }

    [Fact]
    public async Task Database_unavailability_returns_the_storage_error_envelope()
    {
        await using var api = Start();
        using var client = api.CreateClient();
        await postgres.DisableConnectionsAsync(connectionString, TestCancellation);

        using var response = await SubmitAsync(client);
        await AssertStorageError(response);
    }

    private static async Task AssertStorageError(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle();
        var error = (await ReadJson(response)).GetProperty("error");
        error.GetProperty("type").GetString().Should().Be("server_error");
        error.GetProperty("code").GetString().Should().Be("storage_unavailable");
    }

    [Fact]
    public async Task First_initialization_reads_the_mounted_secret_and_subsequent_starts_never_reseed()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, BootstrapKey + "\n", TestCancellation);
            await using (var api = Start(null, ("Bootstrap:ApiKeyFile", path)))
            {
                using var client = api.CreateClient();
                using var accepted = await SubmitAsync(client);
                accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            }

            var keyId = await Scalar<Guid>("""SELECT "Id" FROM "ApiKeys" """);
            await Execute("""UPDATE "ApiKeys" SET "RevokedAt" = now() """);
            await using (var api = Start())
            {
                using var client = api.CreateClient();
                using var rejected = await SubmitAsync(client);
                rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            (await Scalar<Guid>("""SELECT "Id" FROM "ApiKeys" """)).Should().Be(keyId);
            await using (var api = Start("new-key"))
            {
                using var client = api.CreateClient();
                using var rejected = await SubmitAsync(client, "new-key");
                rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            (await Scalar<long>("""SELECT COUNT(*) FROM "ApiKeys" """)).Should().Be(1);
            (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Two_keys_keep_distinct_attribution_and_live_revocation_only_blocks_the_revoked_key()
    {
        const string secondKey = "second-active-key";
        await using var api = Start();
        using var client = api.CreateClient();
        var firstKeyId = await Scalar<Guid>("""SELECT "Id" FROM "ApiKeys" """);
        var secondKeyId = await Scalar<Guid>("""
            INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt")
              VALUES (gen_random_uuid(), upper(encode(sha256(convert_to('second-active-key','UTF8')), 'hex')), now())
            RETURNING "Id"
            """);

        using var first = await SubmitAsync(client);
        using var second = await SubmitAsync(client, secondKey);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstId = (await ReadJson(first)).GetProperty("submission_id").GetGuid();
        var secondId = (await ReadJson(second)).GetProperty("submission_id").GetGuid();
        (await Scalar<Guid>("""SELECT "ApiKeyId" FROM "Submissions" WHERE "Id" = @id """, firstId)).Should().Be(firstKeyId);
        (await Scalar<Guid>("""SELECT "ApiKeyId" FROM "Submissions" WHERE "Id" = @id """, secondId)).Should().Be(secondKeyId);

        await Scalar<Guid>("""UPDATE "ApiKeys" SET "RevokedAt" = now() WHERE "Id" = @id RETURNING "Id" """, firstKeyId);
        using var revoked = await SubmitAsync(client);
        revoked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ReadJson(revoked)).GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_api_key");
        using var surviving = await SubmitAsync(client, secondKey);
        surviving.StatusCode.Should().Be(HttpStatusCode.Created);
        var survivingId = (await ReadJson(surviving)).GetProperty("submission_id").GetGuid();
        (await Scalar<Guid>("""SELECT "ApiKeyId" FROM "Submissions" WHERE "Id" = @id """, survivingId)).Should().Be(secondKeyId);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(3);
        (await Scalar<long>("""SELECT COUNT(DISTINCT "AcceptingInstanceId") FROM "Submissions" """)).Should().Be(1);
    }

    [Fact]
    public async Task Initialization_marker_survives_deletion_of_the_bootstrap_verifier()
    {
        await using (var api = Start())
        {
            using var client = api.CreateClient();
        }

        await Execute("""DELETE FROM "ApiKeys" """);
        await using var restarted = Start();
        using var restartedClient = restarted.CreateClient();
        using var rejected = await SubmitAsync(restartedClient);
        rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Scalar<long>("""SELECT COUNT(*) FROM "ApiKeys" """)).Should().Be(0);
    }

    [Fact]
    public async Task First_initialization_requires_a_bootstrap_credential()
    {
        await using var api = Start(null);
        var error = Assert.Throws<InvalidOperationException>(() => api.CreateClient());
        error.Message.Should().Contain("Bootstrap:ApiKey");
    }

    [Fact]
    public async Task Failed_startup_recovery_rolls_back_and_restart_recovers_both_execution_modes()
    {
        Guid firstInstance;
        await using (var api = Start())
        {
            using var client = api.CreateClient();
            for (var index = 0; index < 6; index++)
            {
                using var accepted = await SubmitAsync(client);
                accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            }

            firstInstance = await Scalar<Guid>("""SELECT "AcceptingInstanceId" FROM "Submissions" LIMIT 1 """);
        }

        await Execute(
            """
            WITH ordered AS (SELECT "Id", row_number() OVER (ORDER BY "Id") AS n FROM "Submissions")
            UPDATE "Submissions" s
            SET "Mode" = CASE WHEN ordered.n IN (1, 2, 6) THEN 'Synchronous' ELSE 'Asynchronous' END,
                "Status" = CASE WHEN ordered.n IN (2, 5) THEN 'Dispatching'
                                WHEN ordered.n IN (4, 6) THEN 'Succeeded' ELSE 'Queued' END,
                "Outcome" = CASE WHEN ordered.n = 4 THEN '{"choices":[]}'::jsonb
                                 WHEN ordered.n = 6 THEN '{"id":"prior-sync","choices":[]}'::jsonb END,
                "NextAttemptAt" = CASE WHEN ordered.n NOT IN (4, 6) THEN s."NextAttemptAt" END,
                "CompletedAt" = CASE WHEN ordered.n IN (4, 6) THEN '2026-01-01T00:00:00Z'::timestamptz END
            FROM ordered WHERE s."Id" = ordered."Id";
            DELETE FROM "CallbackDeliveries" d USING "Submissions" s WHERE d."SubmissionId" = s."Id" AND s."Mode" = 'Synchronous';
            UPDATE "CallbackDeliveries" d SET "Status" = 'Pending', "AttemptCount" = 2, "NextAttemptAt" = now() + interval '1 minute'
            FROM "Submissions" s WHERE d."SubmissionId" = s."Id" AND s."Status" = 'Succeeded';
            INSERT INTO "DispatchAttempts" ("Id", "SubmissionId", "ExecutingInstanceId", "NodeId", "ModelId", "Status", "StartedAt")
            SELECT gen_random_uuid(), "Id", "AcceptingInstanceId", 'local', 'local', 'Started', now() FROM "Submissions"
            WHERE "Status" = 'Dispatching';
            """);

        const string snapshot = """
            SELECT jsonb_build_object(
                'submissions', (SELECT jsonb_agg(to_jsonb(s) ORDER BY "Id") FROM "Submissions" s),
                'attempts', (SELECT jsonb_agg(to_jsonb(a) ORDER BY "Id") FROM "DispatchAttempts" a),
                'deliveries', (SELECT jsonb_agg(to_jsonb(d) ORDER BY "Id") FROM "CallbackDeliveries" d))
            """;
        const string unaffectedSnapshot = """
            WITH preserved AS (
                SELECT * FROM "Submissions" WHERE ("Mode" = 'Asynchronous' AND "Status" = 'Queued') OR "Status" = 'Succeeded'
            )
            SELECT jsonb_build_object(
                'submissions', (SELECT jsonb_agg(to_jsonb(s) ORDER BY "Id") FROM preserved s),
                'attempts', (SELECT jsonb_agg(to_jsonb(a) ORDER BY a."Id") FROM "DispatchAttempts" a
                    JOIN preserved s ON s."Id" = a."SubmissionId"),
                'deliveries', (SELECT jsonb_agg(to_jsonb(d) ORDER BY d."Id") FROM "CallbackDeliveries" d
                    JOIN preserved s ON s."Id" = d."SubmissionId"))
            """;
        var unaffectedBeforeRecovery = await Scalar<string>(unaffectedSnapshot);
        var beforeRecovery = await Scalar<string>(snapshot);
        await Execute("""
            CREATE FUNCTION refuse_abandon() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM "DispatchAttempts"
                    WHERE "SubmissionId" = NEW."Id" AND "Status" = 'Interrupted' AND "CompletedAt" IS NOT NULL
                ) THEN
                    RAISE EXCEPTION 'Dispatch attempt was not interrupted before updating the submission';
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM "Submissions" s JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
                    WHERE s."Mode" = 'Asynchronous' AND s."Status" = 'Failed' AND d."Status" = 'Pending'
                ) THEN
                    RAISE EXCEPTION 'Asynchronous recovery did not run in the same transaction';
                END IF;
                RAISE EXCEPTION 'Interruption after updating the dispatch attempt';
            END;
            $$;
            CREATE TRIGGER reject_abandon BEFORE UPDATE OF "Status" ON "Submissions"
                FOR EACH ROW WHEN (OLD."Status" = 'Dispatching' AND NEW."Status" = 'Abandoned')
                EXECUTE FUNCTION refuse_abandon();
            """);
        await using (var interrupted = Start(null))
        {
            var error = Assert.Throws<PostgresException>(() => interrupted.CreateClient());
            error.MessageText.Should().Be("Interruption after updating the dispatch attempt");
        }
        (await Scalar<string>(snapshot)).Should().Be(beforeRecovery);
        await Execute("""DROP TRIGGER reject_abandon ON "Submissions"; DROP FUNCTION refuse_abandon() """);

        await using var restarted = Start(null);
        using var restartedClient = restarted.CreateClient();
        (await Scalar<string>(unaffectedSnapshot)).Should().Be(unaffectedBeforeRecovery);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL """))
            .Should().Be(2);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Asynchronous' AND "Status" = 'Queued' """))
            .Should().Be(1);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" WHERE "Mode" = 'Synchronous' AND "Status" = 'Succeeded'
                AND "CompletedAt" = '2026-01-01T00:00:00Z'::timestamptz AND "NextAttemptAt" IS NULL
                AND "Outcome" = '{"id":"prior-sync","choices":[]}'::jsonb
            """)).Should().Be(1);
        (await Scalar<long>("""SELECT COUNT(*) FROM "DispatchAttempts" WHERE "Status" = 'Interrupted' AND "CompletedAt" IS NOT NULL """))
            .Should().Be(2);
        (await Scalar<long>("""SELECT COUNT(*) FROM "DispatchAttempts" WHERE "Status" = 'Started' AND "CompletedAt" IS NULL """))
            .Should().Be(0);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" s JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
                JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
            WHERE s."Mode" = 'Asynchronous' AND s."Status" = 'Failed'
                AND s."Outcome"->'error'->>'code' = 'execution_interrupted' AND a."Outcome" = s."Outcome"
                AND a."ResponseStatusCode" = 503 AND s."CompletedAt" = a."CompletedAt" AND s."NextAttemptAt" IS NULL
                AND d."Status" = 'Pending' AND d."NextAttemptAt" = s."CompletedAt" AND d."AttemptCount" = 0
            """)).Should().Be(1);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" s JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
            WHERE s."Outcome" = '{"choices":[]}'::jsonb AND d."Status" = 'Pending' AND d."AttemptCount" = 2
              AND d."NextAttemptAt" IS NOT NULL
            """)).Should().Be(1);

        using var newSubmission = await SubmitAsync(restartedClient);
        newSubmission.StatusCode.Should().Be(HttpStatusCode.Created);
        var newId = (await ReadJson(newSubmission)).GetProperty("submission_id").GetGuid();
        (await Scalar<Guid>("""SELECT "AcceptingInstanceId" FROM "Submissions" WHERE "Id" = @id """, newId))
            .Should().NotBe(firstInstance);
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "AcceptingInstanceId" <> (SELECT "AcceptingInstanceId" FROM "Submissions" WHERE "Id" = @id) """, newId))
            .Should().Be(6);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Startup_waits_for_the_previous_executor_to_commit_or_roll_back(bool terminalWrite, bool commit)
    {
        await using (var original = Start())
        {
            using var client = original.CreateClient();
            using var accepted = await SubmitAsync(client);
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        const string claim = """
            UPDATE "Submissions" SET "Status" = 'Dispatching', "NextAttemptAt" = NULL;
            INSERT INTO "DispatchAttempts" ("Id", "SubmissionId", "ExecutingInstanceId", "NodeId", "ModelId", "Status", "StartedAt")
                SELECT gen_random_uuid(), "Id", "AcceptingInstanceId", 'local', 'local', 'Started', now() FROM "Submissions";
            """;
        const string finish = """
            UPDATE "Submissions"
                SET "Status" = 'Succeeded', "CompletedAt" = '2026-01-01T00:00:00Z'::timestamptz, "Outcome" = '{"choices":[]}'::jsonb;
            UPDATE "DispatchAttempts"
                SET "Status" = 'Succeeded', "CompletedAt" = '2026-01-01T00:00:00Z'::timestamptz,
                    "Outcome" = '{"choices":[]}'::jsonb, "ResponseStatusCode" = 200;
            UPDATE "CallbackDeliveries" SET "Status" = 'Pending', "NextAttemptAt" = '2026-01-01T00:00:00Z'::timestamptz;
            """;
        if (terminalWrite)
        {
            await Execute(claim);
        }
        var delivery = await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" """);
        await using var oldExecutor = await OpenConnection();
        await using var previousWrite = await oldExecutor.BeginTransactionAsync(TestCancellation);
        await using (var staged = new NpgsqlCommand(terminalWrite ? finish : claim, oldExecutor, previousWrite))
        {
            await staged.ExecuteNonQueryAsync(TestCancellation);
        }

        await using var restarted = Start(null);
        var starting = Task.Run(() => restarted.CreateClient(), TestCancellation);
        var released = false;
        try
        {
            await Observe("""
                SELECT COUNT(*) FROM pg_locks WHERE relation = '"Submissions"'::regclass
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                    AND mode = 'ShareRowExclusiveLock' AND NOT granted
                """, 1);
            starting.IsCompleted.Should().BeFalse();
            if (commit)
            {
                await previousWrite.CommitAsync(TestCancellation);
            }
            else
            {
                await previousWrite.RollbackAsync(TestCancellation);
            }
            released = true;
        }
        finally
        {
            if (!released)
            {
                await previousWrite.RollbackAsync(TestCancellation);
            }
        }
        using var connected = await starting.WaitAsync(TimeSpan.FromSeconds(8), TestCancellation);

        (await Scalar<Guid>("""SELECT "Id" FROM "CallbackDeliveries" """)).Should().Be(delivery);
        if (terminalWrite && commit)
        {
            (await Scalar<long>("""
                SELECT COUNT(*) FROM "Submissions" s, "DispatchAttempts" a, "CallbackDeliveries" d
                WHERE s."Status" = 'Succeeded' AND a."Status" = 'Succeeded' AND d."Status" = 'Pending'
                    AND s."Outcome" = '{"choices":[]}'::jsonb AND a."Outcome" = s."Outcome"
                    AND d."NextAttemptAt" = '2026-01-01T00:00:00Z'::timestamptz
                """)).Should().Be(1);
        }
        else if (terminalWrite || commit)
        {
            (await Scalar<long>("""
                SELECT COUNT(*) FROM "Submissions" s, "DispatchAttempts" a, "CallbackDeliveries" d
                WHERE s."Status" = 'Failed' AND a."Status" = 'Interrupted' AND d."Status" = 'Pending'
                    AND s."Outcome"->'error'->>'code' = 'execution_interrupted' AND a."Outcome" = s."Outcome"
                    AND d."NextAttemptAt" = s."CompletedAt"
                """)).Should().Be(1);
        }
        else
        {
            (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """)).Should().Be(1);
            (await Scalar<long>("""SELECT COUNT(*) FROM "DispatchAttempts" """)).Should().Be(0);
            (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "Status" = 'WaitingForOutcome' """)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Startup_applies_persisted_routing_overrides_after_runtime_settings()
    {
        await using (var api = Start())
        {
            using var client = api.CreateClient();
            using var defaultAlias = await SubmitAsync(client);
            defaultAlias.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        await Execute(
            """
            INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES
                ('Routing:Groups:default:Enabled', 'false'),
                ('Routing:Groups:persisted:Models', 'local');
            """);

        for (var start = 0; start < 2; start++)
        {
            await using var api = Start(null).WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Routing:Groups:default:Enabled"] = "true",
                        ["Routing:Groups:runtime:Models"] = "local",
                        ["Routing:Groups:persisted:Models"] = "missing"
                    })));
            using var client = api.CreateClient();
            using var defaultAlias = await SubmitAsync(client);
            defaultAlias.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var runtime = await SubmitAsync(client, model: "runtime");
            runtime.StatusCode.Should().Be(HttpStatusCode.Created);
            using var persisted = await SubmitAsync(client, model: "persisted");
            persisted.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await Scalar<long>("""SELECT COUNT(*) FROM "RoutingOverrides" """)).Should().Be(2);
    }

    [Fact]
    public async Task An_invalid_effective_override_prevents_startup()
    {
        await using (var api = Start())
        {
            using var client = api.CreateClient();
        }

        await Execute("""INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES ('Routing:Groups:default:Models', 'unconfigured') """);

        await using var restarted = Start(null);
        var error = Assert.Throws<InvalidOperationException>(() => restarted.CreateClient());
        error.Message.Should().Contain("Routing:Groups:default");
    }

    private WebApplicationFactory<Program> Start(
        string? key = BootstrapKey, params (string Key, string Value)[] settings) => Start(true, key, settings);

    private WebApplicationFactory<Program> Start(
        bool configureCallbacks, string? key = BootstrapKey, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Admission and recovery tests need durable queued work and no downstream execution.
            // DispatchTests exercise the production host with its execution service enabled.
            builder.ConfigureServices(services =>
            {
                services.Remove(services.Single(service => service.ImplementationType == typeof(FleetDispatch)));
                services.Remove(services.Single(service => service.ImplementationType == typeof(Tokueue.Api.FleetObserver)));
                services.Remove(services.Single(service => service.ImplementationType == typeof(Tokueue.Api.CallbackDeliveryWorker)));
            });
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            if (key is not null)
            {
                builder.UseSetting("Bootstrap:ApiKey", key);
            }

            if (configureCallbacks)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Callbacks:Destinations:default:Url"] = "https://callbacks.example",
                        ["Callbacks:Destinations:default:Addresses"] = "127.0.0.1",
                        ["Callbacks:Destinations:query:Url"] = "https://callbacks.example/receive?q=1",
                        ["Callbacks:Destinations:query:Addresses"] = "127.0.0.1"
                    }));
            }

            foreach (var (name, value) in settings)
            {
                builder.UseSetting(name, value);
            }
        });

    private static HttpRequestMessage Request(string body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, string key = BootstrapKey, string model = "default") =>
        Submit(client, BasicBody.Replace("default", model, StringComparison.Ordinal), key,
            ("X-Async", "true"), ("X-CallbackUrl", "https://callbacks.example"));

    private static async Task<HttpResponseMessage> Submit(
        HttpClient client, string body, string key, params (string Name, string Value)[] headers)
    {
        using var request = Request(body, key);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        return await client.SendAsync(request, TestCancellation);
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestCancellation));
        return document.RootElement.Clone();
    }

    private async Task<NpgsqlConnection> OpenConnection()
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        return connection;
    }

    private async Task<T> Scalar<T>(string sql, Guid? id = null)
    {
        await using var connection = await OpenConnection();
        await using var command = new NpgsqlCommand(sql, connection);
        if (id.HasValue)
        {
            command.Parameters.AddWithValue("id", id.Value);
        }
        return (T)(await command.ExecuteScalarAsync(TestCancellation))!;
    }

    private async Task Execute(string sql)
    {
        await using var connection = await OpenConnection();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestCancellation);
    }

    private sealed class BlockedAbandonment : DbCommandInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"Submissions\" AS s", StringComparison.Ordinal) &&
                command.CommandText.Contains("FROM unnest", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            return result;
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception) + exception);
    }

    private Task Observe(string sql, long expected) => Observe(async () => await Scalar<long>(sql) == expected);

    private static async Task Observe(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }
}

public sealed class AdmissionPostgres : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public async ValueTask InitializeAsync() => await postgres.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => postgres.DisposeAsync();

    public async Task DisableConnectionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        using var commandBuilder = new NpgsqlCommandBuilder();
        var identifier = commandBuilder.QuoteIdentifier(database!);
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using (var disable = new NpgsqlCommand($"ALTER DATABASE {identifier} ALLOW_CONNECTIONS false", connection))
        {
            await disable.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE datname = @name", connection);
        terminate.Parameters.AddWithValue("name", database!);
        await terminate.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task EnableConnectionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        using var commandBuilder = new NpgsqlCommandBuilder();
        var identifier = commandBuilder.QuoteIdentifier(database!);
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var enable = new NpgsqlCommand($"ALTER DATABASE {identifier} ALLOW_CONNECTIONS true", connection);
        await enable.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString());
        var database = $"admission_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE {database}", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        connectionString.Database = database;
        return connectionString.ConnectionString;
    }
}
