using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class DispatchTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Validators_gate_inference_and_entire_response(bool rejectRequest, bool stream, bool accept)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var hooks = builder.Build();
        var checks = new List<(string Body, IHeaderDictionary Headers)>();
        hooks.MapPost("/{phase}", async (HttpContext http, string phase) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var headers = new HeaderDictionary();
            foreach (var header in http.Request.Headers) headers[header.Key] = header.Value;
            checks.Add((await reader.ReadToEndAsync(http.RequestAborted), headers));
            if (phase == "request" && !rejectRequest) return Results.Redirect("/unreachable");
            return accept ? Results.NoContent() : Results.Text("denied\n", "text/plain", statusCode: 422);
        });
        await hooks.StartAsync(TestCancellation);
        var url = hooks.Urls.Single();
        await using var backend = await FakeBackend.StartAsync(async (http, _) =>
        {
            if (stream)
            {
                http.Response.ContentType = "text/event-stream";
                foreach (var chunk in new[] { Chunk, Finish, Usage, "[DONE]" }) await WriteFrameAsync(http, chunk);
            }
            else
            {
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(Completion, http.RequestAborted);
            }
        });
        await using var api = Start(backend).WithWebHostBuilder(DashboardIdentity.Configure);
        using var client = api.CreateClient();
        client.Login();
        var key = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", TestCancellation))!);
        var id = key.GetProperty("id").GetGuid();
        (await client.PutAsJsonAsync($"/api/status/v1/keys/{id}", new
        {
            name = "checked", requestValidator = url + "/request", responseValidator = url + "/response"
        }, TestCancellation)).EnsureSuccessStatusCode();
        var body = "  " + (stream ? StreamingBody : Body) + "\n";
        using var result = await Complete(client, body: body, oneShot: true, cancellationToken: TestCancellation);
        Assert.Equal(accept ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Equal(rejectRequest ? 0 : 1, backend.CallCount);
        Assert.Equal(rejectRequest ? 1 : 2, checks.Count);
        Assert.Equal(rejectRequest ? 0L : 1L, await Scalar<long>("""SELECT count(*) FROM "StatusExecutions" """));
        if (!rejectRequest)
            Assert.Equal(2L, await Scalar<long>("""SELECT "OutputTokens" FROM "StatusExecutions" """));
        Assert.Equal(body, checks[0].Body);
        foreach (var check in checks)
        {
            Assert.Equal(id.ToString(), check.Headers["X-Tokueue-Key-Id"].ToString());
            Assert.Equal("backend-model", check.Headers["X-Tokueue-Model"].ToString());
            Assert.Equal(result.Headers.GetValues("X-Request-Id").Single(), check.Headers["X-Tokueue-Request-Id"].ToString());
            Assert.False(check.Headers.ContainsKey("Authorization"));
        }
        var returned = await result.Content.ReadAsStringAsync(TestCancellation);
        Assert.Equal(accept ? checks[1].Body : "denied\n", returned);
        if (!rejectRequest) Assert.Contains(stream ? "[DONE]" : "Hello back", checks[1].Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slow_validator_does_not_hold_a_slot_or_extend_backend_timing(bool before)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var hooks = builder.Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hooks.MapPost("/check", async (HttpContext http) =>
        {
            if (entered.TrySetResult()) await release.Task.WaitAsync(http.RequestAborted);
            return Results.NoContent();
        });
        await hooks.StartAsync(TestCancellation);
        var url = hooks.Urls.Single() + "/check";
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(DashboardIdentity.Configure);
        using var client = api.CreateClient();
        client.Login();
        var id = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", TestCancellation))!).GetProperty("id");
        (await client.PutAsJsonAsync($"/api/status/v1/keys/{id}", new
        {
            name = "checked", requestValidator = before ? url : null, responseValidator = before ? null : url
        }, TestCancellation)).EnsureSuccessStatusCode();
        var first = Complete(client, "held", cancellationToken: TestCancellation);
        await entered.Task.WaitAsync(Deadline, TestCancellation);
        var heldAt = DateTimeOffset.UtcNow;
        DateTimeOffset releasedAt;
        try
        {
            using var next = await Complete(client, "independent", cancellationToken: TestCancellation)
                .WaitAsync(TimeSpan.FromSeconds(4), TestCancellation);
            next.EnsureSuccessStatusCode();
        }
        finally
        {
            releasedAt = DateTimeOffset.UtcNow;
            release.TrySetResult();
        }
        (await first).EnsureSuccessStatusCode();
        Assert.Equal(2, backend.CallCount);
        if (before)
        {
            Assert.True(await Scalar<DateTime>("""SELECT min("DispatchedAt") FROM "StatusExecutions" """) >= heldAt.UtcDateTime);
            Assert.True(await Scalar<DateTime>("""SELECT max("DispatchedAt") FROM "StatusExecutions" """) >= releasedAt.UtcDateTime.AddMicroseconds(-1));
        }
        else
        {
            Assert.True(await Scalar<DateTime>("""SELECT min("FinishedAt") FROM "StatusExecutions" """) <= heldAt.UtcDateTime);
            Assert.True(await Scalar<DateTime>("""SELECT max("FinishedAt") FROM "StatusExecutions" """) <= releasedAt.UtcDateTime);
        }
    }

    [Fact]
    public async Task Changed_request_validator_invalidates_an_approval_before_dispatch()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var hooks = builder.Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hooks.MapPost("/old", async (HttpContext http) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(http.RequestAborted);
            return Results.NoContent();
        });
        hooks.MapPost("/new", () => Results.StatusCode(422));
        await hooks.StartAsync(TestCancellation);
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend).WithWebHostBuilder(DashboardIdentity.Configure);
        using var client = api.CreateClient();
        client.Login();
        var id = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", TestCancellation))!).GetProperty("id");
        async Task Configure(string path) =>
            (await client.PutAsJsonAsync($"/api/status/v1/keys/{id}", new
            {
                name = "checked", requestValidator = hooks.Urls.Single() + path
            }, TestCancellation)).EnsureSuccessStatusCode();
        await Configure("/old");
        var pending = Complete(client, cancellationToken: TestCancellation);
        await entered.Task.WaitAsync(Deadline, TestCancellation);
        try { await Configure("/new"); }
        finally { release.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, backend.CallCount);
    }

    [Fact]
    public async Task Buffered_stream_failure_remains_a_json_error()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var hooks = builder.Build();
        hooks.MapPost("/check", () => Results.NoContent());
        await hooks.StartAsync(TestCancellation);
        await using var backend = await FakeBackend.StartAsync(async (http, _) =>
        {
            http.Response.ContentType = "text/event-stream";
            await WriteFrameAsync(http, Chunk);
        });
        await using var api = Start(backend).WithWebHostBuilder(DashboardIdentity.Configure);
        using var client = api.CreateClient();
        client.Login();
        var id = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", TestCancellation))!).GetProperty("id");
        (await client.PutAsJsonAsync($"/api/status/v1/keys/{id}", new
        {
            name = "checked", responseValidator = hooks.Urls.Single() + "/check"
        }, TestCancellation)).EnsureSuccessStatusCode();
        using var result = await Complete(client, body: StreamingBody, cancellationToken: TestCancellation);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.Equal("application/json", result.Content.Headers.ContentType?.MediaType);
        var json = await result.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        Assert.Equal("backend_stream_incomplete", json.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Async_validator_rejection_survives_restart_and_replaces_the_callback_body()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var hooks = builder.Build();
        var delivered = new TaskCompletionSource<(string Status, byte[] Body, string? Type)>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] bytes = [0, 1, 255, 40];
        hooks.MapPost("/check", async (HttpContext http) =>
        {
            http.Response.StatusCode = 403;
            http.Response.ContentType = "application/octet-stream";
            await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
        });
        hooks.MapPost("/receive", async (HttpContext http) =>
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            delivered.TrySetResult((http.Request.Headers["X-Tokueue-Validator-Status"].ToString(), buffer.ToArray(), http.Request.ContentType));
        });
        await hooks.StartAsync(TestCancellation);
        var url = hooks.Urls.Single();
        var destination = url + "/receive";
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using (var first = Start(backend, callbackDestination: destination).WithWebHostBuilder(DashboardIdentity.Configure))
        {
            using var client = first.CreateClient();
            client.Login();
            var id = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", TestCancellation))!).GetProperty("id");
            (await client.PutAsJsonAsync($"/api/status/v1/keys/{id}", new
            {
                name = "checked", responseValidator = url + "/check"
            }, TestCancellation)).EnsureSuccessStatusCode();
            using var accepted = await Complete(client, asynchronous: true, callbackDestination: destination, cancellationToken: TestCancellation);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
            await Observe(async () => await Scalar<long>("""SELECT count(*) FROM "CallbackDeliveries" WHERE "Status" = 'Pending' """) == 1);
        }
        await using var restarted = Start(backend, callbackDestination: destination, deliverCallbacks: true);
        using var resumed = restarted.CreateClient();
        var received = await delivered.Task.WaitAsync(Deadline, TestCancellation);
        Assert.Equal("403", received.Status);
        Assert.Equal(bytes, received.Body);
        Assert.Equal("application/octet-stream", received.Type);
        Assert.Equal(1, backend.CallCount);
    }
}
