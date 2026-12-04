using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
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
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true}""", "", "", "unsupported_option")]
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
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' """)).Should().Be(1);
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
    public async Task Restart_abandons_outstanding_sync_submissions_and_preserves_terminal_and_async_work()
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

        await using var restarted = Start(null);
        using var restartedClient = restarted.CreateClient();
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
            .Should().Be(1);
        (await Scalar<long>("""SELECT COUNT(*) FROM "DispatchAttempts" WHERE "Status" = 'Started' AND "CompletedAt" IS NULL """))
            .Should().Be(1);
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
            await using var api = Start(null,
                ("Routing:Groups:default:Enabled", "true"),
                ("Routing:Groups:runtime:Models", "local"),
                ("Routing:Groups:persisted:Models", "missing"));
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
        string? key = BootstrapKey,
        params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            if (key is not null)
            {
                builder.UseSetting("Bootstrap:ApiKey", key);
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

    private async Task Observe(string sql, long expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await Scalar<long>(sql) != expected)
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
