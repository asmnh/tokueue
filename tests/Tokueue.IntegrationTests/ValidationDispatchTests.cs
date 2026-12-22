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
