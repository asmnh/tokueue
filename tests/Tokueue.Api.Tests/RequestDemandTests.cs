using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Tokueue.Api;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class RequestDemandTests
{
    [Fact]
    public void Text_and_tool_metadata_count_toward_the_context_estimate_but_inline_images_only_count_as_input_bytes()
    {
        const string text = """{"messages":[{"role":"user","content":"a😀 test"}],"max_tokens":20}""";
        const string image = """
            {"messages":[{"role":"user","content":[{"type":"text","text":"a😀 test"},
                {"type":"image_url","image_url":{"url":"data:image/png;base64,AAAAAAAAAAAAAAAAAAAAAAAAAA"}}]}],"max_tokens":20}
            """;
        const string tools = """
            {"messages":[{"role":"assistant","content":null,"tool_calls":[{"id":"call","type":"function",
                "function":{"name":"lookup","arguments":"{}"}}]}],"tools":[{"type":"function","function":{"name":"lookup"}}]}
            """;

        var textDemand = Measure(text);
        var imageDemand = Measure(image);
        textDemand.InputBytes.Should().Be(Encoding.UTF8.GetByteCount(text));
        imageDemand.InputBytes.Should().BeGreaterThan(textDemand.InputBytes);
        imageDemand.EstimatedPromptTokens.Should().Be(textDemand.EstimatedPromptTokens);
        textDemand.RequestedCompletionTokens.Should().Be(20);
        Measure(tools).EstimatedPromptTokens.Should().BeGreaterThan(textDemand.EstimatedPromptTokens);
    }

    [Theory]
    [InlineData(""","max_completion_tokens":21,"max_tokens":8""", 21)]
    [InlineData(""","max_completion_tokens":null,"max_tokens":8""", 8)]
    [InlineData(""","max_completion_tokens":"invalid","max_tokens":8""", null)]
    [InlineData(""","max_completion_tokens":0""", null)]
    [InlineData("", null)]
    public void Captures_only_a_positive_explicit_completion_limit_using_adapter_precedence(string options, int? expected)
    {
        var demand = Measure("""{"messages":[{"role":"user","content":"hello"}]""" + options + "}");
        demand.RequestedCompletionTokens.Should().Be(expected);
    }

    private static InferenceDemand Measure(string body)
    {
        using var document = JsonDocument.Parse(body);
        return RequestDemand.Measure(document.RootElement, body);
    }
}
