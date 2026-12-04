using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

internal static class DatabaseStartup
{
    public static async Task<RoutingConfiguration> InitializeAsync(
        IDbContextFactory<TokueueDbContext> factory,
        IConfigurationSection routingSettings,
        string? bootstrapVerifier,
        Guid instanceId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        await database.Database.MigrateAsync(cancellationToken);

        var overrides = await database.RoutingOverrides.AsNoTracking().ToDictionaryAsync(
            setting => setting.Key, setting => setting.Value, cancellationToken);
        var routing = RoutingConfiguration.Load(routingSettings, overrides);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (!await database.DatabaseInitializations.AnyAsync(cancellationToken))
        {
            if (bootstrapVerifier is null)
            {
                throw new InvalidOperationException("Set Bootstrap:ApiKey or Bootstrap:ApiKeyFile for the first initialization.");
            }
            database.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid(), Verifier = bootstrapVerifier, CreatedAt = now });
            database.DatabaseInitializations.Add(new DatabaseInitialization { Id = 1, InitializedAt = now });
            await database.SaveChangesAsync(cancellationToken);
        }

        var outstanding = database.Submissions.Where(submission =>
            submission.Mode == SubmissionMode.Synchronous &&
            submission.AcceptingInstanceId != instanceId &&
            (submission.Status == ExecutionStatus.Queued || submission.Status == ExecutionStatus.Dispatching));

        await database.DispatchAttempts
            .Where(attempt => attempt.Status == DispatchStatus.Started && outstanding.Any(submission => submission.Id == attempt.SubmissionId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(attempt => attempt.Status, DispatchStatus.Interrupted)
                .SetProperty(attempt => attempt.CompletedAt, now), cancellationToken);

        var abandoned = await SubmissionStore.AbandonAsync(outstanding, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Router instance {RouterInstanceId} initialized and abandoned {AbandonedCount} synchronous submissions",
            instanceId, abandoned);
        return routing;
    }
}
