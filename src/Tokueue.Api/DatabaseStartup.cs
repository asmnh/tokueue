using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;

namespace Tokueue.Api;

internal static class DatabaseStartup
{
    public static async Task<(RoutingConfiguration Routing, CallbackDestinationPolicy Callbacks, CallbackDeliveryOptions Delivery,
        RetentionOptions Retention)> InitializeAsync(
        IDbContextFactory<TokueueDbContext> factory,
        IConfigurationSection routingSettings,
        IConfigurationSection callbackSettings,
        IConfigurationSection retentionSettings,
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
        static bool IsRetention(KeyValuePair<string, string> option) =>
            option.Key.StartsWith("Retention:", StringComparison.OrdinalIgnoreCase);
        var routing = RoutingConfiguration.Load(routingSettings, overrides.Where(option => !IsCallback(option) && !IsRetention(option)));
        var retention = RetentionOptions.Load(retentionSettings, overrides.Where(IsRetention));
        static bool IsDelivery(KeyValuePair<string, string> option) =>
            option.Key.StartsWith("Callbacks:Delivery:", StringComparison.OrdinalIgnoreCase);
        var callbacks = CallbackDestinationPolicy.Load(callbackSettings, overrides.Where(option => IsCallback(option) && !IsDelivery(option)));
        var delivery = CallbackDeliveryOptions.Load(callbackSettings.GetSection("Delivery"), overrides.Where(IsDelivery));

        await using var transaction = await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        // Wait for previous dispatch and delivery writes using the same table order as outcome commits.
        await database.Database.ExecuteSqlRawAsync(
            """LOCK TABLE "Submissions", "CallbackDeliveries" IN SHARE ROW EXCLUSIVE MODE""", cancellationToken);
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
        var interrupted = database.Submissions.Where(submission =>
            submission.Mode == SubmissionMode.Asynchronous && submission.Status == ExecutionStatus.Dispatching);
        await database.DispatchAttempts
            .Where(attempt => attempt.Status == DispatchStatus.Started && interrupted.Any(submission => submission.Id == attempt.SubmissionId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(attempt => attempt.Status, DispatchStatus.Interrupted)
                .SetProperty(attempt => attempt.CompletedAt, now)
                .SetProperty(attempt => attempt.Outcome, interruption.Body)
                .SetProperty(attempt => attempt.ResponseStatusCode, interruption.StatusCode), cancellationToken);
        var recovery = await SubmissionStore.RecoverAsynchronousSubmissionsAsync(database, interruption.Body,
            now, routing.MaxInterruptedRetries, cancellationToken);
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
        var recovered = await CallbackStore.RecoverInterruptedAsync(database, now, delivery.MaxAttempts, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation(
            "Router instance {RouterInstanceId} abandoned {AbandonedCount} synchronous submissions, " +
            "failed {InterruptedCount} interrupted asynchronous submissions, requeued {RequeuedCount}, " +
            "and recovered {RecoveredCount} callbacks at startup",
            instanceId, abandoned, recovery.Failed, recovery.Requeued, recovered);
        return (routing, callbacks, delivery, retention);
    }
}
