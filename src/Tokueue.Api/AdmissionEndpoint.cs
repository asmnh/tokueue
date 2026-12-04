using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

internal sealed class AdmissionEndpoint
{
    public static async Task<IResult> HandleAsync(
        HttpContext context,
        IDbContextFactory<TokueueDbContext> factory,
        ILogger<AdmissionEndpoint> logger,
        Guid instanceId,
        RoutingConfiguration routing,
        CancellationToken stoppingToken)
    {
        try
        {
            var (submissionId, mode) = await AdmitAsync(context, factory, logger, instanceId, routing);
            if (mode == SubmissionMode.Asynchronous)
            {
                return Results.Json(new { submission_id = submissionId }, statusCode: StatusCodes.Status201Created);
            }
            return await WaitAsync(context, factory, instanceId, submissionId, stoppingToken);
        }
        catch (AdmissionException error)
        {
            if (error.StatusCode == StatusCodes.Status401Unauthorized)
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
            }
            return Error(error.StatusCode, error.Code, error.Message, error.Parameter);
        }
        catch (Exception error) when (error is DbUpdateException or NpgsqlException or TimeoutException)
        {
            logger.LogError("Admission storage failed for request {RequestId} on router instance {RouterInstanceId} ({ErrorType})",
                context.TraceIdentifier, instanceId, error.GetType().Name);
            return Error(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Submission storage is unavailable.");
        }
    }

    private static async Task<(Guid Id, SubmissionMode Mode)> AdmitAsync(
        HttpContext context,
        IDbContextFactory<TokueueDbContext> factory,
        ILogger<AdmissionEndpoint> logger,
        Guid instanceId,
        RoutingConfiguration routing)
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

        var (input, requestBody) = await ReadInputAsync(context.Request, requestAborted);
        if (!routing.Groups.ContainsKey(input.ModelGroup))
        {
            throw new AdmissionException("model_not_found", "The requested model group is unknown.", "model");
        }

        requestAborted.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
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
        database.Submissions.Add(submission);

        // Finish the commit so cancellation cannot obscure whether admission created durable work.
        await database.SaveChangesAsync(CancellationToken.None);

        logger.LogInformation(
            "Admitted {Mode} {Endpoint} request {RequestId} as submission {SubmissionId} on {RouterInstanceId} for {ModelGroup} " +
            "with capabilities {RequiredCapabilities} and {PayloadBytes} bytes in {AdmissionMilliseconds} ms",
            submission.Mode, context.Request.Path, submission.RequestId, submission.Id, instanceId, submission.ModelGroup,
            string.Join(',', submission.RequiredCapabilities), Encoding.UTF8.GetByteCount(submission.RequestBody),
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        return (submissionId, submission.Mode);
    }

    private static async Task<(AdmissionInput Input, string RequestBody)> ReadInputAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(request.Body,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
            return (AdmissionInput.Parse(body.RootElement, request.Headers), body.RootElement.GetRawText());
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
        HttpContext context, IDbContextFactory<TokueueDbContext> factory, Guid instanceId, Guid submissionId,
        CancellationToken stoppingToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stoppingToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, waiting.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        await using var database = await factory.CreateDbContextAsync();
        await SubmissionStore.AbandonAsync(database.Submissions.Where(queued =>
            queued.Id == submissionId && queued.AcceptingInstanceId == instanceId && queued.Status == ExecutionStatus.Queued),
            DateTimeOffset.UtcNow, CancellationToken.None);

        return context.RequestAborted.IsCancellationRequested
            ? Results.Empty
            : Error(StatusCodes.Status503ServiceUnavailable, "router_stopping", "The router is shutting down.");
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
