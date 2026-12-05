using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Tokueue.InferenceClient.Tests;

public sealed class InferenceResponseTests
{
    [Theory]
    [InlineData(200, true)]
    [InlineData(299, true)]
    [InlineData(300, false)]
    [InlineData(400, false)]
    [InlineData(502, false)]
    public void Identifies_http_success(int status, bool succeeded)
    {
        new InferenceResponse(status, "{}").IsSuccess.Should().Be(succeeded);
    }

    [Fact]
    public void Stream_options_are_only_supported_via_the_streaming_path()
    {
        OpenAiChatOptions.IsSupported("stream_options").Should().BeTrue();
        OpenAiChatOptions.IsForwarded("stream_options").Should().BeFalse();
    }

    [Fact]
    public async Task Legacy_adapters_report_streaming_unsupported_before_any_output()
    {
        IInferenceClient legacy = new LegacyInferenceClient();
        var request = new InferenceRequest(new Uri("http://machine.example"), "model", "{}", false);

        var result = await legacy.StreamChatAsync(request, (_, _) =>
            throw new InvalidOperationException("Unexpected stream output"), TestContext.Current.CancellationToken);

        result.StatusCode.Should().Be(501);
        using var body = JsonDocument.Parse(result.Body);
        body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("streaming_unsupported");
        var token = new CancellationToken(canceled: true);
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            legacy.StreamChatAsync(request, (_, _) => ValueTask.CompletedTask, token));
        exception.CancellationToken.Should().Be(token);
    }

    [Fact]
    public void Creates_an_OpenAI_server_error_envelope()
    {
        var response = InferenceResponse.Error(502, "internal_backend_failure", "A request failed.");
        response.StatusCode.Should().Be(502);
        using var body = JsonDocument.Parse(response.Body);
        var error = body.RootElement.GetProperty("error");
        error.GetProperty("message").GetString().Should().Be("A request failed.");
        error.GetProperty("type").GetString().Should().Be("server_error");
        error.GetProperty("param").ValueKind.Should().Be(JsonValueKind.Null);
        error.GetProperty("code").GetString().Should().Be("internal_backend_failure");
    }

    private sealed class LegacyInferenceClient : IInferenceClient
    {
        public Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected non-streaming request");
    }
}
