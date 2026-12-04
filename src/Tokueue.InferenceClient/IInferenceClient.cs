using System.Text.Json;

namespace Tokueue.InferenceClient;

public interface IInferenceClient
{
    Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken cancellationToken);
}

public sealed record InferenceRequest(Uri BaseUrl, string Model, string Body, bool OneShot, bool DisableAutoLoad = false);

public sealed record InferenceResponse(int StatusCode, string Body)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    public static InferenceResponse Error(int statusCode, string code, string message, string? parameter = null) =>
        new(statusCode, JsonSerializer.Serialize(new
        {
            error = new { message, type = statusCode >= 500 ? "server_error" : "invalid_request_error", param = parameter, code }
        }));
}

public static class OpenAiChatOptions
{
    public static bool IsSupported(string name) =>
        name is "model" or "stream" or "prompt_cache_key" or "max_tokens" or "max_completion_tokens" || IsForwarded(name);

    public static bool IsForwarded(string name) =>
        name is "messages" or "temperature" or "top_p" or "n" or "stop" or "presence_penalty" or "frequency_penalty"
            or "seed" or "logit_bias" or "logprobs" or "top_logprobs" or "response_format" or "tools" or "tool_choice"
            or "parallel_tool_calls" or "reasoning_effort";
}
