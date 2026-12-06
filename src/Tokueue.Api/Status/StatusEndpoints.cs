using Microsoft.Extensions.FileProviders;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal static class StatusEndpoints
{
    public static void MapPublicStatus(this WebApplication app)
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = asset =>
            {
                if (asset.Context.Request.Path.StartsWithSegments("/status/assets"))
                {
                    asset.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                }
                else if (asset.Context.Request.Path.StartsWithSegments("/status"))
                {
                    asset.Context.Response.Headers.CacheControl = "no-cache";
                }
            }
        });
        app.MapMethods("/status", [HttpMethods.Get, HttpMethods.Head], (HttpContext http, IWebHostEnvironment environment) =>
        {
            IFileInfo page = environment.WebRootFileProvider.GetFileInfo("status/index.html");
            http.Response.Headers.CacheControl = "no-cache";
            return page.Exists ? Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
        }).AllowAnonymous();

        var api = app.MapGroup("/api/status/v1").AllowAnonymous();
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context);
            }
            catch (Exception error) when (DispatchStore.IsStorageFailure(error))
            {
                return Results.Json(new { error = "status_storage_unavailable" }, statusCode: 503);
            }
        });
        api.MapGet("/health", (PublicStatus status, CancellationToken token) => status.HealthAsync(token));
        api.MapGet("/live", (PublicStatus status, CancellationToken token) => status.LiveAsync(token));
        api.MapGet("/running", (PublicStatus status, string? source, string? rig, string? model, int? limit, CancellationToken token) =>
            limit is < 1 or > 200 || new[] { source, rig, model }.Any(value => value?.Length > 80)
                ? Task.FromResult(Results.BadRequest(new { error = "invalid_filter" }))
                : status.RunningAsync(source, rig, model, limit ?? 100, token));
        api.MapGet("/queue", (PublicStatus status, string? modelGroup, string? mode, CancellationToken token) =>
        {
            SubmissionMode? filter = mode?.ToLowerInvariant() switch
            {
                "sync" => SubmissionMode.Synchronous,
                "async" => SubmissionMode.Asynchronous,
                _ => null
            };
            return mode is not null && filter is null || modelGroup is not null && !status.HasGroup(modelGroup)
                ? Task.FromResult(Results.BadRequest(new { error = "invalid_filter" }))
                : status.QueueAsync(modelGroup, filter, token);
        });
        api.MapGet("/history", (PublicStatus status, string? period, CancellationToken token) => Period(period) is { } parsed
            ? status.HistoryAsync(parsed, token) : Task.FromResult(Results.BadRequest(new { error = "invalid_period" })));
        api.MapGet("/models", (PublicStatus status, string? period, CancellationToken token) => Period(period) is { } parsed
            ? status.ModelsAsync(parsed, token) : Task.FromResult(Results.BadRequest(new { error = "invalid_period" })));
    }

    private static StatusPeriod? Period(string? value) => value?.ToLowerInvariant() switch
    {
        null or "last24hours" => StatusPeriod.Last24Hours,
        "today" => StatusPeriod.Today,
        "week" => StatusPeriod.Week,
        "month" => StatusPeriod.Month,
        "alltime" => StatusPeriod.AllTime,
        _ => null
    };
}
