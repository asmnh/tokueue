using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tokueue.Core;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class DispatchTests
{
    [Fact]
    public async Task Correlates_sync_inference_and_slow_retried_callbacks_across_router_instances()
    {
        const string privatePrompt = "telemetry-test-private-prompt";
        const string privateCache = "telemetry-test-private-cache";
        const string privateResponse = "telemetry-test-private-response";
        const string callbackPath = "/telemetry-test-private-destination";
        var body = Body.Replace("Hello", privatePrompt, StringComparison.Ordinal)[..^1] + ",\"prompt_cache_key\":\"" + privateCache + "\"}";
        var completion = Completion.Replace("Hello back", privateResponse, StringComparison.Ordinal);
        using var logs = new TraceLogs();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var receiver = builder.Build();
        receiver.MapPost(callbackPath, async (HttpContext context) =>
        {
            if (Interlocked.Increment(ref received) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Deadline, context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            }
        });
        await receiver.StartAsync(TestCancellation);
        var destination = receiver.Urls.Single() + callbackPath;

        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, completion)));
        Guid asyncRequest;
        Guid asyncSubmission;
        Guid dispatchRouter;
        Guid deliveryId;
        TimeSpan inferenceDuration;
        double measuredInferenceSeconds;
        await using (var original = Start(backend, callbackDestination: destination).WithWebHostBuilder(DashboardIdentity.Configure).WithWebHostBuilder(host =>
            host.ConfigureLogging(logging => logging.AddProvider(logs))))
        {
            using var client = original.CreateClient();
            using var sync = await Complete(client, body: body, cancellationToken: TestCancellation);
            sync.StatusCode.Should().Be(HttpStatusCode.OK);
            var requestId = Guid.Parse(sync.Headers.GetValues("X-Request-Id").Single());
            var admission = logs.Require("AdmissionDuration", "RequestId", requestId);
            var caller = logs.Require("CallerDuration", "RequestId", requestId);
            var ranking = logs.Require("ScanRankingDuration", "RequestId", requestId);
            var inference = logs.Require("DispatchOutcome", "RequestId", requestId);
            caller["SubmissionId"].Should().Be(admission["SubmissionId"]);
            caller["Endpoint"].Should().Be("/v1/chat/completions");
            caller["HttpOutcome"].Should().Be("succeeded");
            caller["HttpStatusCode"].Should().Be(200);
            ((TimeSpan)caller["CallerDuration"]!).Should().BeGreaterThanOrEqualTo((TimeSpan)admission["AdmissionDuration"]!);
            ranking["SubmissionId"].Should().Be(admission["SubmissionId"]);
            ranking["DispatchAttemptId"].Should().Be(inference["DispatchAttemptId"]);
            ranking["ScanRankingDuration"].Should().BeOfType<TimeSpan>();
            ranking["ScanAllocationDuration"].Should().BeOfType<TimeSpan>();
            ranking["QueueAge"].Should().BeOfType<TimeSpan>();
            inference["QueueWaitDuration"].Should().BeOfType<TimeSpan>();
            inference["SubmissionId"].Should().Be(admission["SubmissionId"]);
            inference["RouterInstanceId"].Should().Be(admission["RouterInstanceId"]);
            inference["AcceptingRouterInstanceId"].Should().Be(admission["RouterInstanceId"]);
            inference["ModelGroup"].Should().Be("default");
            inference["BackendModel"].Should().Be("backend-model");
            inference["NodeId"].Should().Be("local");
            ((int)inference["InboundPayloadBytes"]!).Should().BeGreaterThan(0);
            inference["PromptTokens"].Should().Be(3L);
            inference["CompletionTokens"].Should().Be(2L);
            inference["TotalTokens"].Should().Be(5L);
            logs.Has("FirstOutputLatency", "RequestId", requestId).Should().BeFalse();
            inference["ModelPreparationDuration"].Should().BeOfType<TimeSpan>();

            using var accepted = await Complete(client, asynchronous: true, callbackDestination: destination,
                body: body, cancellationToken: TestCancellation);
            asyncRequest = Guid.Parse(accepted.Headers.GetValues("X-Request-Id").Single());
            asyncSubmission = await ReadSubmissionId(accepted);
            var asyncCaller = logs.Require("CallerDuration", "RequestId", asyncRequest);
            var asyncAdmission = logs.Require("AdmissionDuration", "RequestId", asyncRequest);
            asyncCaller["HttpStatusCode"].Should().Be(201);
            asyncCaller["HttpOutcome"].Should().Be("accepted");
            asyncCaller["SubmissionId"].Should().Be(asyncSubmission);
            dispatchRouter = (Guid)asyncAdmission["RouterInstanceId"]!;
            deliveryId = (Guid)asyncAdmission["DeliveryId"]!;
            await Observe(() => Task.FromResult(logs.Has("DispatchOutcome", "RequestId", asyncRequest)));
            var completed = logs.Require("DispatchOutcome", "RequestId", asyncRequest);
            inferenceDuration = (TimeSpan)completed["InferenceDuration"]!;
            inferenceDuration.Should().BeGreaterThan(TimeSpan.Zero);
            measuredInferenceSeconds = await Scalar<double>("""
                SELECT "ExecutionSeconds" FROM "StatusExecutions" WHERE "Mode" = 'Asynchronous'
                """);
            measuredInferenceSeconds.Should().BeApproximately(inferenceDuration.TotalSeconds, 0.000001);
            completed["DispatchAttemptId"].Should().Be(logs.Require("ScanRankingDuration", "RequestId", asyncRequest)["DispatchAttemptId"]);
            completed["SubmissionId"].Should().Be(asyncSubmission);
            completed["RouterInstanceId"].Should().Be(dispatchRouter);
            Volatile.Read(ref received).Should().Be(0);
            client.Login();
            using var live = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/status/v1/live", TestCancellation));
            var backlog = live.RootElement.GetProperty("callbacks");
            backlog.GetProperty("backlog").GetInt64().Should().Be(1);
            backlog.GetProperty("oldestPendingSeconds").GetDouble().Should().BeGreaterThanOrEqualTo(0);
            live.RootElement.GetProperty("running").GetInt64().Should().Be(0);
            foreach (var endpoint in new[] { "live", "running", "queue", "history", "models" })
            {
                var status = await client.GetStringAsync("/api/status/v1/" + endpoint, TestCancellation);
                status.Should().NotContain(privatePrompt).And.NotContain(privateCache).And.NotContain(privateResponse)
                    .And.NotContain(Key).And.NotContain(callbackPath);
            }
        }

        await using var resumed = Start(backend, callbackDestination: destination, deliverCallbacks: true).WithWebHostBuilder(host =>
            host.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var resumedClient = resumed.CreateClient();
        try
        {
            await entered.Task.WaitAsync(Deadline, TestCancellation);
            logs.Has("CallbackSendDuration", "DeliveryId", deliveryId).Should().BeFalse();
            await Task.Delay(TimeSpan.FromMilliseconds(120), TestCancellation);
            release.TrySetResult();
            await Observe(() => Task.FromResult(logs.Has("CallbackSendDuration", "AttemptNumber", 2)));
            var attempts = logs.Entries.Where(entry => entry.ContainsKey("CallbackSendDuration") &&
                Equals(entry["DeliveryId"], deliveryId)).ToArray();
            attempts.Should().HaveCount(2);
            var first = attempts[0];
            var second = attempts[1];
            foreach (var attempt in attempts)
            {
                attempt["SubmissionId"].Should().Be(asyncSubmission);
                attempt["RequestId"].Should().Be(asyncRequest);
                attempt["AcceptingRouterInstanceId"].Should().Be(dispatchRouter);
                attempt["RouterInstanceId"].Should().NotBe(dispatchRouter);
            }
            first["RouterInstanceId"].Should().Be(second["RouterInstanceId"]);
            first["HttpStatus"].Should().Be(429);
            ((TimeSpan)first["CallbackSendDuration"]!).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(120));
            first["BackoffDuration"].Should().Be(TimeSpan.FromSeconds(1));
            second["HttpStatus"].Should().Be(204);
            second["BackoffDuration"].Should().BeNull();
            second["CallbackOutcome"].Should().Be(DeliveryStatus.Delivered);
            logs.Require("DispatchOutcome", "RequestId", asyncRequest)["InferenceDuration"].Should().Be(inferenceDuration);
            (await Scalar<double>("""SELECT "ExecutionSeconds" FROM "StatusExecutions" WHERE "Mode" = 'Asynchronous'"""))
                .Should().Be(measuredInferenceSeconds);
            (await Scalar<string>("""SELECT "Status" FROM "Submissions" WHERE "Id" = @id """, id: asyncSubmission))
                .Should().Be("Succeeded");
            backend.CallCount.Should().Be(2);
            logs.Entries.SelectMany(entry => entry.Values.OfType<string>()).Should().NotContain(value =>
                value.Contains(privatePrompt) || value.Contains(privateResponse) || value.Contains(Key) ||
                value.Contains(privateCache) || value.Contains(callbackPath));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Early_http_rejection_records_caller_latency_without_a_submission()
    {
        using var logs = new TraceLogs();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(host => host.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        using var reply = await Complete(client, key: "unknown", cancellationToken: TestCancellation);
        reply.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var requestId = Guid.Parse(reply.Headers.GetValues("X-Request-Id").Single());
        var caller = logs.Require("CallerDuration", "RequestId", requestId);
        caller["HttpStatusCode"].Should().Be(401);
        caller["HttpOutcome"].Should().Be("rejected");
        caller["SubmissionId"].Should().BeNull();
        caller["CallerDuration"].Should().BeOfType<TimeSpan>();
        logs.Has("AdmissionDuration", "RequestId", requestId).Should().BeFalse();
    }

    [Fact]
    public async Task Default_logs_use_safe_routes_and_record_actual_forwarded_bytes_without_urls()
    {
        const string privateQuery = "telemetry-test-private-query";
        const string privatePath = "telemetry-test-private-path";
        const string privateUpstream = "telemetry-test-backend-query";
        using var logs = new TraceLogs();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(host => host
            .ConfigureLogging(logging => logging.AddProvider(logs))
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Routing:Nodes:local:BaseUrl"] = backend.Address + "?secret=" + privateUpstream })));
        using var client = api.CreateClient();
        using var missing = await client.GetAsync($"/{privatePath}?q={privateQuery}", TestCancellation);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/chat/completions?q={privateQuery}")
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Key);
        request.Headers.Add("X-Oneshot", "true");
        using var completed = await client.SendAsync(request, TestCancellation);
        completed.StatusCode.Should().Be(HttpStatusCode.OK);
        var call = await backend.NextAsync();
        call.Query.Should().Contain(privateUpstream);
        var requestId = Guid.Parse(completed.Headers.GetValues("X-Request-Id").Single());
        var missingId = Guid.Parse(missing.Headers.GetValues("X-Request-Id").Single());
        await Observe(() => Task.FromResult(logs.Has("CallerDuration", "RequestId", requestId)));
        logs.Messages.Concat(logs.Entries.SelectMany(entry => entry.Values.Select(value => value?.ToString() ?? "")))
            .Should().NotContain(message =>
                message.Contains(privateQuery) || message.Contains(privatePath) || message.Contains(privateUpstream));
        logs.Has("CallerDuration", "RequestId", missingId).Should().BeFalse();
        logs.Require("CallerDuration", "RequestId", requestId)["Endpoint"].Should().Be("/v1/chat/completions");
        var forwarded = logs.Require("ForwardedPayloadBytes", "RequestId", requestId);
        forwarded["ForwardedPayloadBytes"].Should().Be((long)Encoding.UTF8.GetByteCount(call.Body));
        forwarded["BackendEndpoint"].Should().Be("/v1/chat/completions");
        forwarded["DispatchAttemptId"].Should().Be(logs.Require("DispatchOutcome", "RequestId", requestId)["DispatchAttemptId"]);
    }
}

internal sealed class TraceLogs : ILoggerProvider, ILogger, ISupportExternalScope
{
    private IExternalScopeProvider? scopes;
    public ConcurrentQueue<Dictionary<string, object?>> Entries { get; } = new();
    public ConcurrentQueue<string> Messages { get; } = new();

    public bool Has(string field, string idField, object id) =>
        Entries.Any(entry => entry.ContainsKey(field) && Equals(entry.GetValueOrDefault(idField), id));

    public Dictionary<string, object?> Require(string field, string idField, object id) =>
        Entries.Single(entry => entry.ContainsKey(field) && Equals(entry.GetValueOrDefault(idField), id));

    public ILogger CreateLogger(string categoryName) => this;
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Messages.Enqueue(formatter(state, exception));
        if (state is IReadOnlyList<KeyValuePair<string, object?>> fields)
        {
            var entry = new Dictionary<string, object?>();
            scopes?.ForEachScope(static (scope, data) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    foreach (var pair in values)
                    {
                        data[pair.Key] = pair.Value;
                    }
                }
            }, entry);
            foreach (var pair in fields)
            {
                entry[pair.Key] = pair.Value;
            }
            Entries.Enqueue(entry);
        }
    }
}
