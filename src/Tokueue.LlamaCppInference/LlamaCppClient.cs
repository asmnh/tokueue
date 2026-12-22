using System.Text;
using System.Text.Json;
using Tokueue.InferenceClient;

namespace Tokueue.LlamaCppInference;

public sealed partial class LlamaCppClient(HttpClient client) : IInferenceClient
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };

    public async Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var outgoing = CreateChatRequest(request, streaming: false, out _);
        if (outgoing is null)
        {
            return InvalidStoredRequest();
        }

        try
        {
            using var response = await client.SendAsync(outgoing, cancellationToken);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return ReadResponse((int)response.StatusCode, bytes);
        }
        catch (HttpRequestException)
        {
            return InferenceResponse.Error(502, "backend_unavailable", "Could not reach the inference backend.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return InferenceResponse.Error(504, "backend_timeout", "The inference backend timed out.");
        }
    }

    private static HttpRequestMessage? CreateChatRequest(InferenceRequest request, bool streaming, out int? choiceCount)
    {
        choiceCount = null;
        string payload;
        try
        {
            using var body = JsonDocument.Parse(request.Body, JsonOptions);
            if (body.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (streaming)
            {
                choiceCount = ReadExpectedChoices(body.RootElement);
            }
            payload = BuildPayload(request, body.RootElement, streaming);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }

        var query = request.BaseUrl.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !Uri.UnescapeDataString(pair.Split('=', 2)[0]).Equals("autoload", StringComparison.OrdinalIgnoreCase));
        var endpoint = new UriBuilder(request.BaseUrl)
        {
            Path = $"{request.BaseUrl.AbsolutePath.TrimEnd('/')}/v1/chat/completions",
            Query = string.Join('&', query.Append("autoload=0"))
        }.Uri;
        var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (request.Revision is { } revision) message.Headers.Add("X-Tokueue-Revision", revision);
        return message;
    }

    private static string BuildPayload(InferenceRequest request, JsonElement body, bool streaming)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = request.Model,
            ["stream"] = streaming
        };
        foreach (var property in body.EnumerateObject())
        {
            if (OpenAiChatOptions.IsForwarded(property.Name))
            {
                payload.Add(property.Name, property.Value);
            }
        }

        if (NonNullProperty(body, "max_completion_tokens", out var limit) ||
            NonNullProperty(body, "max_tokens", out limit))
        {
            payload.Add("max_tokens", limit);
        }
        if (streaming && body.TryGetProperty("stream_options", out var options) &&
            options.ValueKind == JsonValueKind.Object && options.TryGetProperty("include_usage", out var includeUsage) &&
            includeUsage.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            payload.Add("stream_options", new { include_usage = includeUsage.GetBoolean() });
        }
        if (request.OneShot)
        {
            payload.Add("cache_prompt", false);
        }
        return JsonSerializer.Serialize(payload);
    }

    private static bool NonNullProperty(JsonElement body, string name, out JsonElement property) =>
        body.TryGetProperty(name, out property) && property.ValueKind != JsonValueKind.Null;

    private static InferenceResponse ReadResponse(int statusCode, byte[] bytes)
    {
        try
        {
            var json = StrictUtf8.GetString(bytes);
            using var body = JsonDocument.Parse(json, JsonOptions);
            var validEnvelope = statusCode is >= 200 and < 300
                ? IsCompletion(body.RootElement)
                : statusCode is >= 400 and < 600 && IsError(body.RootElement);
            if (!validEnvelope || !HasValidText(body.RootElement, allowNul: false))
            {
                return InvalidBackendResponse();
            }
            if (statusCode >= 400)
            {
                return BackendFailure(body.RootElement.GetProperty("error"), statusCode, json);
            }
            return new InferenceResponse(statusCode, json)
            {
                Usage = ReadCompletionUsage(body.RootElement),
                DecodeTokensPerSecond = body.RootElement.GetProperty("choices").GetArrayLength() == 1
                    ? ReadDecodeRate(body.RootElement) : null
            };
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return InvalidBackendResponse();
        }
    }

    private static double? ReadDecodeRate(JsonElement body)
    {
        if (!body.TryGetProperty("timings", out var timing) || timing.ValueKind != JsonValueKind.Object ||
            !TryReadInt64(timing, "predicted_n", out var tokens) || tokens <= 0 ||
            !timing.TryGetProperty("predicted_ms", out var duration) || duration.ValueKind != JsonValueKind.Number ||
            !duration.TryGetDouble(out var milliseconds) || milliseconds <= 0 || !double.IsFinite(milliseconds))
        {
            return null;
        }
        var rate = tokens / (milliseconds / 1000);
        return double.IsFinite(rate) ? rate : null;
    }

    private static InferenceUsage? ReadCompletionUsage(JsonElement body)
    {
        if (!body.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long? Count(string key) => TryReadInt64(usage, key, out var value) && value >= 0 ? value : null;
        var counts = new InferenceUsage(Count("prompt_tokens"), Count("completion_tokens"), Count("total_tokens"));
        return counts is { PromptTokens: null, CompletionTokens: null, TotalTokens: null } ? null : counts;
    }

    private static bool IsCompletion(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object &&
        ReadString(body, "object") == "chat.completion" &&
        ReadString(body, "id") is { Length: > 0 } && ReadString(body, "model") is { Length: > 0 } &&
        body.TryGetProperty("created", out var created) && created.ValueKind == JsonValueKind.Number &&
        created.TryGetInt64(out var createdAt) && createdAt >= 0 &&
        body.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
        choices.GetArrayLength() > 0 && choices.EnumerateArray().All(IsChoice);

    private static bool IsChoice(JsonElement choice)
    {
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("index", out var index) || index.ValueKind != JsonValueKind.Number ||
            !index.TryGetInt32(out var position) || position < 0 ||
            !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var reason = ReadString(choice, "finish_reason");
        return reason is "stop" or "length" or "tool_calls" or "content_filter" &&
            IsAssistantMessage(message, reason);
    }

    private static bool IsAssistantMessage(JsonElement message, string finishReason)
    {
        if (ReadString(message, "role") != "assistant")
        {
            return false;
        }

        message.TryGetProperty("content", out var content);
        message.TryGetProperty("refusal", out var refusal);
        message.TryGetProperty("tool_calls", out var calls);
        var validToolArray = calls.ValueKind == JsonValueKind.Array && calls.EnumerateArray().All(IsFunctionCall);
        if (!IsOptionalText(content) || !IsOptionalText(refusal) ||
            (calls.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && !validToolArray))
        {
            return false;
        }

        var hasToolCalls = validToolArray && calls.GetArrayLength() > 0;
        return finishReason == "tool_calls"
            ? hasToolCalls
            : content.ValueKind == JsonValueKind.String || refusal.ValueKind == JsonValueKind.String ||
              hasToolCalls || finishReason == "content_filter";
    }

    private static bool IsOptionalText(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String;

    private static bool IsFunctionCall(JsonElement call) =>
        call.ValueKind == JsonValueKind.Object &&
        ReadString(call, "type") == "function" && ReadString(call, "id") is { Length: > 0 } &&
        call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object &&
        ReadString(function, "name") is { Length: > 0 } && ReadString(function, "arguments") is not null;

    private static InferenceResponse BackendFailure(JsonElement error, int status, string json) =>
        ReadString(error, "type") is "exceed_context_size_error" or "context_length_exceeded" ||
        ReadString(error, "code") == "context_length_exceeded"
            ? InferenceResponse.Error(400, "context_length_exceeded", ReadString(error, "message")!, ReadString(error, "param"))
            : new InferenceResponse(status, json);

    private static bool IsError(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object &&
        body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
        ReadString(error, "message") is not null && ReadString(error, "type") is not null;

    private static string? ReadString(JsonElement body, string property) =>
        body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // Read every name and value to validate surrogate pairs that JsonDocument decodes lazily.
    // PostgreSQL jsonb also rejects NUL, which remains valid as escaped JSON on the wire.
    private static bool HasValidText(JsonElement element, bool allowNul) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().All(property =>
                TextIsAllowed(property.Name, allowNul) && HasValidText(property.Value, allowNul)),
            JsonValueKind.Array => element.EnumerateArray().All(item => HasValidText(item, allowNul)),
            JsonValueKind.String => TextIsAllowed(element.GetString()!, allowNul),
            _ => true
        };

    private static bool TextIsAllowed(string decoded, bool allowNul) => allowNul || !decoded.Contains('\0');

    private static InferenceResponse InvalidStoredRequest() =>
        InferenceResponse.Error(500, "invalid_stored_request", "The stored inference request could not be dispatched.");

    private static InferenceResponse InvalidBackendResponse() =>
        InferenceResponse.Error(502, "invalid_backend_response", "The inference backend returned an invalid response.");
}
