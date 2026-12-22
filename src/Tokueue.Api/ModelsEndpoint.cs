using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed class ModelsEndpoint
{
    public static async Task<IResult> ListAsync(
        HttpContext context, IDbContextFactory<TokueueDbContext> factory,
        DispatchObservations observations, TimeProvider clock, ILogger<ModelsEndpoint> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var verifier = ApiKeyAuthentication.RequireVerifier(context.Request.Headers);
            var cancellationToken = context.RequestAborted;
            await using var database = await factory.CreateDbContextAsync(cancellationToken);
            await ApiKeyAuthentication.RequireActiveKeyAsync(database, verifier, cancellationToken);
            var frame = observations.Current;
            return CreateList((RoutingConfiguration)frame.Routes!, frame.Observations, clock.GetUtcNow());
        }
        catch (AdmissionException error)
        {
            return OpenAiError.FromAdmission(context, error);
        }
        catch (Exception error) when (DispatchStore.IsStorageFailure(error))
        {
            logger.LogError("Model listing storage failed for request {RequestId} ({ErrorType})",
                context.TraceIdentifier, error.GetType().Name);
            return OpenAiError.Create(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Model listing is temporarily unavailable.");
        }
    }

    internal static IResult CreateList(RoutingConfiguration routing,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> fleet, DateTimeOffset now) => Results.Json(new
    {
        @object = "list",
        data = routing.Groups.Keys.Order(StringComparer.Ordinal).Select(alias =>
        {
            var limits = ModelLimits.ForGroup(routing, alias, fleet, now);
            var model = new Dictionary<string, object>
            {
                ["id"] = alias, ["object"] = "model", ["created"] = 0L, ["owned_by"] = "tokueue"
            };
            if (limits.ContextLength is int context) model["context_length"] = context;
            if (limits.MaxInputTokens is int input) model["max_input_tokens"] = input;
            if (limits.MaxOutputTokens is int output) model["max_output_tokens"] = output;
            return model;
        }).ToArray()
    });
}
