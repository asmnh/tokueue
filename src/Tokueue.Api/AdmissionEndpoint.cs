using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed class AdmissionEndpoint
{
    public static async Task<IResult> HandleAsync(HttpContext context, DispatchContext dispatch)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, dispatch.Lifetime.ApplicationStopping);
        try
        {
            var (submissionId, waiter) = await AdmitAsync(context, dispatch, waiting.Token);
            if (context.Features.Get<HttpTelemetry>() is { } trace)
            {
                trace.SubmissionId = submissionId;
            }
            if (waiter is null)
            {
                dispatch.Scheduler.Wake();
                return Results.Json(new { submission_id = submissionId }, statusCode: StatusCodes.Status201Created);
            }
            dispatch.Scheduler.SignalCommitted(waiter);
            return await WaitAsync(context, submissionId, waiter, dispatch, waiting);
        }
        catch (AdmissionException error)
        {
            return OpenAiError.FromAdmission(context, error);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            dispatch.Logger.LogError("Admission storage failed for request {RequestId} on router instance {RouterInstanceId} ({ErrorType})",
                context.TraceIdentifier, dispatch.InstanceId, error.GetType().Name);
            return OpenAiError.Create(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Submission storage is unavailable.");
        }
    }

    private static async Task<(Guid Id, SynchronousWaiter? Waiter)> AdmitAsync(
        HttpContext context, DispatchContext dispatch, CancellationToken waiterCancellation)
    {
        using var admission = PilotTelemetry.Admit();
        var started = dispatch.Clock.GetTimestamp();
        var requestAborted = context.RequestAborted;
        var verifier = ApiKeyAuthentication.RequireVerifier(context.Request.Headers);

        await using var database = await dispatch.Database.CreateDbContextAsync(requestAborted);
        var keyId = await ApiKeyAuthentication.RequireActiveKeyAsync(database, verifier, requestAborted);

        if (!context.Request.HasJsonContentType())
        {
            throw new AdmissionException("invalid_content_type", "Send the request body as application/json.",
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var (input, requestBody, demand) = await ReadInputAsync(context.Request, requestAborted);
        var fleet = dispatch.Observations.Current;
        var routing = (RoutingConfiguration)fleet.Routes!;
        if (!routing.Groups.ContainsKey(input.ModelGroup))
        {
            throw new AdmissionException("model_not_found", "The requested model group is unknown.", "model");
        }

        if (input.CallbackUrl is { } destination && !dispatch.Callbacks.Allows(destination))
        {
            throw new AdmissionException(
                "callback_not_allowed", "The callback destination is not configured.", "X-CallbackUrl");
        }

        requestAborted.ThrowIfCancellationRequested();
        var now = dispatch.Clock.GetUtcNow();
        var submissionId = Guid.CreateVersion7(now);
        var callback = input.CallbackUrl is null
            ? null
            : new CallbackDelivery
            {
                Id = Guid.NewGuid(),
                SubmissionId = submissionId,
                Destination = input.CallbackUrl,
                Status = DeliveryStatus.WaitingForOutcome
            };

        var submission = new Submission
        {
            Id = submissionId,
            RequestId = Guid.Parse(context.TraceIdentifier),
            AcceptingInstanceId = dispatch.InstanceId,
            ApiKeyId = keyId,
            Mode = callback is null ? SubmissionMode.Synchronous : SubmissionMode.Asynchronous,
            Status = ExecutionStatus.Queued,
            ModelGroup = input.ModelGroup,
            SpecificModel = input.SpecificModel,
            ExpectedLatency = input.ExpectedLatency,
            OneShot = input.OneShot,
            PromptCacheKey = callback is null ? null : input.PromptCacheKey,
            RequiredCapabilities = input.RequiredCapabilities,
            SourceSystem = input.SourceSystem,
            RequestBody = callback is null ? null : requestBody,
            InputBytes = demand.InputBytes,
            EstimatedPromptTokens = demand.EstimatedPromptTokens,
            RequestedCompletionTokens = demand.RequestedCompletionTokens,
            AcceptedAt = now,
            NextAttemptAt = now,
            Callback = callback
        };
        SynchronousWaiter? waiter = null;
        if (callback is null)
        {
            var targets = routing.EnumerateTargets(input.ModelGroup, input.RequiredCapabilities, demand);
            if (targets.Count == 0 ||
                DispatchObservations.AllIncompatible(targets, demand, fleet.Observations, now))
            {
                var reason = fleet.Refusal(input.ModelGroup, input.RequiredCapabilities, demand, now);
                throw new AdmissionException(reason.Code, reason.Message, "model");
            }
            waiter = dispatch.Scheduler.Register(submissionId, targets, waiterCancellation, requestBody, demand, input.PromptCacheKey, input.Streaming);
        }

        try
        {
            // Once persistence starts, wait for the acknowledgment before reconciling a disconnect.
            await SubmissionStore.PersistAdmissionAsync(database, submission, CancellationToken.None, input.PublicSource);

            dispatch.Logger.LogInformation(
                "Admitted {Mode} {Endpoint} request {RequestId} as submission {SubmissionId}, delivery {DeliveryId}, " +
                "on {RouterInstanceId} for {ModelGroup} with capabilities {RequiredCapabilities} and {InboundPayloadBytes} bytes in {AdmissionDuration}",
                submission.Mode, "/v1/chat/completions", submission.RequestId, submission.Id, callback?.Id,
                dispatch.InstanceId, submission.ModelGroup, string.Join(',', submission.RequiredCapabilities),
                demand.InputBytes, dispatch.Clock.GetElapsedTime(started));
        }
        catch
        {
            if (waiter is not null)
            {
                dispatch.Scheduler.Unregister(submissionId);
                // The connection can fail after PostgreSQL commits but before the API receives the acknowledgment.
                dispatch.Abandonment.Enqueue(submissionId, dispatch.Clock.GetUtcNow(), waiter.Timing);
            }
            throw;
        }

        return (submissionId, waiter);
    }

    private static async Task<(AdmissionInput Input, string RequestBody, InferenceDemand Demand)> ReadInputAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            // Preserve surrounding whitespace for the validator as well as the JSON value.
            using var reader = new StreamReader(request.Body, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var requestBody = await reader.ReadToEndAsync(cancellationToken);
            using var body = JsonDocument.Parse(requestBody, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var input = AdmissionInput.Parse(body.RootElement, request.Headers);
            AdmissionInput.ValidateForExecution(body.RootElement, asynchronous: input.CallbackUrl is not null);
            return (input, requestBody, RequestDemand.Measure(body.RootElement, requestBody));
        }
        catch (BadHttpRequestException error)
        {
            throw new AdmissionException("invalid_request", "The server could not read the request body.",
                statusCode: error.StatusCode);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw AdmissionException.InvalidJson();
        }
    }

    private static async Task<IResult> WaitAsync(
        HttpContext context, Guid submissionId, SynchronousWaiter waiter, DispatchContext dispatch, CancellationTokenSource waiting)
    {
        var completed = false;
        try
        {
            var result = waiter.Chunks is { } chunks
                ? await WriteStreamAsync(context, waiter.Response, chunks, waiter.Cancellation)
                : CallerResponse(await waiter.Response.WaitAsync(waiter.Cancellation));
            completed = true;
            return result;
        }
        catch (OperationCanceledException) when (waiter.Cancellation.IsCancellationRequested)
        {
            var disconnected = context.RequestAborted.IsCancellationRequested;
            HttpTelemetry.SetOutcome(context, disconnected ? "disconnected" : "router_stopping");
            return disconnected || context.Response.HasStarted
                ? Results.Empty
                : OpenAiError.Create(StatusCodes.Status503ServiceUnavailable, "router_stopping", "The router is shutting down.");
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            HttpTelemetry.SetOutcome(context, "disconnected");
            context.Abort();
            return Results.Empty;
        }
        finally
        {
            if (!completed)
            {
                // Transport write failures can surface before RequestAborted and the producer may be blocked.
                var droppedAt = dispatch.Clock.GetUtcNow();
                var timing = waiter.Timing;
                await waiting.CancelAsync();
                dispatch.Abandonment.Enqueue(submissionId, droppedAt, timing);
            }
            dispatch.Scheduler.Unregister(submissionId);
        }
    }

    private static async Task<IResult> WriteStreamAsync(
        HttpContext context, Task<InferenceResponse> completion, ChannelReader<InferenceStreamChunk> chunks,
        CancellationToken cancellationToken)
    {
        var response = context.Response;
        await foreach (var chunk in chunks.ReadAllAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.HasStarted)
            {
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                response.ContentType = "text/event-stream; charset=utf-8";
                response.Headers.CacheControl = "no-cache";
            }
            await WriteEventAsync(response, chunk.Body, cancellationToken);
        }

        var result = await completion.WaitAsync(cancellationToken);
        if (!response.HasStarted)
        {
            return CallerResponse(result);
        }

        if (!result.IsSuccess)
        {
            HttpTelemetry.SetOutcome(context, "stream_failed");
        }
        await WriteEventAsync(response, result.IsSuccess ? "[DONE]" : result.Body, cancellationToken);
        return Results.Empty;
    }

    private static Task WriteEventAsync(HttpResponse response, string data, CancellationToken cancellationToken)
    {
        return response.WriteAsync(CallValidator.Event(data), cancellationToken);
    }

    private static IResult CallerResponse(InferenceResponse response) =>
        response.RawBody is { } bytes
            ? new RejectionResult(response.StatusCode, response.ContentType, bytes)
            : Results.Content(response.Body, response.ContentType, Encoding.UTF8, response.StatusCode);

    private sealed record RejectionResult(int StatusCode, string ContentType, byte[] Body) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCode;
            context.Response.ContentType = ContentType;
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return context.Response.Body.WriteAsync(Body, context.RequestAborted).AsTask();
        }
    }
}
