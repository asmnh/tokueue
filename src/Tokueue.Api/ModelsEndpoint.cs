using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed class ModelsEndpoint
{
    public static async Task<IResult> ListAsync(
        HttpContext context, IDbContextFactory<TokueueDbContext> factory, DispatchObservations observations, ILogger<ModelsEndpoint> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var verifier = ApiKeyAuthentication.RequireVerifier(context.Request.Headers);
            var cancellationToken = context.RequestAborted;
            await using var database = await factory.CreateDbContextAsync(cancellationToken);
            await ApiKeyAuthentication.RequireActiveKeyAsync(database, verifier, cancellationToken);
            return CreateList((RoutingConfiguration)observations.Current.Routes!);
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

    internal static IResult CreateList(RoutingConfiguration routing) => Results.Json(new
    {
        @object = "list",
        data = routing.Groups.Keys.Order(StringComparer.Ordinal)
            .Select(alias => new { id = alias, @object = "model", created = 0L, owned_by = "tokueue" }).ToArray()
    });
}
