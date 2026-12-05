using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.LlamaCppInference.Tests;

public sealed class LlamaCppClientTests
{
    private const string Completion = """
        {"id":"chatcmpl-1","object":"chat.completion","created":42,"model":"resident",
         "choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}
        """;

    private const string BackendError = """
        {"error":{"message":"The prompt is too long.","type":"invalid_request_error","code":400,"param":"messages"}}
        """;

    private static readonly InferenceRequest Request = new(
        new Uri("http://machine.example/"), "resident", """
        {"model":"default","messages":[{"role":"user","content":"Hello"}]}
        """, false);

    [Theory]
    [InlineData("http://machine.example", "/v1/chat/completions?autoload=0")]
    [InlineData("https://machine.example/gateway", "/gateway/v1/chat/completions?autoload=0")]
    [InlineData("https://machine.example/gateway/", "/gateway/v1/chat/completions?autoload=0")]
    [InlineData("https://machine.example/gateway/?network=a%26b&autoload=1&%61utoload=1&AUTOLOAD=1", "/gateway/v1/chat/completions?network=a%26b&autoload=0")]
    public async Task Posts_safe_chat_options_to_the_configured_backend_and_preserves_the_result(
        string baseUrl, string expectedPath)
    {
        var request = Request with
        {
            BaseUrl = new Uri(baseUrl),
            Model = "resident/gguf",
            Body = """
                {"model":"default","messages":[{"role":"user","content":"Hello"}],
                 "stream":null,"max_tokens":12,"temperature":0.2,"top_p":0.9,"n":1,
                 "stop":["end"],"presence_penalty":0.1,"frequency_penalty":0.2,"seed":42,
                 "logit_bias":{"123":5},"logprobs":true,"top_logprobs":2,
                 "response_format":{"type":"json_object"},"reasoning_effort":"low",
                 "tools":[{"type":"function","function":{"name":"lookup"}}],"tool_choice":"auto",
                 "parallel_tool_calls":false,"prompt_cache_key":"tenant-cache-key","cache_prompt":true,
                 "id_slot":42,"n_predict":9999,"authorization":"secret","unknown_setting":"unsafe"}
                """
        };
        using var http = new HttpClient(new Handler(async (outgoing, token) =>
        {
            outgoing.Method.Should().Be(HttpMethod.Post);
            outgoing.RequestUri!.Should().Be(new Uri(new Uri(baseUrl), expectedPath));
            outgoing.Headers.Authorization.Should().BeNull();
            outgoing.Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
            using var body = JsonDocument.Parse(await outgoing.Content.ReadAsStringAsync(token));
            using var expected = JsonDocument.Parse("""
                {"model":"resident/gguf","messages":[{"role":"user","content":"Hello"}],
                 "stream":false,"max_tokens":12,"temperature":0.2,"top_p":0.9,"n":1,
                 "stop":["end"],"presence_penalty":0.1,"frequency_penalty":0.2,"seed":42,
                 "logit_bias":{"123":5},"logprobs":true,"top_logprobs":2,
                 "response_format":{"type":"json_object"},"reasoning_effort":"low",
                 "tools":[{"type":"function","function":{"name":"lookup"}}],"tool_choice":"auto",
                 "parallel_tool_calls":false}
                """);
            JsonElement.DeepEquals(body.RootElement, expected.RootElement).Should().BeTrue();
            return Response(HttpStatusCode.OK, Completion);
        }));

        var result = await new LlamaCppClient(http).CompleteChatAsync(request, TestContext.Current.CancellationToken);

        result.Should().Be(new InferenceResponse(200, Completion) { Usage = new InferenceUsage(3, 1, 4) });
    }

    [Theory]
    [InlineData("""{"prompt_tokens":0,"completion_tokens":"2","total_tokens":-1}""", 0L)]
    [InlineData("""{"prompt_tokens":-1,"completion_tokens":2.5,"total_tokens":1e70}""", null)]
    [InlineData("false", null)]
    public async Task Reports_only_available_token_metrics_and_preserves_the_original_completion(string usage, long? prompt)
    {
        var original = Completion[..Completion.IndexOf("\"usage\"", StringComparison.Ordinal)];
        var body = original + "\"usage\":" + usage + "}";
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body))));

        var response = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        response.Body.Should().Be(body);
        response.Usage.Should().Be(prompt is { } count ? new InferenceUsage(count, null, null) : null);
    }

    [Theory]
    [InlineData("""{"model":"default","messages":[],"max_completion_tokens":5}""", 5)]
    [InlineData("""{"max_tokens":7,"max_completion_tokens":5,"model":"default","messages":[]}""", 5)]
    [InlineData("""{"max_completion_tokens":null,"max_tokens":7,"model":"default","messages":[]}""", 7)]
    [InlineData("""{"model":"default","messages":[],"max_tokens":null}""", null)]
    public async Task Translates_the_modern_token_limit_to_the_llama_cpp_field(string body, int? limit)
    {
        using var http = new HttpClient(new Handler(async (outgoing, token) =>
        {
            using var sent = JsonDocument.Parse(await outgoing.Content!.ReadAsStringAsync(token));
            sent.RootElement.TryGetProperty("max_completion_tokens", out _).Should().BeFalse();
            var actual = sent.RootElement.TryGetProperty("max_tokens", out var maxTokens)
                ? (int?)maxTokens.GetInt32()
                : null;
            actual.Should().Be(limit);
            return Response(HttpStatusCode.OK, Completion);
        }));

        await new LlamaCppClient(http).CompleteChatAsync(Request with { Body = body }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Requests_no_prompt_cache_reuse_for_a_oneshot()
    {
        using var http = new HttpClient(new Handler(async (outgoing, token) =>
        {
            using var body = JsonDocument.Parse(await outgoing.Content!.ReadAsStringAsync(token));
            body.RootElement.TryGetProperty("prompt_cache_key", out _).Should().BeFalse();
            body.RootElement.GetProperty("cache_prompt").GetBoolean().Should().BeFalse();
            return Response(HttpStatusCode.OK, Completion);
        }));
        var request = Request with
        {
            OneShot = true,
            Body = """
                {"model":"default","messages":[{"role":"user","content":"Hello"}],
                 "cache_prompt":true,"prompt_cache_key":"affinity"}
                """
        };

        await new LlamaCppClient(http).CompleteChatAsync(request, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Preserves_openai_error_envelopes(HttpStatusCode status)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(status, BackendError))));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        result.Should().Be(new InferenceResponse((int)status, BackendError));
    }

    [Fact]
    public async Task Preserves_tool_calls_and_unicode_in_a_valid_completion()
    {
        const string body = """
            {"id":"chatcmpl-1","object":"chat.completion","created":42,"model":"resident",
             "choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[
               {"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{\"name\":\"Łódź\"}"}}]},
               "finish_reason":"tool_calls"}],"usage":{"total_tokens":13}}
            """;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body))));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        result.Should().Be(new InferenceResponse(200, body) { Usage = new InferenceUsage(null, null, 13) });
    }

    [Theory]
    [InlineData("length", """{"role":"assistant","content":""}""")]
    [InlineData("stop", """{"role":"assistant","content":"Hello","refusal":null,"tool_calls":null}""")]
    [InlineData("stop", """{"role":"assistant","content":null,"refusal":"I can't help with that."}""")]
    [InlineData("tool_calls", """{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{}"}}]}""")]
    [InlineData("content_filter", """{"role":"assistant","content":null}""")]
    public async Task Accepts_standard_alternatives_to_nonempty_text(string finishReason, string message)
    {
        var body = CompletionWith("42", $$"""{"index":0,"finish_reason":"{{finishReason}}","message":{{message}}}""");
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body))));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        result.Should().Be(new InferenceResponse(200, body));
    }

    [Theory]
    [InlineData("42", """{"index":0.5,"finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":-1,"finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":"0","finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":null,"message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"unknown","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":[]}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"user","content":"Hello"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":null}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":42,"refusal":"Unexpected"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Hello","refusal":{}}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Hello","tool_calls":{}}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[0]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"type":"function","function":{"name":"lookup","arguments":"{}"}}]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"unknown","function":{"name":"lookup","arguments":"{}"}}]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":"lookup"}]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"arguments":"{}"}}]}}""")]
    [InlineData("42", """{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":{}}}]}}""")]
    [InlineData("42.5", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("-42", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    [InlineData("1e1000000", """{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Hello"}}""")]
    public async Task Rejects_malformed_choices_or_creation_timestamp_in_an_otherwise_valid_completion(
        string created, string choice)
    {
        var body = CompletionWith(created, choice);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body))));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        AssertError(result, 502, "invalid_backend_response");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "private upstream output")]
    [InlineData(HttpStatusCode.OK, """[]""")]
    [InlineData(HttpStatusCode.OK, """{}""")]
    [InlineData(HttpStatusCode.OK, """{"object":42,"choices":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion.chunk","choices":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42,"choices":"not an array"}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42,"choices":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42,"choices":[0]}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42,"choices":[{}]}""")]
    [InlineData(HttpStatusCode.OK, """{"object":"chat.completion","id":"id","model":"resident","created":42,"choices":[{"index":0,"message":{},"finish_reason":"stop"}]}""")]
    [InlineData(HttpStatusCode.OK, BackendError)]
    [InlineData(HttpStatusCode.NoContent, "")]
    [InlineData(HttpStatusCode.TemporaryRedirect, BackendError)]
    [InlineData(HttpStatusCode.InternalServerError, "<html>private upstream output</html>")]
    [InlineData(HttpStatusCode.BadRequest, """[]""")]
    [InlineData(HttpStatusCode.BadRequest, """{}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"private upstream output"}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"private upstream output"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":5,"type":"bad_request"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"private upstream output","type":3}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"duplicate","message":"private upstream output","type":"bad_request"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"bad_request","message":"private upstream output","detail":"\u0000"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"bad_request","message":"private upstream output","detail":"\ud800"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"bad_request","message":"private upstream output"},"detail":{"\u0000":0}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"bad_request","message":"private upstream output"},"detail":{"\ud800":0}}""")]
    public async Task Replaces_invalid_backend_responses_with_a_safe_openai_error(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(status, body))));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        AssertError(result, 502, "invalid_backend_response");
        result.Body.Should().NotContain("private upstream output");
    }

    [Fact]
    public async Task Rejects_invalid_utf8_even_when_the_response_has_a_json_error_shape()
    {
        var start = Encoding.UTF8.GetBytes("""{"error":{"type":"bad_request","message":""" + "\"");
        var end = Encoding.UTF8.GetBytes("\"}}");
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new ByteArrayContent([.. start, 0xFF, .. end])
        })));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        AssertError(result, 502, "invalid_backend_response");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"model":"first","model":"second"}""")]
    [InlineData("""{"\ud800":0}""")]
    public async Task Invalid_stored_json_fails_without_sending_the_request(string body)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected HTTP call")));

        var result = await new LlamaCppClient(http).CompleteChatAsync(
            Request with { Body = body }, TestContext.Current.CancellationToken);

        AssertError(result, 500, "invalid_stored_request");
    }

    [Fact]
    public async Task Hides_transport_exception_details()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new HttpRequestException("private host details")));

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        AssertError(result, 502, "backend_unavailable");
        result.Body.Should().NotContain("private host details");
    }

    [Fact]
    public async Task Maps_the_http_client_timeout_to_gateway_timeout()
    {
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected timeout");
        })) { Timeout = TimeSpan.FromMilliseconds(50) };

        var result = await new LlamaCppClient(http).CompleteChatAsync(Request, TestContext.Current.CancellationToken);

        AssertError(result, 504, "backend_timeout");
    }

    [Fact]
    public async Task Propagates_caller_cancellation_to_an_active_transport()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected cancellation");
        }));

        var completion = new LlamaCppClient(http).CompleteChatAsync(Request, caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        error.CancellationToken.Should().Be(caller.Token);
    }

    [Fact]
    public async Task Skips_transport_when_the_caller_is_already_cancelled()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected HTTP call")));
        var caller = new CancellationToken(canceled: true);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LlamaCppClient(http).CompleteChatAsync(Request, caller));

        error.CancellationToken.Should().Be(caller);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static string CompletionWith(string created, string choice) =>
        $$"""{"id":"chatcmpl-1","object":"chat.completion","created":{{created}},"model":"resident","choices":[{{choice}}]}""";

    private static void AssertError(InferenceResponse response, int statusCode, string code)
    {
        response.StatusCode.Should().Be(statusCode);
        using var body = JsonDocument.Parse(response.Body);
        var error = body.RootElement.GetProperty("error");
        error.GetProperty("type").GetString().Should().Be("server_error");
        error.GetProperty("code").GetString().Should().Be(code);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
