using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public enum DispatchCompletion
{
    Committed,
    Abandoned,
    InvalidOutcome
}

public static class DispatchStore
{
    public static bool IsStorageFailure(Exception error) =>
        error is DbUpdateException or NpgsqlException or TimeoutException ||
        error is InvalidOperationException { InnerException: NpgsqlException or TimeoutException };

    public static Task<QueuedSubmission[]> ReadQueuedAsync(
        TokueueDbContext database, Guid instanceId, Guid[] liveIds, CancellationToken cancellationToken) =>
        OwnedSynchronousSubmissions(database, instanceId).AsNoTracking()
            .Where(submission => submission.Status == ExecutionStatus.Queued && liveIds.Contains(submission.Id))
            .Select(submission => new QueuedSubmission(submission.Id, submission.RequestId, submission.ApiKeyId,
                submission.AcceptedAt, submission.ExpectedLatency, submission.SpecificModel, submission.PromptCacheKey, submission.OneShot))
            .ToArrayAsync(cancellationToken);

    public static Task<string?> ReadPayloadAsync(
        TokueueDbContext database, Guid instanceId, Guid submissionId, CancellationToken cancellationToken) =>
        OwnedSynchronousSubmissions(database, instanceId).AsNoTracking()
            .Where(submission => submission.Id == submissionId && submission.Status == ExecutionStatus.Dispatching)
            .Select(submission => submission.RequestBody)
            .SingleOrDefaultAsync(cancellationToken);

    public static async Task<DispatchAttempt?> ClaimAsync(
        TokueueDbContext database,
        DispatchAttempt attempt,
        CancellationToken callerCancellation,
        CancellationToken cancellationToken)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return null;
        }

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var changed = await OwnedSynchronousSubmissions(database, attempt.ExecutingInstanceId)
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Dispatching)
                .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);

        if (changed == 0)
        {
            // A retry can see the same claim after its original commit acknowledgment was lost.
            return await database.DispatchAttempts.AsNoTracking().SingleOrDefaultAsync(stored =>
                stored.Id == attempt.Id && stored.Status == DispatchStatus.Started, cancellationToken);
        }

        database.DispatchAttempts.Add(attempt);
        await database.SaveChangesAsync(cancellationToken);
        if (callerCancellation.IsCancellationRequested)
        {
            return null;
        }
        await transaction.CommitAsync(cancellationToken);
        return attempt;
    }

    public static async Task<DispatchCompletion> CompleteAsync(
        TokueueDbContext database,
        DispatchAttempt result,
        CancellationToken callerCancellation,
        CancellationToken cancellationToken)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return DispatchCompletion.Abandoned;
        }

        var status = result.Status == DispatchStatus.Succeeded ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        int changed;
        try
        {
            changed = await OwnedSynchronousSubmissions(database, result.ExecutingInstanceId)
                .Where(submission => submission.Id == result.SubmissionId && submission.Status == ExecutionStatus.Dispatching)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(submission => submission.Status, status)
                    .SetProperty(submission => submission.Outcome, result.Outcome)
                    .SetProperty(submission => submission.CompletedAt, result.CompletedAt), cancellationToken);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.NumericValueOutOfRange)
        {
            // PostgreSQL JSONB rejects some syntactically valid numbers. The transaction rolls back before the caller can replace this result.
            return DispatchCompletion.InvalidOutcome;
        }

        if (changed == 0)
        {
            return await database.DispatchAttempts.AnyAsync(attempt =>
                attempt.Id == result.Id && attempt.Status == result.Status, cancellationToken)
                ? DispatchCompletion.Committed
                : DispatchCompletion.Abandoned;
        }

        var stored = await database.DispatchAttempts.SingleAsync(attempt =>
            attempt.Id == result.Id && attempt.Status == DispatchStatus.Started, cancellationToken);
        stored.Status = result.Status;
        stored.Outcome = result.Outcome;
        stored.CompletedAt = result.CompletedAt;
        stored.InferenceDuration = result.InferenceDuration;
        stored.ResponseStatusCode = result.ResponseStatusCode;
        await database.SaveChangesAsync(cancellationToken);
        if (callerCancellation.IsCancellationRequested)
        {
            return DispatchCompletion.Abandoned;
        }
        await transaction.CommitAsync(cancellationToken);
        return DispatchCompletion.Committed;
    }

    private static IQueryable<Submission> OwnedSynchronousSubmissions(TokueueDbContext database, Guid instanceId) =>
        database.Submissions.Where(submission =>
            submission.Mode == SubmissionMode.Synchronous && submission.AcceptingInstanceId == instanceId);
}
