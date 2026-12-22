using Microsoft.Extensions.FileProviders;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal static class StatusEndpoints
{
    private const string DashboardPolicy = "frame-ancestors 'none'; base-uri 'none'; object-src 'none'; script-src 'self'";

    public static void MapDashboard(this WebApplication app)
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
                    asset.Context.Response.Headers.ContentSecurityPolicy = DashboardPolicy;
                }
            }
        });
        app.MapMethods("/status", [HttpMethods.Get, HttpMethods.Head], (HttpContext http, IWebHostEnvironment environment) =>
        {
            IFileInfo page = environment.WebRootFileProvider.GetFileInfo("status/index.html");
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers.ContentSecurityPolicy = DashboardPolicy;
            return page.Exists ? Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
        });

        var auth = app.Services.GetRequiredService<DashboardAuth>();
        app.MapGet("/api/status/oidc", IResult (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (auth.Disabled) return Results.NoContent();
            return auth.Configured ? Results.Ok(auth) : Results.StatusCode(503);
        });
        var authenticated = app.MapGroup("/api/status/v1");
        if (!auth.Disabled) authenticated.RequireAuthorization();
        authenticated.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            var request = context.HttpContext.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) &&
                request.Headers["X-Tokueue-Dashboard"] != "1")
                return ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status403Forbidden));
            return next(context);
        });
        // Keep health readable with a valid token even when the accounts database is offline.
        authenticated.MapGet("/health", (PublicStatus status, CancellationToken token) => status.HealthAsync(token));
        var accounts = authenticated.MapGroup("");
        accounts.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                var http = context.HttpContext;
                var access = http.RequestServices.GetRequiredService<DashboardAccess>();
                await access.LoadAsync(http.User.FindFirst("sub")?.Value, http.RequestAborted);
                return await next(context);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return Results.Json(new { error = "key_encryption_unavailable" }, statusCode: 503);
            }
            catch (Exception error) when (DispatchStore.IsStorageFailure(error))
            {
                return Results.Json(new { error = "status_storage_unavailable" }, statusCode: 503);
            }
        });
        accounts.MapAccounts();
        var api = accounts.MapGroup("");
        api.AddEndpointFilter((context, next) =>
        {
            var access = context.HttpContext.RequestServices.GetRequiredService<DashboardAccess>();
            return access.Admin || access.Keys.Length != 0 ? next(context) : ValueTask.FromResult<object?>(Results.Forbid());
        });
        api.MapGet("/live", (PublicStatus status, CancellationToken token) => status.LiveAsync(token));
        api.MapGet("/running", (PublicStatus status, string? source, string? rig, string? model, int? limit, bool? queued, bool? past, CancellationToken token) =>
            limit is < 1 or > 200 || new[] { source, rig, model }.Any(value => value?.Length > 80)
                ? Task.FromResult(Results.BadRequest(new { error = "invalid_filter" }))
                : status.RunningAsync(source, rig, model, limit, queued == true, past == true, token));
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
