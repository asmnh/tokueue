using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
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
            if (waiter is null)
            {
                dispatch.Scheduler.Wake();
                return Results.Json(new { submission_id = submissionId }, statusCode: StatusCodes.Status201Created);
            }
            dispatch.Scheduler.SignalCommitted(waiter);
            return await WaitAsync(context.RequestAborted, submissionId, waiter, dispatch);
        }
        catch (AdmissionException error)
        {
            if (error.StatusCode == StatusCodes.Status401Unauthorized)
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
            }
            return Error(error.StatusCode, error.Code, error.Message, error.Parameter);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            dispatch.Logger.LogError("Admission storage failed for request {RequestId} on router instance {RouterInstanceId} ({ErrorType})",
                context.TraceIdentifier, dispatch.InstanceId, error.GetType().Name);
            return Error(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Submission storage is unavailable.");
        }
    }

    private static async Task<(Guid Id, SynchronousWaiter? Waiter)> AdmitAsync(
        HttpContext context, DispatchContext dispatch, CancellationToken waiterCancellation)
    {
        var started = Stopwatch.GetTimestamp();
        var requestAborted = context.RequestAborted;
        var verifier = BootstrapCredential.RequestVerifier(context.Request.Headers) ?? throw Unauthorized();

        await using var database = await dispatch.Database.CreateDbContextAsync(requestAborted);
        var keyId = await database.ApiKeys
            .Where(key => key.Verifier == verifier && key.RevokedAt == null)
            .Select(key => (Guid?)key.Id)
            .SingleOrDefaultAsync(requestAborted) ?? throw Unauthorized();

        if (!context.Request.HasJsonContentType())
        {
            throw new AdmissionException("invalid_content_type", "Send the request body as application/json.",
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var (input, requestBody, demand) = await ReadInputAsync(context.Request, requestAborted);
        if (!dispatch.Routing.Groups.ContainsKey(input.ModelGroup))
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
            PromptCacheKey = input.PromptCacheKey,
            RequiredCapabilities = input.RequiredCapabilities,
            SourceSystem = input.SourceSystem,
            RequestBody = requestBody,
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
            var targets = dispatch.Routing.EnumerateTargets(input.ModelGroup, input.RequiredCapabilities, demand);
            if (targets.Count == 0 ||
                DispatchObservations.AllIncompatible(targets, demand, dispatch.Observations.Snapshot, dispatch.Clock.GetUtcNow()))
            {
                throw new AdmissionException(
                    "model_not_eligible", "The model group has no compatible node and model for this request.", "model");
            }
            waiter = dispatch.Scheduler.Register(submissionId, targets, waiterCancellation, demand);
        }

        try
        {
            // Once persistence starts, wait for the acknowledgment before reconciling a disconnect.
            await SubmissionStore.PersistAdmissionAsync(database, submission, CancellationToken.None);

            dispatch.Logger.LogInformation(
                "Admitted {Mode} {Endpoint} request {RequestId} as submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} " +
                "with capabilities {RequiredCapabilities} and {PayloadBytes} bytes in {AdmissionMilliseconds} ms",
                submission.Mode, context.Request.Path, submission.RequestId, submission.Id, dispatch.InstanceId, submission.ModelGroup,
                string.Join(',', submission.RequiredCapabilities), Encoding.UTF8.GetByteCount(submission.RequestBody),
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch
        {
            if (waiter is not null)
            {
                dispatch.Scheduler.Unregister(submissionId);
                // The connection can fail after PostgreSQL commits but before the API receives the acknowledgment.
                dispatch.Abandonment.Enqueue(submissionId);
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
            using var body = await JsonDocument.ParseAsync(request.Body,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
            var requestBody = body.RootElement.GetRawText();
            var input = AdmissionInput.Parse(body.RootElement, request.Headers);
            AdmissionInput.ValidateForExecution(body.RootElement);
            return (input, requestBody, RequestDemand.Measure(body.RootElement, requestBody));
        }
        catch (BadHttpRequestException error)
        {
            throw new AdmissionException("invalid_request", "The server could not read the request body.",
                statusCode: error.StatusCode);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw AdmissionException.InvalidJson();
        }
    }

    private static async Task<IResult> WaitAsync(
        CancellationToken requestAborted, Guid submissionId, SynchronousWaiter waiter, DispatchContext dispatch)
    {
        try
        {
            var result = await waiter.Response.WaitAsync(waiter.Cancellation);
            return Results.Content(result.Body, "application/json", Encoding.UTF8, result.StatusCode);
        }
        catch (OperationCanceledException) when (waiter.Cancellation.IsCancellationRequested)
        {
            dispatch.Abandonment.Enqueue(submissionId);
            return requestAborted.IsCancellationRequested
                ? Results.Empty
                : Error(StatusCodes.Status503ServiceUnavailable, "router_stopping", "The router is shutting down.");
        }
        finally
        {
            dispatch.Scheduler.Unregister(submissionId);
        }
    }

    private static AdmissionException Unauthorized() =>
        new("invalid_api_key", "A valid bearer API key is required.", statusCode: StatusCodes.Status401Unauthorized);

    private static IResult Error(int statusCode, string code, string message, string? parameter = null)
    {
        var type = statusCode switch
        {
            StatusCodes.Status401Unauthorized => "authentication_error",
            >= StatusCodes.Status500InternalServerError => "server_error",
            _ => "invalid_request_error"
        };
        return Results.Json(new { error = new { message, type, param = parameter, code } }, statusCode: statusCode);
    }
}
