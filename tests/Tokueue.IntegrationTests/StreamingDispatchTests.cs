using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tokueue.Core;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class DispatchTests
{
    private const string StreamingBody = """
        {"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true,"stream_options":{"include_usage":true}}
        """;
    private const string Chunk = """
        {"id":"fake-stream","object":"chat.completion.chunk","created":42,"model":"backend-model","choices":[{"index":0,"delta":{"content":"Hello"},"finish_reason":null}]}
        """;
    private const string Finish = """
        {"id":"fake-stream","object":"chat.completion.chunk","created":42,"model":"backend-model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}
        """;
    private const string Usage = """
        {"id":"fake-stream","object":"chat.completion.chunk","created":42,"model":"backend-model","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}
        """;

    [Fact]
    public async Task Stream_sends_delayed_chunks_incrementally_and_waits_for_durable_completion_before_done()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new PauseDispatchCommit(DispatchStatus.Succeeded);
        using var logs = new TraceLogs();
        await using var backend = await FakeBackend.StartAsync(async (context, _) =>
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            await WriteFrameAsync(context, Chunk);
            await release.Task.WaitAsync(Deadline, context.RequestAborted);
            await WriteFrameAsync(context, Finish);
            await WriteFrameAsync(context, Usage);
            await WriteFrameAsync(context, "[DONE]");
        });
        await using var api = Start(backend, commit).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        try
        {
            using var response = await Complete(client, body: StreamingBody, oneShot: true, cancellationToken: deadline.Token,
                completion: HttpCompletionOption.ResponseHeadersRead);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
            response.Headers.CacheControl!.NoCache.Should().BeTrue();
            response.Headers.Contains("X-Request-Id").Should().BeTrue();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));

            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);
            var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
            var firstOutput = logs.Require("FirstOutputLatency", "RequestId", requestId);
            logs.Has("DispatchOutcome", "RequestId", requestId).Should().BeFalse();
            (await Scalar<string>("""SELECT "Status" FROM "Submissions" """)).Should().Be("Dispatching");
            var call = await backend.NextAsync();
            using var forwarded = JsonDocument.Parse(call.Body);
            forwarded.RootElement.GetProperty("model").GetString().Should().Be("backend-model");
            forwarded.RootElement.GetProperty("stream").GetBoolean().Should().BeTrue();
            forwarded.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean().Should().BeTrue();
            forwarded.RootElement.GetProperty("cache_prompt").GetBoolean().Should().BeFalse();
            call.Query.Should().Contain("autoload=0");

            release.TrySetResult();
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Finish);
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Usage);
            await commit.Started.Task.WaitAsync(deadline.Token);
            var done = ReadFrameAsync(reader, deadline.Token);
            (await Scalar<string>("""SELECT "Status" FROM "Submissions" """)).Should().Be("Dispatching");
            done.IsCompleted.Should().BeFalse();

            commit.Resume.TrySetResult();
            (await done).Should().Be("[DONE]");
            (await reader.ReadLineAsync(deadline.Token)).Should().BeNull();
            (await Scalar<long>(
                """
                SELECT COUNT(*) FROM "Submissions" s JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
                WHERE s."Status" = 'Succeeded' AND a."Status" = 'Succeeded'
                    AND s."Outcome" = a."Outcome"
                    AND s."Outcome" = '{"object":"chat.completion.stream","chunk_count":3,
                                         "usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}'::jsonb
                """)).Should().Be(1);
            backend.CallCount.Should().Be(1);
            var fields = logs.Require("DispatchOutcome", "RequestId", requestId);
            firstOutput["RequestId"].Should().Be(requestId);
            firstOutput["SubmissionId"].Should().Be(fields["SubmissionId"]);
            firstOutput["DispatchAttemptId"].Should().Be(fields["DispatchAttemptId"]);
            firstOutput["RouterInstanceId"].Should().Be(fields["RouterInstanceId"]);
            fields["SubmissionId"].Should().Be(await Scalar<Guid>("""SELECT "Id" FROM "Submissions" """));
            fields["DispatchAttemptId"].Should().Be(await Scalar<Guid>("""SELECT "Id" FROM "DispatchAttempts" """));
            fields["PromptTokens"].Should().Be(3L);
            fields["CompletionTokens"].Should().Be(2L);
            fields["TotalTokens"].Should().Be(5L);
            var firstLatency = (TimeSpan)firstOutput["FirstOutputLatency"]!;
            firstLatency.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThan((TimeSpan)fields["InferenceDuration"]!);
            logs.Entries.Count(entry => entry.ContainsKey("FirstOutputLatency")).Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
            commit.Resume.TrySetResult();
        }
    }

    [Fact]
    public async Task An_unstored_streaming_result_ends_with_a_storage_error_and_no_done()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = await FakeBackend.StartAsync(async (context, _) =>
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            await WriteFrameAsync(context, Chunk);
            await finish.Task.WaitAsync(Deadline, context.RequestAborted);
            await WriteFrameAsync(context, Finish);
            await WriteFrameAsync(context, Usage);
            await WriteFrameAsync(context, "[DONE]");
        });
        await using var api = Start(backend);
        api.UseKestrel();
        using var client = api.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        using var response = await Complete(client, body: StreamingBody, cancellationToken: deadline.Token,
            completion: HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
        (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);

        await postgres.DisableConnectionsAsync(connectionString, deadline.Token);
        try
        {
            finish.TrySetResult();
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Finish);
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Usage);
            using var error = JsonDocument.Parse((await ReadFrameAsync(reader, deadline.Token))!);
            error.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("storage_unavailable");
            (await reader.ReadLineAsync(deadline.Token)).Should().BeNull();
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }
        await Observe("""
            SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Failed' AND "Outcome"->'error'->>'code' = 'storage_unavailable'
            """, 1);
        backend.CallCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_failure_uses_HTTP_before_open_and_an_error_event_after_open(bool afterOpen)
    {
        const string upstreamError = """
            {
              "error": {"message":"invalid inference request","type":"invalid_request_error","code":"inference_error"}
            }
            """;
        await using var backend = await FakeBackend.StartAsync(async (context, _) =>
        {
            if (afterOpen)
            {
                context.Response.ContentType = "text/event-stream";
                await WriteFrameAsync(context, Chunk);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(upstreamError, context.RequestAborted);
        });
        using var logs = new TraceLogs();
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        using var response = await Complete(client, body: StreamingBody, cancellationToken: deadline.Token,
            completion: HttpCompletionOption.ResponseHeadersRead);
        var errorCode = afterOpen ? "backend_stream_incomplete" : "inference_error";

        if (afterOpen)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);
            using var error = JsonDocument.Parse((await ReadFrameAsync(reader, deadline.Token))!);
            error.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(errorCode);
            (await reader.ReadLineAsync(deadline.Token)).Should().BeNull();
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
            (await ReadErrorCode(response)).Should().Be(errorCode);
        }

        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" s JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
            WHERE s."Status" = 'Failed' AND a."Status" = 'Failed' AND s."Outcome" = a."Outcome"
                AND s."Outcome"->'error'->>'code' = @outcome
            """, outcome: errorCode)).Should().Be(1);
        backend.CallCount.Should().Be(1);
        var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
        await Observe(() => Task.FromResult(logs.Has("CallerDuration", "RequestId", requestId)));
        var caller = logs.Require("CallerDuration", "RequestId", requestId);
        caller["HttpOutcome"].Should().Be(afterOpen ? "stream_failed" : "rejected");
        caller["HttpStatusCode"].Should().Be(afterOpen ? 200 : 422);
        logs.Has("FirstOutputLatency", "RequestId", requestId).Should().Be(afterOpen);
    }

    [Fact]
    public async Task Disconnect_after_a_chunk_cancels_the_upstream_and_releases_the_single_slot()
    {
        const string role = """
            {"id":"fake-stream","object":"chat.completion.chunk","created":42,"model":"backend-model","choices":[{"index":0,"delta":{"role":"assistant"},"finish_reason":null}]}
            """;
        var allowOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var index = 0;
        using var logs = new TraceLogs();
        await using var backend = await FakeBackend.StartAsync(async (context, _) =>
        {
            if (Interlocked.Increment(ref index) == 1)
            {
                context.Response.ContentType = "text/event-stream";
                await WriteFrameAsync(context, role);
                await allowOutput.Task.WaitAsync(Deadline, context.RequestAborted);
                await WriteFrameAsync(context, Chunk);
                await WriteFrameAsync(context, Chunk);
                await WaitForCancellation(context.RequestAborted);
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(Completion, context.RequestAborted);
        });
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        api.UseKestrel();
        using var address = api.CreateClient();
        using var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 }) { BaseAddress = address.BaseAddress };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        Task<HttpResponseMessage> pending;
        Guid requestId;
        using (var response = await Complete(client, body: StreamingBody, cancellationToken: deadline.Token,
                   completion: HttpCompletionOption.ResponseHeadersRead))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(role);
            logs.Has("FirstOutputLatency", "RequestId", requestId).Should().BeFalse();
            allowOutput.TrySetResult();
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);
            (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);
            var measured = logs.Require("FirstOutputLatency", "RequestId", requestId);
            measured["FirstOutputLatency"].Should().BeOfType<TimeSpan>();
            measured["DispatchAttemptId"].Should().Be(await Scalar<Guid>("""SELECT "Id" FROM "DispatchAttempts" """));
            measured["SubmissionId"].Should().Be(await Scalar<Guid>("""SELECT "Id" FROM "Submissions" """));
            measured["RouterInstanceId"].Should().BeOfType<Guid>();
            logs.Has("DispatchOutcome", "RequestId", requestId).Should().BeFalse();
            pending = Complete(client, source: "behind-stream", cancellationToken: deadline.Token);
            await Observe("""SELECT COUNT(*) FROM "Submissions" WHERE "SourceSystem" = 'behind-stream' AND "Status" = 'Queued' """, 1);
            backend.CallCount.Should().Be(1);
        }
        var abandoned = await backend.NextAsync();
        await WaitForCancellation(abandoned.Aborted);
        await Observe("""
            SELECT COUNT(*) FROM "Submissions" s JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
            WHERE s."Status" = 'Abandoned' AND a."Status" = 'Interrupted' AND s."Outcome" IS NULL AND a."Outcome" IS NULL
            """, 1);

        using var next = await pending;
        next.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.CallCount.Should().Be(2);
        logs.Entries.Count(entry => entry.ContainsKey("FirstOutputLatency")).Should().Be(1);
        logs.Has("DispatchOutcome", "RequestId", requestId).Should().BeFalse();
    }

    [Fact]
    public async Task Shutdown_after_a_chunk_ends_the_open_stream_and_abandons_the_attempt()
    {
        await using var backend = await FakeBackend.StartAsync(async (context, _) =>
        {
            context.Response.ContentType = "text/event-stream";
            await WriteFrameAsync(context, Chunk);
            await WaitForCancellation(context.RequestAborted);
        });
        using var logs = new TraceLogs();
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        using var response = await Complete(client, body: StreamingBody, cancellationToken: deadline.Token,
            completion: HttpCompletionOption.ResponseHeadersRead);
        var call = await backend.NextAsync();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
        (await ReadFrameAsync(reader, deadline.Token)).Should().Be(Chunk);

        api.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        (await reader.ReadLineAsync(deadline.Token)).Should().BeNull();
        await WaitForCancellation(call.Aborted);
        await api.DisposeAsync().AsTask().WaitAsync(deadline.Token);
        var requestId = Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());
        var caller = logs.Require("CallerDuration", "RequestId", requestId);
        caller["HttpOutcome"].Should().Be("router_stopping");
        caller["HttpStatusCode"].Should().Be(200);
        (await Scalar<long>(
            """
            SELECT COUNT(*) FROM "Submissions" s JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
            WHERE s."Status" = 'Abandoned' AND a."Status" = 'Interrupted'
            """)).Should().Be(1);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("cancelled")]
    [InlineData("disposed")]
    public async Task A_broken_downstream_write_cancels_the_blocked_stream_producer_before_transport_cancellation(string failure)
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        var producer = new BlockedStreamProducer();
        using var broken = new BrokenStreamResponse(failure);
        using var trace = new TraceLogs();
        await using var api = Start(backend).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(trace)).ConfigureServices(services =>
            {
                services.AddSingleton<IInferenceClient>(producer);
                services.AddSingleton<IStartupFilter>(broken);
            }));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(Deadline);
        var request = Complete(client, source: "broken-sse", body: StreamingBody, cancellationToken: deadline.Token);

        try
        {
            await broken.Started.Task.WaitAsync(deadline.Token);
            var pending = await producer.ThirdChunk.Task.WaitAsync(deadline.Token);
            pending.IsCompleted.Should().BeFalse();
            broken.Fail.TrySetResult();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(deadline.Token));
            pending.IsCanceled.Should().BeTrue();
            await Assert.ThrowsAsync<HttpRequestException>(() => request);
            await Observe(() => Task.FromResult(trace.Has("CallerDuration", "HttpOutcome", "disconnected")));
            trace.Require("CallerDuration", "HttpOutcome", "disconnected")["HttpStatusCode"].Should().BeNull();
            await Observe("""
                SELECT COUNT(*) FROM "Submissions" s JOIN "DispatchAttempts" a ON a."SubmissionId" = s."Id"
                WHERE s."Status" = 'Abandoned' AND a."Status" = 'Interrupted'
                """, 1);
            using var next = await Complete(client, cancellationToken: deadline.Token);
            next.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            broken.Fail.TrySetResult();
        }
    }

    private sealed class BlockedStreamProducer : IInferenceClient
    {
        public TaskCompletionSource<Task> ThirdChunk { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new InferenceResponse(200, Completion));

        public async Task<InferenceResponse> StreamChatAsync(InferenceRequest request,
            Func<InferenceStreamChunk, CancellationToken, ValueTask> onChunk, CancellationToken cancellationToken)
        {
            var chunk = new InferenceStreamChunk(Chunk, true);
            await onChunk(chunk, cancellationToken);
            await onChunk(chunk, cancellationToken);
            var blocked = onChunk(chunk, cancellationToken).AsTask();
            ThirdChunk.SetResult(blocked);
            await blocked;
            return new InferenceResponse(200, "{}");
        }
    }

    private sealed class BrokenStreamResponse(string failure) : MemoryStream, IStartupFilter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, forward) =>
            {
                if (context.Request.Headers["X-SourceSystem"] == "broken-sse")
                {
                    // Simulate a response transport failure before Kestrel signals its lifetime token.
                    context.RequestAborted = CancellationToken.None;
                    context.Response.Body = this;
                }
                await forward(context);
            });
            next(app);
        };

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Fail.Task.WaitAsync(Deadline, cancellationToken);
            throw failure switch
            {
                "cancelled" => new OperationCanceledException("The response writer was interrupted."),
                "disposed" => new ObjectDisposedException("response writer"),
                _ => new IOException("The downstream response transport failed.")
            };
        }
    }

    [Fact]
    public async Task Asynchronous_streaming_is_rejected_without_writing_work()
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        using var response = await Complete(client, body: StreamingBody, asynchronous: true, cancellationToken: TestCancellation);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadErrorCode(response)).Should().Be("unsupported_option");
        (await Scalar<long>("""SELECT COUNT(*) FROM "Submissions" """)).Should().Be(0);
        (await Scalar<long>("""SELECT COUNT(*) FROM "CallbackDeliveries" """)).Should().Be(0);
        backend.CallCount.Should().Be(0);
    }

    private static async Task WriteFrameAsync(HttpContext context, string data)
    {
        await context.Response.WriteAsync($"data: {data}\n\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }

    private static async Task<string?> ReadFrameAsync(StreamReader reader, CancellationToken token)
    {
        var line = await reader.ReadLineAsync(token);
        line.Should().StartWith("data: ");
        (await reader.ReadLineAsync(token)).Should().BeEmpty();
        return line![6..];
    }
}
