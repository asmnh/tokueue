namespace Tokueue.Api;

internal sealed class InferenceRequestTelemetry(ILogger<InferenceRequestTelemetry> logger) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        logger.LogInformation("Sending {BackendEndpoint} with {ForwardedPayloadBytes} JSON bytes",
            "/v1/chat/completions", request.Content?.Headers.ContentLength);
        return base.SendAsync(request, cancellationToken);
    }
}
