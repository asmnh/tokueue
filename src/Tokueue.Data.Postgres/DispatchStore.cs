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

public sealed record OutstandingSubmission(
    QueuedSubmission Submission, ExecutionStatus Status, SubmissionMode Mode, Guid Owner, DateTimeOffset? NextAttemptAt)
{
    public bool CanDispatch(Guid instanceId, DateTimeOffset now) =>
        Status == ExecutionStatus.Queued && Mode == SubmissionMode.Synchronous && Owner == instanceId &&
        (NextAttemptAt is null || NextAttemptAt <= now);
}

public static class DispatchStore
{
    public static bool IsStorageFailure(Exception error) =>
        error is DbUpdateException or NpgsqlException or TimeoutException ||
        error is InvalidOperationException { InnerException: NpgsqlException or TimeoutException };

    public static Task<OutstandingSubmission[]> ReadOutstandingAsync(TokueueDbContext database, CancellationToken cancellationToken) =>
        database.Submissions.AsNoTracking()
            .Where(submission => submission.Status == ExecutionStatus.Queued || submission.Status == ExecutionStatus.Dispatching)
            .Select(submission => new OutstandingSubmission(
                new QueuedSubmission(submission.Id, submission.RequestId, submission.ApiKeyId, submission.AcceptedAt,
                    submission.ExpectedLatency, submission.SpecificModel, submission.PromptCacheKey, submission.OneShot),
                submission.Status, submission.Mode, submission.AcceptingInstanceId, submission.NextAttemptAt))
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
        CancellationToken cancellationToken,
        Func<bool>? stillEligible = null)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return null;
        }

        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        if (stillEligible?.Invoke() == false)
        {
            // Wait for a possible in-flight commit before reading its exact attempt in a new statement.
            await LockOwnedSubmissionAsync(database, attempt.ExecutingInstanceId, attempt.SubmissionId, cancellationToken);
            return await FindStartedAttemptAsync(database, attempt, cancellationToken);
        }

        var changed = await OwnedSynchronousSubmissions(database, attempt.ExecutingInstanceId)
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Queued &&
                (submission.NextAttemptAt == null || submission.NextAttemptAt <= attempt.StartedAt))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Dispatching)
                .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);

        if (changed == 0)
        {
            // A retry can see the same claim after its original commit acknowledgment was lost.
            return await FindStartedAttemptAsync(database, attempt, cancellationToken);
        }

        database.DispatchAttempts.Add(attempt);
        await database.SaveChangesAsync(cancellationToken);
        if (callerCancellation.IsCancellationRequested || stillEligible?.Invoke() == false)
        {
            return null;
        }
        await transaction.CommitAsync(cancellationToken);
        return attempt;
    }

    public static async Task<bool> DeferAsync(
        TokueueDbContext database, DispatchAttempt attempt, DateTimeOffset deferredAt, DateTimeOffset nextAttemptAt,
        CancellationToken callerCancellation, CancellationToken cancellationToken)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return false;
        }

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var storedAttempt = database.DispatchAttempts.Where(stored =>
            stored.Id == attempt.Id && stored.SubmissionId == attempt.SubmissionId &&
            stored.ExecutingInstanceId == attempt.ExecutingInstanceId);
        var started = storedAttempt.Where(stored => stored.Status == DispatchStatus.Started);
        var changed = await OwnedSynchronousSubmissions(database, attempt.ExecutingInstanceId)
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Dispatching &&
                started.Any())
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Queued)
                .SetProperty(submission => submission.NextAttemptAt, nextAttemptAt), cancellationToken);

        if (changed == 0)
        {
            return await storedAttempt.AnyAsync(stored => stored.Status == DispatchStatus.Deferred, cancellationToken);
        }

        var marked = await started.ExecuteUpdateAsync(setters => setters
            .SetProperty(stored => stored.Status, DispatchStatus.Deferred)
            .SetProperty(stored => stored.CompletedAt, deferredAt), cancellationToken);
        if (marked != 1 || callerCancellation.IsCancellationRequested)
        {
            return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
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

    public static async Task<bool> RefuseQueuedAsync(
        TokueueDbContext database, Guid instanceId, Guid submissionId, string outcome, DateTimeOffset completedAt,
        Func<bool> stillIncompatible, CancellationToken callerCancellation, CancellationToken cancellationToken)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return false;
        }

        var submission = OwnedSynchronousSubmissions(database, instanceId).Where(item => item.Id == submissionId);
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var changed = stillIncompatible()
            ? await submission.Where(item => item.Status == ExecutionStatus.Queued)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, ExecutionStatus.Failed)
                    .SetProperty(item => item.Outcome, outcome)
                    .SetProperty(item => item.CompletedAt, completedAt)
                    .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null), cancellationToken)
            : 0;

        if (changed == 0)
        {
            // Recheck the terminal outcome after an unresolved commit releases the submission row.
            await LockOwnedSubmissionAsync(database, instanceId, submissionId, cancellationToken);
            return await submission.AnyAsync(item => item.Status == ExecutionStatus.Failed && item.Outcome == outcome, cancellationToken);
        }
        if (callerCancellation.IsCancellationRequested || !stillIncompatible())
        {
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static Task LockOwnedSubmissionAsync(
        TokueueDbContext database, Guid instanceId, Guid submissionId, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "Submissions"
            WHERE "Id" = {submissionId} AND "AcceptingInstanceId" = {instanceId} AND "Mode" = {SubmissionMode.Synchronous.ToString()}
            FOR UPDATE
            """, cancellationToken);

    private static Task<DispatchAttempt?> FindStartedAttemptAsync(
        TokueueDbContext database, DispatchAttempt attempt, CancellationToken cancellationToken) =>
        database.DispatchAttempts.AsNoTracking().SingleOrDefaultAsync(stored =>
            stored.Id == attempt.Id && stored.SubmissionId == attempt.SubmissionId &&
            stored.ExecutingInstanceId == attempt.ExecutingInstanceId && stored.Status == DispatchStatus.Started, cancellationToken);

    private static IQueryable<Submission> OwnedSynchronousSubmissions(TokueueDbContext database, Guid instanceId) =>
        database.Submissions.Where(submission =>
            submission.Mode == SubmissionMode.Synchronous && submission.AcceptingInstanceId == instanceId);
}
