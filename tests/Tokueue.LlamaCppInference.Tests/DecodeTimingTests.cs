using System.Net;
using System.Text;
using Tokueue.InferenceClient;
using Tokueue.LlamaCppInference;
using Xunit;

namespace Tokueue.LlamaCppInference.Tests;

public class DecodeTimingTests
{
    [Theory]
    [InlineData("""{"predicted_n":60,"predicted_ms":1500}""", 40d)]
    [InlineData("""{"predicted_n":60,"predicted_ms":0}""", null)]
    [InlineData("""{"predicted_n":60,"predicted_ms":-10}""", null)]
    [InlineData("""{"predicted_n":"60","predicted_ms":1500}""", null)]
    [InlineData("""{"predicted_n":0,"predicted_ms":1500}""", null)]
    public async Task Single_choice_uses_backend_decode_counters(string timing, double? expected)
    {
        var body = $$"""
            {"id":"completion","object":"chat.completion","created":1,"model":"model",
             "choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
             "timings":{{timing}}}
            """;
        using var http = new HttpClient(new Reply(body));
        var adapter = new LlamaCppClient(http);
        var response = await adapter.CompleteChatAsync(new InferenceRequest(new Uri("http://localhost"), "model",
            """{"messages":[{"role":"user","content":"test"}]}""", false), TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.DecodeTokensPerSecond);
    }

    private sealed class Reply(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
