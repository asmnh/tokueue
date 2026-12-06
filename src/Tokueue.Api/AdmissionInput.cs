using System.Text.Json;
using Tokueue.Core;
using Tokueue.InferenceClient;

namespace Tokueue.Api;

public sealed class AdmissionException(
    string code, string message, string? parameter = null, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public string Code { get; } = code;
    public string? Parameter { get; } = parameter;
    public int StatusCode { get; } = statusCode;

    public static AdmissionException InvalidJson() =>
        new("invalid_json", "The request body must be valid JSON.");
}

public sealed record AdmissionInput(
    string ModelGroup,
    string? SpecificModel,
    LatencyClass ExpectedLatency,
    bool OneShot,
    string? PromptCacheKey,
    Capability[] RequiredCapabilities,
    string SourceSystem,
    string? CallbackUrl,
    bool Streaming)
{
    public string? PublicSource { get; init; }

    public static AdmissionInput Parse(JsonElement body, IHeaderDictionary headers)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw InvalidBody(null, "The request body must be an object.");
        }

        var group = StringValue(body, "model");
        if (!AdmissionValidation.IsIdentifier(group))
        {
            throw InvalidBody("model", "Specify a valid model group.");
        }

        var capabilities = new List<Capability>();
        var requiredTags = Header(headers, "X-Capabilities");
        if (requiredTags is not null)
        {
            if (!AdmissionValidation.TryParseCapabilities(requiredTags, out var parsed))
            {
                throw InvalidHeader("X-Capabilities", "Specify a comma-separated list of capability tags.");
            }
            capabilities.AddRange(parsed);
        }

        ValidateBody(body, capabilities);
        var streaming = ReadStreaming(body);

        var latency = Header(headers, "X-ExpectedLatency") switch
        {
            "immediate" => LatencyClass.Immediate,
            null or "conversation" => LatencyClass.Conversation,
            "reactive_job" => LatencyClass.ReactiveJob,
            "background" => LatencyClass.Background,
            "batch" => LatencyClass.Batch,
            _ => throw InvalidHeader("X-ExpectedLatency", "Use immediate, conversation, reactive_job, background, or batch.")
        };

        var specificModel = Header(headers, "X-SpecificModel");
        if (specificModel is not null && !AdmissionValidation.IsIdentifier(specificModel))
        {
            throw InvalidHeader("X-SpecificModel", "Specify one concrete model identifier.");
        }

        var source = Header(headers, "X-SourceSystem");
        var explicitSource = !string.IsNullOrEmpty(source);
        if (string.IsNullOrEmpty(source))
        {
            source = headers.UserAgent.ToString().Trim();
        }

        var oneShot = BooleanHeader(headers, "X-Oneshot");

        return new AdmissionInput(
            group!, specificModel, latency, oneShot, oneShot ? null : StringValue(body, "prompt_cache_key"),
            capabilities.Distinct().ToArray(),
            source.Length == 0 ? "unknown" : source,
            ReadCallback(headers), streaming)
        {
            PublicSource = StatusLabel.Source(source, explicitSource)
        };
    }

    public static void ValidateForExecution(JsonElement body, bool asynchronous = false)
    {
        if (asynchronous && body.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
        {
            throw new AdmissionException("unsupported_option", "Streaming is only available for synchronous requests.", "stream");
        }

        foreach (var option in body.EnumerateObject())
        {
            if (option.Value.ValueKind != JsonValueKind.Null && !OpenAiChatOptions.IsSupported(option.Name))
            {
                throw Unsupported(option.Name);
            }
        }

        foreach (var message in body.GetProperty("messages").EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in content.EnumerateArray())
            {
                if (StringValue(part, "type") == "image_url")
                {
                    var url = StringValue(part.GetProperty("image_url"), "url")!;
                    const string prefix = "data:image/";
                    const string separator = ";base64,";
                    var split = url.IndexOf(separator, StringComparison.Ordinal);
                    if (!url.StartsWith(prefix, StringComparison.Ordinal) ||
                        split <= prefix.Length || split + separator.Length == url.Length)
                    {
                        throw new AdmissionException(
                            "unsupported_option", "Image inputs must use inline base64 image data.", "messages");
                    }
                }
            }
        }
    }

    private static string? ReadCallback(IHeaderDictionary headers)
    {
        var asynchronous = BooleanHeader(headers, "X-Async");
        var callback = Header(headers, "X-CallbackUrl");
        if (!asynchronous && callback is null)
        {
            return null;
        }
        if (!asynchronous || !CallbackDestinationPolicy.TryCallbackUrl(callback, out _))
        {
            throw new AdmissionException(
                "invalid_callback",
                "X-Async: true requires an absolute HTTP or HTTPS X-CallbackUrl without credentials or a fragment.",
                "X-CallbackUrl");
        }
        return callback;
    }

    private static string? Header(IHeaderDictionary headers, string name)
    {
        var values = headers[name];
        return values.Count switch
        {
            0 => null,
            1 => values.ToString().Trim(),
            _ => throw InvalidHeader(name, "Specify exactly one value.")
        };
    }

    private static bool BooleanHeader(IHeaderDictionary headers, string name) =>
        Header(headers, name) switch
        {
            null => false,
            var value when bool.TryParse(value, out var parsed) => parsed,
            _ => throw InvalidHeader(name, "Use true or false.")
        };

    private static bool ReadStreaming(JsonElement body)
    {
        body.TryGetProperty("stream", out var stream);
        Require(stream.ValueKind is JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null,
            "stream");
        var streaming = stream.ValueKind == JsonValueKind.True;
        if (body.TryGetProperty("stream_options", out var options) && options.ValueKind != JsonValueKind.Null)
        {
            if (!streaming)
            {
                throw Unsupported("stream_options");
            }

            Require(options.ValueKind == JsonValueKind.Object, "stream_options");
            foreach (var option in options.EnumerateObject())
            {
                if (option.Name != "include_usage")
                {
                    throw Unsupported($"stream_options.{option.Name}");
                }
                Require(option.Value.ValueKind is JsonValueKind.True or JsonValueKind.False, "stream_options.include_usage");
            }
        }
        return streaming;
    }

    private static void ValidateBody(JsonElement body, List<Capability> capabilities)
    {
        ValidateMessages(body, capabilities);

        foreach (var field in new[] { "audio", "modalities", "functions", "function_call", "web_search_options" })
        {
            if (body.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                throw Unsupported(field);
            }
        }

        if (body.TryGetProperty("prompt_cache_key", out var cacheKey))
        {
            Require(cacheKey.ValueKind == JsonValueKind.Null || HasNonemptyString(cacheKey), "prompt_cache_key");
        }

        if (body.TryGetProperty("tools", out var tools) && tools.ValueKind != JsonValueKind.Null)
        {
            Require(tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0, "tools");
            foreach (var tool in tools.EnumerateArray())
            {
                var type = StringValue(tool, "type");
                Require(type is not null, "tools");
                if (type != "function")
                {
                    throw Unsupported("tools");
                }
                Require(IsFunctionTool(tool), "tools");
            }
            capabilities.Add(Capability.ToolUse);
        }

        if (body.TryGetProperty("tool_choice", out var choice) && choice.ValueKind != JsonValueKind.Null && !IsString(choice, "none"))
        {
            Require(IsString(choice, "auto") || IsString(choice, "required") || IsFunctionTool(choice), "tool_choice");
            capabilities.Add(Capability.ToolUse);
        }

        if (body.TryGetProperty("parallel_tool_calls", out var parallel))
        {
            Require(parallel.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null, "parallel_tool_calls");
            if (parallel.ValueKind == JsonValueKind.True)
            {
                capabilities.Add(Capability.ToolUse);
            }
        }
    }

    private static void ValidateMessages(JsonElement body, List<Capability> capabilities)
    {
        const string parameter = "messages";
        Require(body.TryGetProperty(parameter, out var messages) &&
            messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0, parameter);

        foreach (var message in messages.EnumerateArray())
        {
            Require(message.ValueKind == JsonValueKind.Object, parameter);
            var role = StringValue(message, "role");
            Require(role is "system" or "developer" or "user" or "assistant" or "tool", parameter);

            foreach (var field in message.EnumerateObject())
            {
                if (field.Name is not ("role" or "content" or "name" or "tool_calls" or "tool_call_id"))
                {
                    throw Unsupported(parameter);
                }
            }

            var hasToolCalls = message.TryGetProperty("tool_calls", out var calls);
            if (hasToolCalls)
            {
                Require(role == "assistant" && calls.ValueKind == JsonValueKind.Array
                    && calls.GetArrayLength() > 0 && calls.EnumerateArray().All(IsToolCall), parameter);
                capabilities.Add(Capability.ToolUse);
            }

            if (role == "tool")
            {
                Require(AdmissionValidation.IsIdentifier(StringValue(message, "tool_call_id")), parameter);
                capabilities.Add(Capability.ToolUse);
            }
            else
            {
                Require(!message.TryGetProperty("tool_call_id", out _), parameter);
            }

            if (message.TryGetProperty("name", out var name))
            {
                Require(HasNonemptyString(name), parameter);
            }

            message.TryGetProperty("content", out var content);
            if (content.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                Require(hasToolCalls, parameter);
            }
            else if (content.ValueKind == JsonValueKind.String)
            {
                content.GetString();
            }
            else
            {
                ValidateContentParts(content, role!, capabilities);
            }
        }
    }

    private static void ValidateContentParts(JsonElement content, string role, List<Capability> capabilities)
    {
        const string parameter = "messages";
        Require(content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0, parameter);
        foreach (var part in content.EnumerateArray())
        {
            Require(part.ValueKind == JsonValueKind.Object, parameter);
            switch (StringValue(part, "type"))
            {
                case "text":
                    Require(StringValue(part, "text") is not null, parameter);
                    break;
                case "image_url":
                    Require(role == "user" && part.TryGetProperty("image_url", out var image) &&
                        !string.IsNullOrWhiteSpace(StringValue(image, "url")), parameter);
                    capabilities.Add(Capability.Vision);
                    break;
                case null:
                    throw InvalidBody(parameter, "Every content part must have a type.");
                default:
                    throw Unsupported(parameter);
            }
        }
    }

    private static bool IsFunctionTool(JsonElement value) =>
        StringValue(value, "type") == "function" &&
        value.TryGetProperty("function", out var function) &&
        AdmissionValidation.IsIdentifier(StringValue(function, "name"));

    private static bool IsToolCall(JsonElement value) =>
        IsFunctionTool(value) &&
        AdmissionValidation.IsIdentifier(StringValue(value, "id")) &&
        StringValue(value.GetProperty("function"), "arguments") is not null;

    private static string? StringValue(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasNonemptyString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && !text.Contains('\0');

    private static bool IsString(JsonElement value, string expected) =>
        value.ValueKind == JsonValueKind.String && value.GetString() == expected;

    private static void Require(bool isValid, string parameter)
    {
        if (!isValid)
        {
            throw InvalidBody(parameter, "The field has an invalid value.");
        }
    }

    private static AdmissionException InvalidBody(string? parameter, string message) => new("invalid_request", message, parameter);
    private static AdmissionException InvalidHeader(string parameter, string message) => new("invalid_header", message, parameter);
    private static AdmissionException Unsupported(string parameter) =>
        new("unsupported_option", "This request option is not supported.", parameter);
}
