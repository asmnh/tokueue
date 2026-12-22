using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tokueue.InferenceClient;

namespace Tokueue.LlamaCppInference;

public sealed partial class LlamaCppClient
{
    private const int MaxStreamChoices = 128;

    private static readonly JsonSerializerOptions StreamSummaryOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<InferenceResponse> StreamChatAsync(InferenceRequest request,
        Func<InferenceStreamChunk, CancellationToken, ValueTask> onChunk, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var outgoing = CreateChatRequest(request, streaming: true, out var choiceCount);
        if (outgoing is null)
        {
            return InvalidStoredRequest();
        }

        outgoing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var completion = new StreamCompletion(choiceCount);
        HttpResponseMessage? response = null;
        try
        {
            BoundedSseReader? reader = null;
            while (true)
            {
                InferenceStreamChunk? chunk;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader is null)
                    {
                        response = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                        if (!response.IsSuccessStatusCode)
                        {
                            return await ReadHttpFailureAsync(response, cancellationToken);
                        }

                        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return InvalidBackendResponse();
                        }

                        using var opening = ReadDeadline(client.Timeout, cancellationToken);
                        var body = await response.Content.ReadAsStreamAsync(opening.Token);
                        reader = new BoundedSseReader(body, client.Timeout);
                    }

                    var frame = await reader.ReadAsync(cancellationToken);
                    if (frame is null)
                    {
                        return IncompleteStream();
                    }
                    if (frame == "[DONE]")
                    {
                        break;
                    }

                    using var bodyDocument = JsonDocument.Parse(frame, JsonOptions);
                    var root = bodyDocument.RootElement;
                    JsonElement errorBody = default;
                    var isError = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out errorBody);
                    if (!HasValidText(root, allowNul: !isError))
                    {
                        return InvalidBackendResponse();
                    }

                    // SSE can spread a JSON value across data lines. The downstream frame carries one compact line.
                    var json = frame.Contains('\n') ? JsonSerializer.Serialize(root) : frame;
                    if (isError)
                    {
                        if (!IsError(root))
                        {
                            return InvalidBackendResponse();
                        }

                        var status = TryReadInt64(errorBody, "code", out var code) && code is >= 400 and < 600 ? (int)code : 502;
                        return BackendFailure(errorBody, status, json);
                    }

                    if (choiceCount is null)
                    {
                        return InferenceResponse.Error(400, "invalid_request",
                            $"Streaming requests require n between 1 and {MaxStreamChoices}.", "n");
                    }

                    chunk = completion.ReadChunk(root, json);
                }
                catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidDataException or InvalidOperationException ||
                    error is HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
                {
                    return InvalidBackendResponse();
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return InferenceResponse.Error(504, "backend_timeout", "The inference backend timed out.");
                }
                catch (Exception error) when (error is HttpRequestException or IOException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return InferenceResponse.Error(502, "backend_unavailable", "Could not reach the inference backend.");
                }

                // Downstream backpressure and failures belong to the caller, outside the backend error handling.
                cancellationToken.ThrowIfCancellationRequested();
                if (chunk is not null)
                {
                    await onChunk(chunk, cancellationToken);
                }
            }

            var (outcome, usage) = completion.Finish();
            cancellationToken.ThrowIfCancellationRequested();
            if (usage is not null)
            {
                await onChunk(usage, cancellationToken);
            }
            return outcome;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<InferenceResponse> ReadHttpFailureAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var deadline = ReadDeadline(client.Timeout, cancellationToken);
        await response.Content.LoadIntoBufferAsync(client.MaxResponseContentBufferSize, deadline.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadResponse((int)response.StatusCode, bytes);
    }

    private static CancellationTokenSource ReadDeadline(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        return deadline;
    }

    private static InferenceResponse IncompleteStream() =>
        InferenceResponse.Error(502, "backend_stream_incomplete", "The inference backend closed an incomplete stream.");

    private static bool TryReadInt64(JsonElement element, string property, out long value)
    {
        value = 0;
        return element.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt64(out value);
    }

    private static int? ReadExpectedChoices(JsonElement body)
    {
        if (!NonNullProperty(body, "n", out var n))
        {
            return 1;
        }

        // Send invalid values as provided so llama.cpp can return its usual request error.
        return n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var count) &&
            count is >= 1 and <= MaxStreamChoices ? count : null;
    }

    private sealed class StreamCompletion(int? choiceCount)
    {
        private readonly Dictionary<int, bool> choices = [];
        private long chunkCount;
        private string? id;
        private double? decodeTokensPerSecond;
        private readonly UsageFrames usage = new();
        private bool previousChunkFinishedOneChoice;

        private bool AllChoicesFinished =>
            choices.Count == choiceCount && choices.Values.All(finished => finished);

        public InferenceStreamChunk? ReadChunk(JsonElement body, string json)
        {
            if (choiceCount is null || body.ValueKind != JsonValueKind.Object ||
                ReadString(body, "object") != "chat.completion.chunk" ||
                ReadString(body, "id") is not { Length: > 0 } chunkId || (id is not null && id != chunkId) ||
                ReadString(body, "model") is not { Length: > 0 } ||
                !TryReadInt64(body, "created", out var created) || created < 0 ||
                !body.TryGetProperty("choices", out var chunkChoices) || chunkChoices.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException();
            }

            id = chunkId;
            body.TryGetProperty("usage", out var usageValue);
            var reportedUsage = usageValue.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? (TokenUsage?)null
                : ReadUsage(usageValue);
            var choiceCountInChunk = chunkChoices.GetArrayLength();
            if (choiceCountInChunk == 0 && reportedUsage is null)
            {
                throw new InvalidDataException();
            }

            var followsChoiceFinish = previousChunkFinishedOneChoice;
            previousChunkFinishedOneChoice = false;
            var indices = new HashSet<int>();
            var hasOutput = false;
            foreach (var choice in chunkChoices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object ||
                    !TryReadInt64(choice, "index", out var index) || index < 0 || index >= choiceCount.Value ||
                    !indices.Add((int)index) || choices.GetValueOrDefault((int)index) ||
                    !choice.TryGetProperty("finish_reason", out var finish) || !IsFinishReason(finish) ||
                    !choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException();
                }
                hasOutput |= ReadDelta(delta);
                var finished = finish.ValueKind == JsonValueKind.String;
                choices[(int)index] = finished;
                previousChunkFinishedOneChoice = choiceCountInChunk == 1 && finished;
            }

            if (choiceCount == 1 && AllChoicesFinished)
            {
                decodeTokensPerSecond ??= ReadDecodeRate(body);
            }

            if (reportedUsage is { } counters)
            {
                var usageOnly = choiceCountInChunk == 0;
                usage.Observe(counters, usageOnly ? json : null, followsChoiceFinish, AllChoicesFinished);
                if (usageOnly)
                {
                    return null;
                }
                json = WriteChunkUsage(body, null);
            }

            chunkCount++;
            return new InferenceStreamChunk(json, hasOutput);
        }

        public (InferenceResponse Response, InferenceStreamChunk? Usage) Finish()
        {
            if (!AllChoicesFinished)
            {
                return (IncompleteStream(), null);
            }

            var (usageJson, counters) = usage.Finish(choiceCount.GetValueOrDefault());
            var usageChunk = usageJson is null ? null : new InferenceStreamChunk(usageJson, HasOutput: false);
            var count = usageChunk is null ? chunkCount : chunkCount + 1;
            return (new InferenceResponse(200, JsonSerializer.Serialize(
                new { @object = "chat.completion.stream", chunk_count = count, usage = counters }, StreamSummaryOptions))
                {
                    Usage = counters is { } known ? new InferenceUsage(known.PromptTokens, known.CompletionTokens, known.TotalTokens) : null,
                    DecodeTokensPerSecond = decodeTokensPerSecond
                }, usageChunk);
        }

        private static bool IsFinishReason(JsonElement finish) =>
            finish.ValueKind == JsonValueKind.Null ||
            (finish.ValueKind == JsonValueKind.String && finish.GetString() is "stop" or "length" or "tool_calls" or "content_filter");

        private static bool ReadDelta(JsonElement delta)
        {
            delta.TryGetProperty("role", out var role);
            delta.TryGetProperty("tool_calls", out var calls);
            if (!IsOptionalText(role) || role.ValueKind == JsonValueKind.String && role.GetString() != "assistant" ||
                calls.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
            {
                throw new InvalidDataException();
            }

            var hasOutput = ReadTextFragment(delta, "content") |
                ReadTextFragment(delta, "refusal") | ReadTextFragment(delta, "reasoning_content");
            if (calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    hasOutput |= ReadToolFragment(call);
                }
            }
            return hasOutput;
        }

        private static bool ReadToolFragment(JsonElement call)
        {
            if (call.ValueKind != JsonValueKind.Object ||
                !TryReadInt64(call, "index", out var index) || index < 0 || index > int.MaxValue)
            {
                throw new InvalidDataException();
            }

            call.TryGetProperty("type", out var type);
            call.TryGetProperty("id", out var idValue);
            call.TryGetProperty("function", out var function);
            if (!IsOptionalText(type) || type.ValueKind == JsonValueKind.String && type.GetString() != "function" ||
                !IsOptionalText(idValue) ||
                function.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            {
                throw new InvalidDataException();
            }
            return function.ValueKind == JsonValueKind.Object &&
                (ReadTextFragment(function, "name") | ReadTextFragment(function, "arguments"));
        }

        private static bool ReadTextFragment(JsonElement element, string property)
        {
            element.TryGetProperty(property, out var text);
            if (!IsOptionalText(text))
            {
                throw new InvalidDataException();
            }
            return text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0;
        }

        private static TokenUsage ReadUsage(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object ||
                !TryReadInt64(usage, "prompt_tokens", out var prompt) || prompt < 0 ||
                !TryReadInt64(usage, "completion_tokens", out var completion) || completion < 0 ||
                !TryReadInt64(usage, "total_tokens", out var total) || total < 0)
            {
                throw new InvalidDataException();
            }

            return new TokenUsage(prompt, completion, total);
        }
    }

    private static string WriteChunkUsage(JsonElement body, TokenUsage? usage)
    {
        var fields = body.EnumerateObject().Where(field => field.Name != "usage")
            .ToDictionary(field => field.Name, field => (object)field.Value, StringComparer.Ordinal);
        if (usage is { } counters)
        {
            fields.Add("usage", counters);
        }
        return JsonSerializer.Serialize(fields);
    }

    private readonly record struct TokenUsage(
        [property: JsonPropertyName("prompt_tokens")] long PromptTokens,
        [property: JsonPropertyName("completion_tokens")] long CompletionTokens,
        [property: JsonPropertyName("total_tokens")] long TotalTokens)
    {
        public bool HasConsistentTotal() => TotalTokens - PromptTokens == CompletionTokens;
    }

    private sealed class UsageFrames
    {
        private TokenUsage? first;
        private string? lastJson;
        private long count;
        private long completions;
        private bool consistent = true;
        private bool perChoice = true;
        private bool arrivedAfterFinishes;

        public void Observe(TokenUsage usage, string? json, bool followsChoiceFinish, bool allChoicesFinished)
        {
            first ??= usage;
            lastJson = json;
            count++;
            arrivedAfterFinishes = allChoicesFinished;
            consistent &= json is not null && usage.HasConsistentTotal();

            // Pinned llama.cpp emits usage immediately after each single-choice finish. All those frames
            // report the shared prompt again, and each counts only that choice's completion tokens.
            if (followsChoiceFinish && usage.PromptTokens == first.Value.PromptTokens &&
                usage.CompletionTokens <= long.MaxValue - completions)
            {
                completions += usage.CompletionTokens;
            }
            else
            {
                perChoice = false;
            }
        }

        public (string? Json, TokenUsage? Counters) Finish(int expectedChoices)
        {
            if (!consistent || first is not { } initial || lastJson is null || !arrivedAfterFinishes)
            {
                return default;
            }

            if (count == 1)
            {
                return (lastJson, initial);
            }

            if (!perChoice || count != expectedChoices || completions > long.MaxValue - initial.PromptTokens)
            {
                return default;
            }

            var totals = new TokenUsage(initial.PromptTokens, completions, initial.PromptTokens + completions);
            using var last = JsonDocument.Parse(lastJson, JsonOptions);
            return (WriteChunkUsage(last.RootElement, totals), totals);
        }
    }
}
