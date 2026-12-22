using Microsoft.AspNetCore.Routing;

namespace Tokueue.Api;

internal sealed class HttpTelemetry
{
    public Guid? SubmissionId { get; set; }
    public string? Outcome { get; set; }

    public static async Task TrackAsync(
        HttpContext context, RequestDelegate next, Guid instanceId, TimeProvider clock, ILogger logger)
    {
        var started = clock.GetTimestamp();
        var requestId = Guid.NewGuid();
        var requestIdHeader = requestId.ToString();
        context.TraceIdentifier = requestIdHeader;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Request-Id"] = requestIdHeader;
            return Task.CompletedTask;
        });

        // A logging provider can export ambient ASP.NET scopes, including the request path.
        var endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (endpoint is not ("/v1/chat/completions" or "/v1/models"))
        {
            await next(context);
            return;
        }

        using var request = endpoint == "/v1/chat/completions"
            ? Tokueue.Scheduler.PilotTelemetry.Request(requestId) : null;
        var trace = new HttpTelemetry();
        context.Features.Set(trace);
        var faulted = false;
        try
        {
            await next(context);
        }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            var disconnected = context.RequestAborted.IsCancellationRequested || trace.Outcome == "disconnected";
            int? statusCode = context.Response.StatusCode;
            if (!context.Response.HasStarted)
            {
                statusCode = disconnected ? null : faulted ? StatusCodes.Status500InternalServerError : statusCode;
            }
            var outcome = disconnected ? "disconnected" : faulted ? "failed" :
                trace.Outcome ?? OutcomeForStatus(context.Response.StatusCode);
            if (request is not null)
            {
                request.Finish(statusCode, disconnected);
                logger.LogInformation("Tokueue trace_id={TraceId} request {RequestId}", request.TraceId, requestId);
            }
            logger.LogInformation(
                "HTTP {Endpoint} request {RequestId}, submission {SubmissionId} on {RouterInstanceId} " +
                "ended as {HttpOutcome} with status {HttpStatusCode} in {CallerDuration}",
                endpoint, requestId, trace.SubmissionId, instanceId, outcome,
                statusCode,
                clock.GetElapsedTime(started));
        }
    }

    public static void SetOutcome(HttpContext context, string outcome)
    {
        if (context.Features.Get<HttpTelemetry>() is { } trace)
        {
            trace.Outcome = outcome;
        }
    }

    private static string OutcomeForStatus(int statusCode) => statusCode switch
    {
        StatusCodes.Status201Created => "accepted",
        >= StatusCodes.Status500InternalServerError => "failed",
        >= StatusCodes.Status400BadRequest => "rejected",
        _ => "succeeded"
    };
}
