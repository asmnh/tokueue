using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;

namespace Tokueue.Api;

internal static class DatabaseStartup
{
    public static async Task<(RoutingConfiguration Routing, CallbackDestinationPolicy Callbacks)> InitializeAsync(
        IDbContextFactory<TokueueDbContext> factory,
        IConfigurationSection routingSettings,
        IConfigurationSection callbackSettings,
        string? bootstrapVerifier,
        Guid instanceId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        await database.Database.MigrateAsync(cancellationToken);

        var overrides = await database.RoutingOverrides.AsNoTracking().ToDictionaryAsync(
            setting => setting.Key, setting => setting.Value, cancellationToken);
        static bool IsCallback(KeyValuePair<string, string> option) =>
            option.Key.StartsWith("Callbacks:", StringComparison.OrdinalIgnoreCase);
        var routing = RoutingConfiguration.Load(routingSettings, overrides.Where(option => !IsCallback(option)));
        var callbacks = CallbackDestinationPolicy.Load(callbackSettings, overrides.Where(IsCallback));

        await using var transaction = await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        // A previous executor's claim or outcome commit may still be in flight when this host starts.
        await database.Database.ExecuteSqlRawAsync("""LOCK TABLE "Submissions" IN SHARE ROW EXCLUSIVE MODE""", cancellationToken);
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

        var interruption = InferenceResponse.Error(503, "execution_interrupted",
            "The router stopped before the inference outcome could be determined.");
        var interrupted = await SubmissionStore.InterruptAsyncSubmissionsAsync(database, interruption.Body,
            interruption.StatusCode, now, cancellationToken);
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
        logger.LogInformation(
            "Router instance {RouterInstanceId} abandoned {AbandonedCount} synchronous submissions and interrupted {InterruptedCount} asynchronous submissions at startup",
            instanceId, abandoned, interrupted);
        return (routing, callbacks);
    }
}
