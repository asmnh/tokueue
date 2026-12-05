using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Tokueue.Api;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class AdmissionInputTests
{
    private const string BasicBody = """{"model":"default","messages":[{"role":"user","content":"Hello"}]}""";

    [Fact]
    public void Reads_default_metadata()
    {
        var input = Parse(BasicBody);
        input.ModelGroup.Should().Be("default");
        input.ExpectedLatency.Should().Be(LatencyClass.Conversation);
        input.OneShot.Should().BeFalse();
        input.SpecificModel.Should().BeNull();
        input.RequiredCapabilities.Should().BeEmpty();
        input.CallbackUrl.Should().BeNull();
        input.PromptCacheKey.Should().BeNull();
        input.SourceSystem.Should().Be("unknown");
    }

    [Theory]
    [InlineData("immediate", LatencyClass.Immediate)]
    [InlineData("conversation", LatencyClass.Conversation)]
    [InlineData("reactive_job", LatencyClass.ReactiveJob)]
    [InlineData("background", LatencyClass.Background)]
    [InlineData("batch", LatencyClass.Batch)]
    public void Reads_exact_latency_classes(string value, LatencyClass expected)
    {
        Parse(BasicBody, ("X-ExpectedLatency", value)).ExpectedLatency.Should().Be(expected);
    }

    [Fact]
    public void Combines_required_and_implied_capabilities_and_disables_cache_hint_for_oneshot()
    {
        const string body = """
            {
              "model":"mixed",
              "messages":[
                {"role":"user","content":[{"type":"text","text":"describe"},{"type":"image_url","image_url":{"url":"https://images.example/example"}}]},
                {"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},
                {"role":"tool","content":"found","tool_call_id":"call_1"}
              ],
              "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],
              "tool_choice":"auto",
              "parallel_tool_calls":true,
              "prompt_cache_key":"cache",
              "stream":false
            }
            """;
        var input = Parse(body, ("X-Capabilities", " tool_use,custom ,custom, Vision"), ("X-Oneshot", "true"),
            ("X-SourceSystem", " caller "), ("User-Agent", "agent"), ("X-SpecificModel", "local/preferred:3"));
        input.RequiredCapabilities.Should().Equal(
            Capability.ToolUse, Capability.Parse("custom"), Capability.Parse("Vision"), Capability.Vision);
        input.OneShot.Should().BeTrue();
        input.PromptCacheKey.Should().BeNull();
        input.SourceSystem.Should().Be("caller");
        input.SpecificModel.Should().Be("local/preferred:3");
    }

    [Fact]
    public void Retains_cache_hint_falls_back_to_user_agent_and_accepts_explicit_synchronous_mode()
    {
        var input = Parse("""
            {"model":"default","messages":[{"role":"developer","content":"Instructions","name":"bootstrap"},
            {"role":"assistant","content":"Answer"}],"prompt_cache_key":"tenant-key","stream":null,
            "n":1,"temperature":1.5,"top_p":0.5,"max_tokens":12,"max_completion_tokens":21,"stop":["x","y"],
            "frequency_penalty":-1,"presence_penalty":2,"seed":10,"user":"account","parallel_tool_calls":false,
            "tool_choice":"none"}
            """, ("X-SourceSystem", "  "), ("User-Agent", "test-agent"), ("X-Async", "FALSE"), ("X-Oneshot", "false"));

        input.PromptCacheKey.Should().Be("tenant-key");
        input.SourceSystem.Should().Be("test-agent");
        input.CallbackUrl.Should().BeNull();
        input.RequiredCapabilities.Should().BeEmpty();
    }

    [Fact]
    public void Validates_callback_and_records_destination()
    {
        Parse(BasicBody, ("X-Async", "true"), ("X-CallbackUrl", "http://receiver.example/path?q=1"))
            .CallbackUrl.Should().Be("http://receiver.example/path?q=1");
    }

    [Theory]
    [InlineData("X-Async", "1")]
    [InlineData("X-Oneshot", "yes")]
    [InlineData("X-ExpectedLatency", "Immediate")]
    [InlineData("X-SpecificModel", "two words")]
    [InlineData("X-SpecificModel", "two,models")]
    [InlineData("X-Capabilities", "vision,,tools")]
    [InlineData("X-Capabilities", "two words")]
    public void Rejects_invalid_headers(string name, string value)
    {
        var error = Assert.Throws<AdmissionException>(() => Parse(BasicBody, (name, value)));
        error.Code.Should().Be("invalid_header");
        error.Parameter.Should().Be(name);
    }

    [Fact]
    public void Rejects_repeated_headers()
    {
        var headers = new HeaderDictionary { ["X-Async"] = new StringValues(["true", "false"]) };
        var body = JsonDocument.Parse(BasicBody);
        var error = Assert.Throws<AdmissionException>(() => AdmissionInput.Parse(body.RootElement, headers));
        error.Code.Should().Be("invalid_header");
        error.Parameter.Should().Be("X-Async");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/relative")]
    [InlineData("ftp://receiver.example/")]
    [InlineData("http://user:pass@receiver.example")]
    [InlineData("https://receiver.example/#fragment")]
    [InlineData("https://receiver.example/invalid url")]
    public void Rejects_invalid_callbacks(string value)
    {
        var error = Assert.Throws<AdmissionException>(() => Parse(BasicBody, ("X-Async", "true"), ("X-CallbackUrl", value)));
        error.Code.Should().Be("invalid_callback");
        error.Parameter.Should().Be("X-CallbackUrl");
    }

    [Theory]
    [InlineData("[]", "invalid_request", null)]
    [InlineData("""{"messages":[{"role":"user","content":"Hello"}]}""", "invalid_request", "model")]
    [InlineData("""{"model":"two groups","messages":[{"role":"user","content":"Hello"}]}""", "invalid_request", "model")]
    [InlineData("""{"model":"default","messages":[]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[false]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"unknown","content":"Hello"}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user"}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[]}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"text"}]}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"image_url","image_url":{}}]}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"type":"file"}]}]}""", "unsupported_option", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello","audio":{}}]}""", "unsupported_option", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello","name":true}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"tool","content":"Hello"}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"assistant","tool_calls":[],"content":null}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"assistant","tool_calls":[{"id":"call","type":"custom"}]}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello","tool_calls":[{}]}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello","tool_call_id":"call"}]}""", "invalid_request", "messages")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":"false"}""", "invalid_request", "stream")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"prompt_cache_key":""}""", "invalid_request", "prompt_cache_key")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tools":[{"type":"web_search"}]}""", "unsupported_option", "tools")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tool_choice":"sometimes"}""", "invalid_request", "tool_choice")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"parallel_tool_calls":"true"}""", "invalid_request", "parallel_tool_calls")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"audio":{}}""", "unsupported_option", "audio")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream_options":{}}""", "unsupported_option", "stream_options")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true,"stream_options":false}""", "invalid_request", "stream_options")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true,"stream_options":{"include_usage":"true"}}""", "invalid_request", "stream_options.include_usage")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true,"stream_options":{"unexpected":true}}""", "unsupported_option", "stream_options.unexpected")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"modalities":["audio"]}""", "unsupported_option", "modalities")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tools":[{}]}""", "invalid_request", "tools")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tools":[{"type":"function"}]}""", "invalid_request", "tools")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":[{"text":"Hello"}]}]}""", "invalid_request", "messages")]
    public void Rejects_invalid_or_unsupported_body_options(string body, string code, string? parameter)
    {
        var error = Assert.Throws<AdmissionException>(() => Parse(body));
        error.Code.Should().Be(code);
        error.Parameter.Should().Be(parameter);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"include_usage":true}""")]
    [InlineData("""{"include_usage":false}""")]
    public void Synchronous_requests_accept_streaming_with_standard_usage_options(string options)
    {
        var request = $$"""
            {"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true,"stream_options":{{options}}}
            """;
        Parse(request);
        using var body = JsonDocument.Parse(request);
        AdmissionInput.ValidateForExecution(body.RootElement);
    }

    [Fact]
    public void Legacy_asynchronous_payload_validation_rejects_streaming()
    {
        using var request = JsonDocument.Parse("""
            {"model":"default","messages":[{"role":"user","content":"Hello"}],"stream":true}
            """);
        var error = Assert.Throws<AdmissionException>(() => AdmissionInput.ValidateForExecution(request.RootElement, asynchronous: true));
        error.Code.Should().Be("unsupported_option");
        error.Parameter.Should().Be("stream");
    }

    [Fact]
    public void Supports_named_function_choice()
    {
        Parse("""
            {"model":"default","messages":[{"role":"system","content":"Hello"}],"stop":"end",
            "tool_choice":{"type":"function","function":{"name":"lookup"}}}
            """).RequiredCapabilities.Should().Equal(Capability.ToolUse);
    }

    [Theory]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tools":[{"type":"function","function":{"name":"lookup"}}]}""")]
    [InlineData("""{"model":"default","messages":[{"role":"assistant","tool_calls":[{"id":"call","type":"function","function":{"name":"lookup","arguments":"{}"}}]}]}""")]
    [InlineData("""{"model":"default","messages":[{"role":"tool","content":"Hello","tool_call_id":"call"}]}""")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"parallel_tool_calls":true}""")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tool_choice":"auto"}""")]
    [InlineData("""{"model":"default","messages":[{"role":"user","content":"Hello"}],"tool_choice":"required"}""")]
    public void Tool_features_imply_tool_use_without_a_capability_header(string body)
    {
        Parse(body).RequiredCapabilities.Should().Equal(Capability.ToolUse);
    }

    [Fact]
    public void Image_content_implies_vision_without_a_capability_header()
    {
        Parse("""
            {"model":"default","messages":[{"role":"user","content":[
                {"type":"image_url","image_url":{"url":"https://images.example/example"}}
            ]}]}
            """).RequiredCapabilities.Should().Equal(Capability.Vision);
    }

    [Fact]
    public void Inline_images_and_supported_generation_fields_can_execute_synchronously()
    {
        using var body = JsonDocument.Parse("""
            {"model":"default","temperature":0.2,"max_completion_tokens":64,"stream_options":null,
             "messages":[{"role":"user","content":[
                {"type":"text","text":"Describe this"},
                {"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}
             ]}]}
            """);
        AdmissionInput.ValidateForExecution(body.RootElement);
    }

    [Theory]
    [InlineData("data:image/;base64,AAAA")]
    [InlineData("data:image/png;base64,")]
    [InlineData("data:image/png,AAAA")]
    public void Non_inline_image_inputs_cannot_execute(string url)
    {
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            model = "default",
            messages = new[] { new { role = "user", content = new[] { new { type = "image_url", image_url = new { url } } } } }
        }));
        var error = Assert.Throws<AdmissionException>(() => AdmissionInput.ValidateForExecution(body.RootElement));
        error.Code.Should().Be("unsupported_option");
        error.Parameter.Should().Be("messages");
    }

    private static AdmissionInput Parse(string body, params (string Name, string Value)[] input)
    {
        using var document = JsonDocument.Parse(body);
        var headers = new HeaderDictionary();
        foreach (var (name, value) in input)
        {
            headers[name] = value;
        }

        return AdmissionInput.Parse(document.RootElement, headers);
    }
}
