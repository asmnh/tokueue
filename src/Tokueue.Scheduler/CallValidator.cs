using System.Text;
using Tokueue.Core;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed class CallValidator(HttpClient client)
{
    private static readonly InferenceResponse Failure =
        InferenceResponse.Error(502, "validator_error", "model call error - validator error");

    internal async Task<InferenceResponse?> CheckAsync(string url, bool allowWithoutVerification,
        QueuedSubmission submission, string model, string body, string contentType, CancellationToken token)
    {
        var unavailable = true;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            };
            request.Headers.Add("X-Tokueue-Key-Id", submission.ApiKeyId.ToString());
            request.Headers.Add("X-Tokueue-Model", model);
            request.Headers.Add("X-Tokueue-Endpoint", "/v1/chat/completions");
            request.Headers.Add("X-Tokueue-Request-Id", submission.RequestId.ToString());
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(client.Timeout);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var code = (int)response.StatusCode;
            if (code is >= 200 and < 400 || allowWithoutVerification && code is 404 or 504) return null;
            if (code is < 400 or >= 500) return Failure;

            // Once a denial arrives, a broken error body must never turn it into an approval.
            unavailable = false;
            await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, deadline.Token);
            return new InferenceResponse(code, """{"error":{"code":"validator_rejected"}}""")
            {
                RawBody = await response.Content.ReadAsByteArrayAsync(deadline.Token),
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream"
            };
        }
        catch (FormatException)
        {
            // Invalid request metadata is not a network outage.
            return Failure;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return unavailable && allowWithoutVerification ? null : Failure;
        }
    }

    public static string Event(string data)
    {
        var lines = data.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Replace("\n", "\ndata: ", StringComparison.Ordinal);
        return $"data: {lines}\n\n";
    }
}
