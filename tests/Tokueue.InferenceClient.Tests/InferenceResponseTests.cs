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
}
