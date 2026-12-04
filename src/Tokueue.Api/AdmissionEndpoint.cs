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
    public static async Task<IResult> HandleAsync(
        HttpContext context,
        IDbContextFactory<TokueueDbContext> factory,
        ILogger<AdmissionEndpoint> logger,
        Guid instanceId,
        RoutingConfiguration routing,
        SynchronousAbandonment abandonment,
        SynchronousScheduler scheduler,
        DispatchObservations observations,
        TimeProvider clock,
        CancellationToken stoppingToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stoppingToken);
        try
        {
            var (submissionId, waiter) = await AdmitAsync(context, factory, logger, instanceId, routing,
                scheduler, abandonment, observations, clock, waiting.Token);
            if (waiter is null)
            {
                return Results.Json(new { submission_id = submissionId }, statusCode: StatusCodes.Status201Created);
            }
            scheduler.SignalCommitted(waiter);
            return await WaitAsync(context.RequestAborted, submissionId, waiter, scheduler, abandonment);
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
            logger.LogError("Admission storage failed for request {RequestId} on router instance {RouterInstanceId} ({ErrorType})",
                context.TraceIdentifier, instanceId, error.GetType().Name);
            return Error(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Submission storage is unavailable.");
        }
    }

    private static async Task<(Guid Id, SynchronousWaiter? Waiter)> AdmitAsync(
        HttpContext context,
        IDbContextFactory<TokueueDbContext> factory,
        ILogger<AdmissionEndpoint> logger,
        Guid instanceId,
        RoutingConfiguration routing,
        SynchronousScheduler scheduler,
        SynchronousAbandonment abandonment,
        DispatchObservations observations,
        TimeProvider clock,
        CancellationToken waiterCancellation)
    {
        var started = Stopwatch.GetTimestamp();
        var requestAborted = context.RequestAborted;
        var verifier = BootstrapCredential.RequestVerifier(context.Request.Headers) ?? throw Unauthorized();

        await using var database = await factory.CreateDbContextAsync(requestAborted);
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
        if (!routing.Groups.ContainsKey(input.ModelGroup))
        {
            throw new AdmissionException("model_not_found", "The requested model group is unknown.", "model");
        }

        requestAborted.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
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
            AcceptingInstanceId = instanceId,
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
            AcceptedAt = now,
            NextAttemptAt = now,
            Callback = callback
        };
        SynchronousWaiter? waiter = null;
        if (callback is null)
        {
            var targets = routing.EnumerateTargets(input.ModelGroup, input.RequiredCapabilities, demand);
            if (targets.Count == 0 || DispatchObservations.AllIncompatible(targets, demand, observations.Snapshot, clock.GetUtcNow()))
            {
                throw new AdmissionException(
                    "model_not_eligible", "The model group has no compatible node and model for this request.", "model");
            }
            waiter = scheduler.Register(submissionId, targets, waiterCancellation, demand);
        }

        try
        {
            // Once persistence starts, wait for the acknowledgment before reconciling a disconnect.
            await SubmissionStore.PersistAdmissionAsync(database, submission, CancellationToken.None);

            logger.LogInformation(
                "Admitted {Mode} {Endpoint} request {RequestId} as submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} " +
                "with capabilities {RequiredCapabilities} and {PayloadBytes} bytes in {AdmissionMilliseconds} ms",
                submission.Mode, context.Request.Path, submission.RequestId, submission.Id, instanceId, submission.ModelGroup,
                string.Join(',', submission.RequiredCapabilities), Encoding.UTF8.GetByteCount(submission.RequestBody),
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch
        {
            if (waiter is not null)
            {
                scheduler.Unregister(submissionId);
                // The connection can fail after PostgreSQL commits but before the API receives the acknowledgment.
                abandonment.Enqueue(submissionId);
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
            if (input.CallbackUrl is null)
            {
                AdmissionInput.ValidateForExecution(body.RootElement);
                return (input, requestBody, RequestDemand.Measure(body.RootElement, requestBody));
            }
            return (input, requestBody, default);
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
        CancellationToken requestAborted, Guid submissionId, SynchronousWaiter waiter,
        SynchronousScheduler scheduler, SynchronousAbandonment abandonment)
    {
        try
        {
            var result = await waiter.Response.WaitAsync(waiter.Cancellation);
            return Results.Content(result.Body, "application/json", Encoding.UTF8, result.StatusCode);
        }
        catch (OperationCanceledException) when (waiter.Cancellation.IsCancellationRequested)
        {
            abandonment.Enqueue(submissionId);
            return requestAborted.IsCancellationRequested
                ? Results.Empty
                : Error(StatusCodes.Status503ServiceUnavailable, "router_stopping", "The router is shutting down.");
        }
        finally
        {
            scheduler.Unregister(submissionId);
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
