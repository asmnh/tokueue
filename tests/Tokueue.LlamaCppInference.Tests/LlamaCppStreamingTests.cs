using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.LlamaCppInference.Tests;

public sealed class LlamaCppStreamingTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly InferenceRequest Request = new(
        new Uri("http://machine.example/proxy/?x=a%26b&autoload=1"), "resident",
        """{"model":"public","messages":[{"role":"user","content":"Hi"}]}""", true);

    private const string Role = """{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}""";
    private const string Content = """{"index":0,"delta":{"content":"Łódź"},"finish_reason":null}""";
    private const string Stop = """{"index":0,"delta":{},"finish_reason":"stop"}""";
    private const string Usage = """{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"extra":"x"}""";
    private const string Done = "data: [DONE]\n\n";
    private const string BackendError = """{"error":{"message":"Backend rejected the request.","type":"invalid_request_error","code":400}}""";

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Context_overflow_is_recognizable_for_HTTP_and_stream_errors(bool stream, bool sse)
    {
        const string overflow = """{"error":{"message":"too long","type":"exceed_context_size_error","code":400}}""";
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(sse
            ? StreamResponse(Frame(overflow))
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(overflow) })));
        var result = stream ? (await Complete(http)).Item1 : await new LlamaCppClient(http).CompleteChatAsync(Request, Cancellation);
        Error(result, 400, "context_length_exceeded");
    }

    [Theory]
    [InlineData("context_length_exceeded", "400")]
    [InlineData("invalid_request_error", "\"context_length_exceeded\"")]
    public async Task Overflow_after_output_is_a_client_error_without_a_successful_summary(string type, string code)
    {
        var error = $$$"""{"error":{"message":"too long","type":"{{{type}}}","code":{{{code}}}}}""";
        using var http = WithStream(Frame(Chunk(Content)) + Frame(error));
        var (result, chunks) = await Complete(http);
        chunks.Should().ContainSingle();
        Error(result, 400, "context_length_exceeded");
        result.Usage.Should().BeNull();
    }

    [Fact]
    public async Task Valid_chunks_arrive_before_the_backend_closes_and_the_result_keeps_only_counts()
    {
        var prelude = "\uFEFF: heartbeat\r\n\r\n" + Frame(Chunk(Role), "\r\n") + Frame(Chunk(Content), "\r");
        var tail = Frame(Chunk(Stop)) + Frame(UsageChunk(Usage)) + Done;
        using var source = new GatedStream(prelude, tail);
        var request = Request with
        {
            Body = """
            {"model":"default","messages":[],"stream":true,"stream_options":{"include_usage":true,"unknown":"ignored"},
             "max_completion_tokens":5,"max_tokens":7,"temperature":0.2,"cache_prompt":true,"prompt_cache_key":"secret"}
            """
        };
        using var http = new HttpClient(new Handler(async (outgoing, token) =>
        {
            outgoing.Method.Should().Be(HttpMethod.Post);
            outgoing.RequestUri!.PathAndQuery.Should().Be("/proxy/v1/chat/completions?x=a%26b&autoload=0");
            outgoing.Headers.Accept.Should().ContainSingle().Which.MediaType.Should().Be("text/event-stream");
            using var payload = JsonDocument.Parse(await outgoing.Content!.ReadAsStringAsync(token));
            JsonElement.DeepEquals(payload.RootElement, JsonDocument.Parse("""
                {"model":"resident","messages":[],"stream":true,"stream_options":{"include_usage":true},
                  "max_tokens":5,"temperature":0.2,"cache_prompt":false}
                """).RootElement).Should().BeTrue();
            return StreamResponse(source);
        }));
        var chunks = new List<InferenceStreamChunk>();
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new LlamaCppClient(http).StreamChatAsync(request, (chunk, _) =>
        {
            chunks.Add(chunk);
            if (chunk.HasOutput)
            {
                output.TrySetResult();
            }
            return ValueTask.CompletedTask;
        }, Cancellation);
        await output.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        operation.IsCompleted.Should().BeFalse();
        source.Proceed.TrySetResult();

        var outcome = await operation.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

        chunks.Select(chunk => chunk.HasOutput).Should().Equal(false, true, false, false);
        chunks.Select(chunk => chunk.Body).Should().Equal(Chunk(Role), Chunk(Content), Chunk(Stop), UsageChunk(Usage));
        outcome.Should().Be(new InferenceResponse(200,
            """{"object":"chat.completion.stream","chunk_count":4,"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""") { Usage = new InferenceUsage(10, 2, 12) });
        source.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Preserves_tool_fragments_multiple_choices_and_multiline_framing()
    {
        const string toolStart = """{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call","type":"function","function":{"name":"lookup","arguments":""}}]},"finish_reason":null}""";
        const string toolNext = """{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"name\":\"Łódź\"}"}}]},"finish_reason":null}""";
        const string finishTool = """{"index":0,"delta":{},"finish_reason":"tool_calls"}""";
        const string reason = """{"index":1,"delta":{"reasoning_content":"think"},"finish_reason":null}""";
        const string refusal = """{"index":1,"delta":{"refusal":"No."},"finish_reason":null}""";
        const string finishOther = """{"index":1,"delta":{},"finish_reason":"content_filter"}""";
        var wire = "id: 42\n" + Frame(Chunk(toolStart)) + "event: message\n" +
            Frame(Chunk(toolNext + ",\n" + reason)) + Frame(Chunk(refusal)) + Frame(Chunk(finishTool + "," + finishOther)) + Done;
        using var http = WithStream(wire);

        var (outcome, chunks) = await Complete(http, Request with { Body = """{"messages":[],"n":2}""" });

        outcome.Should().Be(new InferenceResponse(200, """{"object":"chat.completion.stream","chunk_count":4}"""));
        chunks.Select(chunk => chunk.HasOutput).Should().Equal(true, true, true, false);
        chunks[1].Body.Should().NotContain("\n");
        using var received = JsonDocument.Parse(chunks[1].Body);
        JsonElement.DeepEquals(received.RootElement, JsonDocument.Parse(Chunk(toolNext + "," + reason)).RootElement)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(3, 39)]
    [InlineData(4, 40)]
    public async Task Pinned_per_choice_usage_becomes_one_terminal_event_and_summary(long lastCompletion, long total)
    {
        var firstUsage = UsageChunk(TokenCounts(33, 3, 36));
        var lastUsage = UsageChunk(TokenCounts(33, lastCompletion, 33 + lastCompletion));
        using var http = WithStream(Frame(Chunk(Stop)) + Frame(firstUsage) +
            Frame(Chunk(ChoiceAt(Stop, 1))) + Frame(lastUsage) + Done);

        var request = Request with { Body = """{"messages":[],"n":2,"stream_options":{"include_usage":true}}""" };
        var (result, chunks) = await Complete(http, request);

        var expectedUsage = TokenCounts(33, 3 + lastCompletion, total);
        result.Should().Be(new InferenceResponse(200,
            $$$"""{"object":"chat.completion.stream","chunk_count":3,"usage":{{{expectedUsage}}}}""") { Usage = new InferenceUsage(33, 3 + lastCompletion, total) });
        chunks.Take(2).Select(chunk => chunk.Body).Should().Equal(Chunk(Stop), Chunk(ChoiceAt(Stop, 1)));
        chunks.Count.Should().Be(3);
        chunks.Last().HasOutput.Should().BeFalse();
        using var usage = JsonDocument.Parse(chunks.Last().Body);
        usage.RootElement.GetProperty("choices").GetArrayLength().Should().Be(0);
        usage.RootElement.GetProperty("usage").GetRawText().Should().Be(expectedUsage);
    }

    [Fact]
    public async Task A_single_standard_usage_frame_after_all_choices_is_the_whole_request_total()
    {
        const string usageWithDetails = """{"prompt_tokens":33,"completion_tokens":7,"total_tokens":40,"prompt_tokens_details":{"cached_tokens":9}}""";
        var usageChunk = UsageChunk(usageWithDetails);
        using var http = WithStream(Frame(Chunk(Stop + "," + ChoiceAt(Stop, 1))) + Frame(usageChunk) + Done);

        var (result, chunks) = await Complete(http, Request with { Body = """{"messages":[],"n":2}""" });

        result.Should().Be(new InferenceResponse(200,
            """{"object":"chat.completion.stream","chunk_count":2,"usage":{"prompt_tokens":33,"completion_tokens":7,"total_tokens":40}}""") { Usage = new InferenceUsage(33, 7, 40) });
        chunks.Last().Body.Should().Be(usageChunk);
    }

    [Theory]
    [InlineData("only early")]
    [InlineData("different prompt")]
    [InlineData("inconsistent totals")]
    [InlineData("not adjacent")]
    [InlineData("extra")]
    [InlineData("combined overflow")]
    public async Task Ambiguous_usage_omits_wire_and_durable_totals(string scenario)
    {
        var finishZero = Frame(Chunk(Stop));
        var finishOne = Frame(Chunk(ChoiceAt(Stop, 1)));
        var first = Frame(UsageChunk(TokenCounts(33, 3, 36)));
        var second = Frame(UsageChunk(TokenCounts(33, 4, 37)));
        var wire = scenario switch
        {
            "only early" => finishZero + first + finishOne,
            "different prompt" => finishZero + first + finishOne + Frame(UsageChunk(TokenCounts(34, 4, 38))),
            "inconsistent totals" => finishZero + first + finishOne + Frame(UsageChunk(TokenCounts(33, 4, 99))),
            "not adjacent" => finishZero + finishOne + first + second,
            "extra" => finishZero + first + finishOne + second + second,
            "combined overflow" => finishZero + Frame(UsageChunk(TokenCounts(33, long.MaxValue - 33, long.MaxValue))) +
                finishOne + second,
            _ => throw new InvalidOperationException("Unknown test case")
        };
        using var http = WithStream(wire + Done);

        var (result, chunks) = await Complete(http, Request with { Body = """{"messages":[],"n":2}""" });

        result.IsSuccess.Should().BeTrue();
        chunks.Select(chunk => chunk.Body).Should().Equal(Chunk(Stop), Chunk(ChoiceAt(Stop, 1)));
        using var summary = JsonDocument.Parse(result.Body);
        summary.RootElement.TryGetProperty("usage", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Usage_is_not_released_before_verified_DONE()
    {
        using var http = WithStream(Frame(Chunk(Stop)) + Frame(UsageChunk(Usage)) + Frame(BackendError));

        var (result, chunks) = await Complete(http);

        result.Should().Be(new InferenceResponse(400, BackendError));
        chunks.Should().ContainSingle().Which.Body.Should().Be(Chunk(Stop));
    }

    [Fact]
    public async Task Ambiguous_usage_attached_to_a_choice_is_removed_without_losing_the_choice()
    {
        var combined = Chunk(Stop)[..^1] + ",\"usage\":" + Usage + "}";
        using var http = WithStream(Frame(combined) + Done);

        var (result, chunks) = await Complete(http);

        result.Should().Be(new InferenceResponse(200, """{"object":"chat.completion.stream","chunk_count":1}"""));
        chunks.Should().ContainSingle().Which.Body.Should().Be(Chunk(Stop));
    }

    [Theory]
    [InlineData("""{"messages":[],"n":2}""", 0, "backend_stream_incomplete", 1)]
    [InlineData("""{"messages":[],"n":2}""", 2, "invalid_backend_response", 0)]
    [InlineData("""{"messages":[]}""", 1, "invalid_backend_response", 0)]
    [InlineData("""{"messages":[],"n":null}""", 0, null, 1)]
    public async Task DONE_requires_exactly_the_requested_contiguous_choice_indices(
        string requestBody, int index, string? error, int observed)
    {
        using var http = WithStream(Frame(Chunk(ChoiceAt(Stop, index))) + Done);

        var (response, chunks) = await Complete(http, Request with { Body = requestBody });

        chunks.Count.Should().Be(observed);
        if (error is null)
        {
            response.IsSuccess.Should().BeTrue();
        }
        else
        {
            Error(response, 502, error);
        }
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("129", true)]
    [InlineData("1.5", false)]
    [InlineData("\"two\"", true)]
    public async Task Backend_validation_error_is_preserved_when_the_choice_count_is_invalid(string option, bool sse)
    {
        using var http = new HttpClient(new Handler(async (outgoing, token) =>
        {
            using var payload = JsonDocument.Parse(await outgoing.Content!.ReadAsStringAsync(token));
            payload.RootElement.GetProperty("n").GetRawText().Should().Be(option);
            if (sse)
            {
                return StreamResponse(Frame(BackendError));
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(BackendError, Encoding.UTF8, "application/json")
            };
        }));
        var request = Request with { Body = $$$"""{"messages":[],"n":{{{option}}}}""" };

        var (response, chunks) = await Complete(http, request);

        response.Should().Be(new InferenceResponse(400, BackendError));
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Out_of_range_choice_count_returns_an_explicit_request_error_before_streaming()
    {
        using var http = WithStream(Frame(Chunk(Stop)) + Done);
        var request = Request with { Body = """{"messages":[],"n":129}""" };

        var (response, chunks) = await Complete(http, request);

        Error(response, 400, "invalid_request");
        using var body = JsonDocument.Parse(response.Body);
        body.RootElement.GetProperty("error").GetProperty("param").GetString().Should().Be("n");
        chunks.Should().BeEmpty();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("1", null)]
    [InlineData("null", null)]
    public async Task Only_a_boolean_include_usage_option_is_forwarded(string option, bool? expected)
    {
        var request = Request with { Body = $$$"""{"messages":[],"stream_options":{"include_usage":{{{option}}}}}""" };
        using var http = new HttpClient(new Handler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            var present = body.RootElement.TryGetProperty("stream_options", out var options);
            present.Should().Be(expected.HasValue);
            if (present)
            {
                options.GetProperty("include_usage").GetBoolean().Should().Be(expected!.Value);
            }
            return StreamResponse(Frame(Chunk(Stop)) + Done);
        }));

        var (result, _) = await Complete(http, request);
        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, BackendError, 400, BackendError)]
    [InlineData(HttpStatusCode.TooManyRequests, BackendError, 429, BackendError)]
    [InlineData(HttpStatusCode.BadGateway, "<html>private proxy</html>", 502, null)]
    [InlineData(HttpStatusCode.TemporaryRedirect, BackendError, 502, null)]
    public async Task HTTP_error_is_returned_before_any_chunk(HttpStatusCode status, string body, int expected, string? exact)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        })));

        var (result, chunks) = await Complete(http);

        chunks.Should().BeEmpty();
        if (exact is null)
        {
            Error(result, expected, "invalid_backend_response");
        }
        else
        {
            result.Should().Be(new InferenceResponse(expected, exact));
        }
    }

    [Fact]
    public async Task An_invalid_error_field_is_not_forwarded_as_a_completion_chunk()
    {
        using var http = WithStream(Frame(Chunk(Stop)[..^1] + ",\"error\":{}}") + Done);

        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Wrong_success_content_type_is_rejected_without_emitting_data()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Frame(Chunk(Stop)) + Done, Encoding.UTF8, "text/plain")
        })));

        var (result, chunks) = await Complete(http);
        Error(result, 502, "invalid_backend_response");
        chunks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, BackendError, 400)]
    [InlineData(true, BackendError, 400)]
    [InlineData(true, """{"error":{"message":"backend failed","type":"server_error"}}""", 502)]
    [InlineData(false, """{"error":{"message":"overloaded","type":"server_error","code":503}}""", 503)]
    public async Task Backend_error_frames_are_terminal_and_are_never_passed_to_the_chunk_sink(bool starts, string body, int status)
    {
        using var http = WithStream((starts ? Frame(Chunk(Content)) : "") + Frame(body) + Done);
        var (result, chunks) = await Complete(http);

        chunks.Count.Should().Be(starts ? 1 : 0);
        result.Should().Be(new InferenceResponse(status, body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Escaped_NUL_in_transient_chunk_values_and_names_remains_valid_JSON(bool multiline)
    {
        const string choice = """
            {"index":0,"delta":{"content":"before\u0000after","tool_calls":[{"index":0,"function":{"arguments":"x\u0000y"}}],
            "extension":[{"\u0000":"z\u0000"}]},"finish_reason":null}
            """;
        var firstChunk = Chunk(multiline ? choice : choice.Replace("\n", "", StringComparison.Ordinal));
        using var http = WithStream(Frame(firstChunk) + Frame(Chunk(Stop)) + Done);

        var (result, chunks) = await Complete(http);

        result.Should().Be(new InferenceResponse(200, """{"object":"chat.completion.stream","chunk_count":2}"""));
        chunks.Count.Should().Be(2);
        chunks[0].HasOutput.Should().BeTrue();
        chunks[0].Body.Should().NotContain("\0").And.NotContain("\n");
        using var chunk = JsonDocument.Parse(chunks[0].Body);
        var delta = chunk.RootElement.GetProperty("choices")[0].GetProperty("delta");
        delta.GetProperty("content").GetString().Should().Be("before\0after");
        delta.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString().Should().Be("x\0y");
        delta.GetProperty("extension")[0].GetProperty("\0").GetString().Should().Be("z\0");
    }

    [Theory]
    [InlineData(false, """{"error":{"message":"private\u0000payload","type":"server_error"}}""")]
    [InlineData(true, """{"error":{"message":"private payload","type":"server_error","details":[{"private\u0000name":"value"}]}}""")]
    [InlineData(true, """{"error":{"message":"private payload","type":"server_error"},"details":{"private\uD800":"value"}}""")]
    [InlineData(false, """{"error":{"message":"private payload","type":"server_error"},"details":[{"name":"private\uDC00"}]}""")]
    public async Task Unstorable_provider_errors_are_replaced_without_contaminating_previous_chunks(bool starts, string error)
    {
        using var http = WithStream((starts ? Frame(Chunk(Content)) : "") + Frame(error) + Done);

        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        result.Body.Should().NotContain("private");
        chunks.Count.Should().Be(starts ? 1 : 0);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData(Done, 0)]
    [InlineData("data: [DONE]\n", 0)]
    [InlineData(":comment\n\n", 0)]
    [InlineData("data: ", 0)]
    [InlineData("STEP", 1)]
    [InlineData("STEP_DANGLING_DONE", 1)]
    [InlineData("INCOMPLETE_CHOICE", 1)]
    public async Task EOF_or_DONE_without_finished_choices_is_not_success(string body, int expectedChunks)
    {
        var wire = body switch
        {
            "STEP" => Frame(Chunk(Stop)),
            "STEP_DANGLING_DONE" => Frame(Chunk(Stop)) + "data: [DONE]\n",
            "INCOMPLETE_CHOICE" => Frame(Chunk(Content)) + Done,
            _ => body
        };
        using var http = WithStream(wire);

        var (result, chunks) = await Complete(http);

        Error(result, 502, "backend_stream_incomplete");
        chunks.Count.Should().Be(expectedChunks);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"object":"chat.completion","id":"id","created":42,"model":"resident","choices":[]}""")]
    [InlineData("""{"object":"chat.completion.chunk","id":"","created":42,"model":"resident","choices":[]}""")]
    [InlineData("""{"object":"chat.completion.chunk","id":"id","created":4.2,"model":"resident","choices":[]}""")]
    [InlineData("""{"object":"chat.completion.chunk","id":"id","created":42,"model":"resident","choices":[]}""")]
    public async Task Invalid_initial_envelope_never_opens_the_stream(string body)
    {
        using var http = WithStream(Frame(body) + Done);

        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"index":-1,"delta":{},"finish_reason":null}""")]
    [InlineData("""{"index":0.5,"delta":{},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":null,"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{},"finish_reason":"unknown"}""")]
    [InlineData("""{"index":0,"delta":{}}""")]
    [InlineData("""{"index":0,"delta":{"role":"user"},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"content":42},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"reasoning_content":{}},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"tool_calls":{}},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"tool_calls":[{"index":-1}]},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":{}}}]},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"tool_calls":[{"index":0,"type":"unknown"}]},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"content":"\uD800"},"finish_reason":null}""")]
    [InlineData("{\"index\":0,\"delta\":{\"content\":\"\0\"},\"finish_reason\":null}")]
    [InlineData("""{"index":0,"delta":{"extension":[{"\uD800":"x"}]},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{"extension":[{"x":"\uDC00"}]},"finish_reason":null}""")]
    [InlineData("""{"index":0,"delta":{},"finish_reason":null,"index":0}""")]
    public async Task A_malformed_choice_terminates_after_prior_valid_chunks(string malformedChoice)
    {
        using var http = WithStream(Frame(Chunk(Content)) + Frame(Chunk(malformedChoice)) + Done);

        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().ContainSingle().Which.Body.Should().Be(Chunk(Content));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":1,"completion_tokens":2}""")]
    [InlineData("""{"prompt_tokens":1,"completion_tokens":2,"total_tokens":-1}""")]
    [InlineData("""{"prompt_tokens":1,"completion_tokens":2,"total_tokens":2.5}""")]
    [InlineData("null")]
    public async Task Usage_only_frames_require_valid_standard_counters(string usage)
    {
        using var http = WithStream(Frame(Chunk(Stop)) + Frame(UsageChunk(usage)) + Done);
        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().ContainSingle();
    }

    [Fact]
    public async Task Finished_or_duplicate_choice_cannot_be_reported_twice()
    {
        using var repeat = WithStream(Frame(Chunk(Stop)) + Frame(Chunk(Content)) + Done);
        using var duplicate = WithStream(Frame(Chunk(Content + "," + Content)) + Done);
        var (repeated, first) = await Complete(repeat);
        var (duplicated, second) = await Complete(duplicate);

        Error(repeated, 502, "invalid_backend_response");
        first.Should().ContainSingle();
        Error(duplicated, 502, "invalid_backend_response");
        second.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bounds_long_lines_and_multiline_events_without_consuming_the_rest(bool singleLine)
    {
        var wire = singleLine ? "data: " + new string('a', 1_048_577) : string.Concat(Enumerable.Repeat("data: " + new string('a', 1024) + "\n", 1100));
        using var http = WithStream(wire + "\n" + Done);
        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Active_generation_can_outlast_the_HttpClient_header_timeout()
    {
        using var source = new GatedStream(Frame(Chunk(Content)), Frame(Chunk(Stop)) + Done)
        {
            FragmentSize = 4096,
            ReadDelay = TimeSpan.FromMilliseconds(150)
        };
        source.Proceed.TrySetResult();
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))))
        {
            Timeout = TimeSpan.FromMilliseconds(250)
        };

        var (completed, chunks) = await Complete(http);

        completed.IsSuccess.Should().BeTrue();
        chunks.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_new_completion_id_cannot_be_joined_to_an_existing_stream()
    {
        var other = Chunk(Stop).Replace("chatcmpl-1", "other", StringComparison.Ordinal);
        using var http = WithStream(Frame(Chunk(Content)) + Frame(other) + Done);
        var (result, chunks) = await Complete(http);
        Error(result, 502, "invalid_backend_response");
        chunks.Should().ContainSingle();
    }

    [Fact]
    public async Task An_oversized_HTTP_error_is_bounded_even_though_the_request_uses_unbuffered_headers()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(BackendError, Encoding.UTF8, "application/json")
        }))) { MaxResponseContentBufferSize = 10 };

        var (result, chunks) = await Complete(http);
        Error(result, 502, "invalid_backend_response");
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalid_UTF8_in_a_later_event_preserves_an_earlier_event_in_the_same_read()
    {
        byte[] wire = [.. Encoding.UTF8.GetBytes(Frame(Chunk(Content)) + "data: "), 0xff, (byte)'\n', (byte)'\n'];
        using var source = new MemoryStream(wire);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))));

        var (result, chunks) = await Complete(http);

        Error(result, 502, "invalid_backend_response");
        chunks.Should().ContainSingle();
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    public async Task Invalid_stored_requests_do_not_contact_the_backend(string body)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected transport")));
        var (result, chunks) = await Complete(http, Request with { Body = body });

        Error(result, 500, "invalid_stored_request");
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Header_transport_errors_have_a_safe_envelope()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new HttpRequestException("private host")));
        var (result, chunks) = await Complete(http);

        Error(result, 502, "backend_unavailable");
        chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_transport_failure_is_distinct_from_an_invalid_event()
    {
        using var source = new GatedStream(Frame(Chunk(Content)), "") { TailFailure = new IOException("private network error") };
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))));
        source.Proceed.TrySetResult();

        var (result, chunks) = await Complete(http);

        Error(result, 502, "backend_unavailable");
        chunks.Should().ContainSingle();
        source.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task The_HttpClient_header_timeout_is_preserved()
    {
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected timeout");
        })) { Timeout = TimeSpan.FromMilliseconds(50) };

        var (result, chunks) = await Complete(http);

        Error(result, 504, "backend_timeout");
        chunks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_and_caller_cancellation_after_a_chunk_dispose_the_backend(bool callerCancels)
    {
        using var source = new GatedStream(Frame(Chunk(Content)), Frame(Chunk(Stop)) + Done);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))))
        {
            Timeout = callerCancels ? TimeSpan.FromSeconds(8) : TimeSpan.FromMilliseconds(100)
        };
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var operation = new LlamaCppClient(http).StreamChatAsync(Request, (_, _) =>
        {
            if (callerCancels)
            {
                caller.Cancel();
            }
            return ValueTask.CompletedTask;
        }, caller.Token);

        if (callerCancels)
        {
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            exception.CancellationToken.Should().Be(caller.Token);
        }
        else
        {
            Error(await operation.WaitAsync(TimeSpan.FromSeconds(5), Cancellation), 504, "backend_timeout");
        }

        source.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Downstream_backpressure_does_not_consume_backend_idle_timeout_or_buffer_more_events()
    {
        using var source = new GatedStream(Frame(Chunk(Content)), Frame(Chunk(Stop)) + Done);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))))
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };
        var chunks = 0;
        var operation = new LlamaCppClient(http).StreamChatAsync(Request, async (_, token) =>
        {
            if (Interlocked.Increment(ref chunks) == 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(180), token);
                source.WaitingForTail.Should().BeFalse();
                source.Proceed.TrySetResult();
            }
        }, Cancellation);

        (await operation.WaitAsync(TimeSpan.FromSeconds(5), Cancellation)).IsSuccess.Should().BeTrue();
        chunks.Should().Be(2);
        source.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Downstream_failure_propagates_and_disposes_the_backend()
    {
        using var source = new GatedStream(Frame(Chunk(Content)), Frame(Chunk(Stop)) + Done);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(StreamResponse(source))));
        var failure = new IOException("downstream");
        var exception = await Assert.ThrowsAsync<IOException>(() => new LlamaCppClient(http)
            .StreamChatAsync(Request, (_, _) => ValueTask.FromException(failure), Cancellation));

        exception.Should().BeSameAs(failure);
        source.Disposed.Should().BeTrue();
        source.WaitingForTail.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_before_dispatch_skips_transport()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected transport")));
        var token = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LlamaCppClient(http)
            .StreamChatAsync(Request, (_, _) => ValueTask.CompletedTask, token));

        error.CancellationToken.Should().Be(token);
    }

    private static async Task<(InferenceResponse Result, List<InferenceStreamChunk> Chunks)> Complete(
        HttpClient http, InferenceRequest? request = null)
    {
        var chunks = new List<InferenceStreamChunk>();
        var result = await new LlamaCppClient(http).StreamChatAsync(request ?? Request, (chunk, _) =>
        {
            chunks.Add(chunk);
            return ValueTask.CompletedTask;
        }, Cancellation);
        return (result, chunks);
    }

    private static string Chunk(string choices) =>
        $$$"""{"id":"chatcmpl-1","object":"chat.completion.chunk","created":42,"model":"resident","choices":[{{{choices}}}]}""";

    private static string ChoiceAt(string choice, int index) =>
        choice.Replace("index\":0", $"index\":{index}", StringComparison.Ordinal);

    private static string TokenCounts(long prompt, long completion, long total) =>
        $$$"""{"prompt_tokens":{{{prompt}}},"completion_tokens":{{{completion}}},"total_tokens":{{{total}}}}""";

    private static string UsageChunk(string usage) =>
        $$$"""{"id":"chatcmpl-1","object":"chat.completion.chunk","created":43,"model":"resident","choices":[],"usage":{{{usage}}}}""";

    private static string Frame(string data, string newline = "\n") =>
        string.Join(newline, data.Split('\n').Select(line => $"data: {line}")) + newline + newline;

    private static HttpClient WithStream(string body) =>
        new(new Handler((_, _) => Task.FromResult(StreamResponse(body))));

    private static HttpResponseMessage StreamResponse(string body) =>
        StreamResponse(new MemoryStream(Encoding.UTF8.GetBytes(body)));

    private static HttpResponseMessage StreamResponse(Stream body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentType = new("text/event-stream") { CharSet = "utf-8" };
        return response;
    }

    private static void Error(InferenceResponse response, int status, string code)
    {
        response.StatusCode.Should().Be(status);
        using var body = JsonDocument.Parse(response.Body);
        body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class GatedStream(string initial, string final) : MemoryStream(Encoding.UTF8.GetBytes(initial))
    {
        private readonly MemoryStream remaining = new(Encoding.UTF8.GetBytes(final));

        public TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public bool WaitingForTail { get; private set; }
        public IOException? TailFailure { get; init; }
        public int FragmentSize { get; init; } = 3;
        public TimeSpan ReadDelay { get; init; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ReadDelay != TimeSpan.Zero)
            {
                await Task.Delay(ReadDelay, cancellationToken);
            }
            var fragment = buffer[..Math.Min(FragmentSize, buffer.Length)];
            var startBytes = await base.ReadAsync(fragment, cancellationToken);
            if (startBytes != 0)
            {
                return startBytes;
            }
            WaitingForTail = true;
            await Proceed.Task.WaitAsync(cancellationToken);
            if (TailFailure is { } problem)
            {
                throw problem;
            }
            return await remaining.ReadAsync(fragment, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing)
            {
                remaining.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
