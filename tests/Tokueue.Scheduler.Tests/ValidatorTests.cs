using System.Net;
using Tokueue.Core;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public class ValidatorTests
{
    [Theory]
    [InlineData(200, false, 0)]
    [InlineData(399, false, 0)]
    [InlineData(400, true, 400)]
    [InlineData(404, true, 0)]
    [InlineData(404, false, 404)]
    [InlineData(429, false, 429)]
    [InlineData(500, true, 502)]
    [InlineData(503, false, 502)]
    [InlineData(504, true, 0)]
    [InlineData(504, false, 502)]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 502)]
    [InlineData(-1, true, 0)]
    [InlineData(-1, false, 502)]
    public async Task Evaluates_validator_response(int status, bool bypass, int expected)
    {
        var submission = new QueuedSubmission(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
            LatencyClass.Conversation, null, null, true);
        using var client = new HttpClient(new Handler(status, submission));
        var result = await new CallValidator(client).CheckAsync("https://check.example", bypass, submission,
            "actual", "payload", "application/json", TestContext.Current.CancellationToken);
        Assert.Equal(expected, result?.StatusCode ?? 0);
        if (expected == 502) Assert.Contains("model call error - validator error", result!.Body);
        if (expected is >= 400 and < 500) Assert.Equal("private reason"u8.ToArray(), result!.RawBody);
    }

    [Fact]
    public async Task Invalid_validator_header_fails_closed_even_when_network_errors_are_allowed()
    {
        var submission = new QueuedSubmission(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
            LatencyClass.Conversation, null, null, true);
        using var client = new HttpClient(new Handler(200, submission));
        var result = await new CallValidator(client).CheckAsync("https://check.example", true, submission,
            "invalid\nmodel", "payload", "application/json", TestContext.Current.CancellationToken);
        Assert.Equal(502, result?.StatusCode);
    }

    private sealed class Handler(int status, QueuedSubmission submission) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("payload", await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(submission.RequestId.ToString(), request.Headers.GetValues("X-Tokueue-Request-Id").Single());
            Assert.Equal(submission.ApiKeyId.ToString(), request.Headers.GetValues("X-Tokueue-Key-Id").Single());
            Assert.Equal("/v1/chat/completions", request.Headers.GetValues("X-Tokueue-Endpoint").Single());
            Assert.Equal("actual", request.Headers.GetValues("X-Tokueue-Model").Single());
            if (status == 0) throw new HttpRequestException();
            if (status == -1) throw new TaskCanceledException();
            return new((HttpStatusCode)status) { Content = new StringContent("private reason") };
        }
    }
}
