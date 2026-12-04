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
    QueuedSubmission Submission, ExecutionStatus Status, SubmissionMode Mode, Guid Owner, DateTimeOffset? NextAttemptAt,
    string ModelGroup, Capability[] RequiredCapabilities, InferenceDemand? Demand)
{
    public bool CanDispatch(Guid instanceId, DateTimeOffset now) =>
        Status == ExecutionStatus.Queued && (Mode == SubmissionMode.Asynchronous || Owner == instanceId) &&
        (NextAttemptAt is null || NextAttemptAt <= now);
}

public sealed record RecentDispatchDeferral(Guid SubmissionId, string NodeId, string ModelId, DateTimeOffset CompletedAt);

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
                submission.Status, submission.Mode, submission.AcceptingInstanceId, submission.NextAttemptAt,
                submission.ModelGroup, submission.RequiredCapabilities,
                submission.InputBytes.HasValue && submission.EstimatedPromptTokens.HasValue
                    ? new InferenceDemand(submission.InputBytes.Value, submission.EstimatedPromptTokens.Value,
                        submission.RequestedCompletionTokens)
                    : null))
            .ToArrayAsync(cancellationToken);

    public static Task<RecentDispatchDeferral[]> ReadRecentDeferralsAsync(
        TokueueDbContext database, Guid[] submissionIds, DateTimeOffset newerThan, CancellationToken cancellationToken) =>
        database.DispatchAttempts.AsNoTracking()
            .Where(attempt => submissionIds.Contains(attempt.SubmissionId) &&
                attempt.Status == DispatchStatus.Deferred && attempt.CompletedAt > newerThan)
            .Select(attempt => new RecentDispatchDeferral(
                attempt.SubmissionId, attempt.NodeId, attempt.ModelId, attempt.CompletedAt!.Value))
            .ToArrayAsync(cancellationToken);

    public static Task<string?> ReadLegacyPayloadAsync(TokueueDbContext database, Guid submissionId, CancellationToken cancellationToken) =>
        LegacyAsyncSubmission(database, submissionId).Select(submission => submission.RequestBody).SingleOrDefaultAsync(cancellationToken);

    public static Task<int> SetDemandAsync(
        TokueueDbContext database, Guid submissionId, InferenceDemand demand, CancellationToken cancellationToken) =>
        LegacyAsyncSubmission(database, submissionId).ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.InputBytes, demand.InputBytes)
            .SetProperty(submission => submission.EstimatedPromptTokens, demand.EstimatedPromptTokens)
            .SetProperty(submission => submission.RequestedCompletionTokens, demand.RequestedCompletionTokens), cancellationToken);

    public static Task<string?> ReadPayloadAsync(
        TokueueDbContext database, DispatchAttempt attempt, CancellationToken cancellationToken, SubmissionMode mode = SubmissionMode.Synchronous) =>
        OwnedSubmissions(database, attempt.ExecutingInstanceId, mode).AsNoTracking()
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Dispatching &&
                ExactAttempt(database, attempt).Any(stored => stored.Status == DispatchStatus.Started))
            .Select(submission => submission.RequestBody)
            .SingleOrDefaultAsync(cancellationToken);

    public static async Task<DispatchAttempt?> ClaimAsync(
        TokueueDbContext database,
        DispatchAttempt attempt,
        CancellationToken callerCancellation,
        CancellationToken cancellationToken,
        Func<bool>? stillEligible = null,
        SubmissionMode mode = SubmissionMode.Synchronous)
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
            await LockOwnedSubmissionAsync(database, attempt.ExecutingInstanceId, attempt.SubmissionId, mode, cancellationToken);
            return await FindStartedAttemptAsync(database, attempt, mode, cancellationToken);
        }

        var changed = await OwnedSubmissions(database, attempt.ExecutingInstanceId, mode)
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Queued &&
                (submission.NextAttemptAt == null || submission.NextAttemptAt <= attempt.StartedAt))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Dispatching)
                .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);

        if (changed == 0)
        {
            // A retry can see the same claim after its original commit acknowledgment was lost.
            return await FindStartedAttemptAsync(database, attempt, mode, cancellationToken);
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
        CancellationToken callerCancellation, CancellationToken cancellationToken, SubmissionMode mode = SubmissionMode.Synchronous)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return false;
        }

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var storedAttempt = ExactAttempt(database, attempt);
        var started = storedAttempt.Where(stored => stored.Status == DispatchStatus.Started);
        var changed = await OwnedSubmissions(database, attempt.ExecutingInstanceId, mode)
            .Where(submission => submission.Id == attempt.SubmissionId && submission.Status == ExecutionStatus.Dispatching &&
                started.Any())
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Queued)
                .SetProperty(submission => submission.NextAttemptAt, nextAttemptAt), cancellationToken);

        if (changed == 0)
        {
            return await OwnedAttempt(database, attempt, mode)
                .AnyAsync(stored => stored.Status == DispatchStatus.Deferred, cancellationToken);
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
        CancellationToken cancellationToken,
        SubmissionMode mode = SubmissionMode.Synchronous)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return DispatchCompletion.Abandoned;
        }

        var status = result.Status == DispatchStatus.Succeeded ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var exactAttempt = ExactAttempt(database, result);
        var started = exactAttempt.Where(attempt => attempt.Status == DispatchStatus.Started);
        int changed;
        try
        {
            changed = await OwnedSubmissions(database, result.ExecutingInstanceId, mode)
                .Where(submission => submission.Id == result.SubmissionId && submission.Status == ExecutionStatus.Dispatching &&
                    started.Any())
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
            return await OwnedAttempt(database, result, mode).AnyAsync(attempt => attempt.Status == result.Status, cancellationToken)
                ? DispatchCompletion.Committed
                : DispatchCompletion.Abandoned;
        }

        var stored = await started.SingleAsync(cancellationToken);
        stored.Status = result.Status;
        stored.Outcome = result.Outcome;
        stored.CompletedAt = result.CompletedAt;
        stored.InferenceDuration = result.InferenceDuration;
        stored.ResponseStatusCode = result.ResponseStatusCode;
        await database.SaveChangesAsync(cancellationToken);
        if (mode == SubmissionMode.Asynchronous)
        {
            await SubmissionStore.QueueCallbacksAsync(database.CallbackDeliveries.Where(delivery =>
                delivery.SubmissionId == result.SubmissionId), result.CompletedAt!.Value, cancellationToken);
        }
        if (callerCancellation.IsCancellationRequested)
        {
            return DispatchCompletion.Abandoned;
        }
        await transaction.CommitAsync(cancellationToken);
        return DispatchCompletion.Committed;
    }

    public static async Task<bool> RefuseQueuedAsync(
        TokueueDbContext database, Guid instanceId, Guid submissionId, string outcome, DateTimeOffset completedAt,
        Func<bool> stillIncompatible, CancellationToken callerCancellation, CancellationToken cancellationToken,
        SubmissionMode mode = SubmissionMode.Synchronous)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return false;
        }

        var submission = OwnedSubmissions(database, instanceId, mode).Where(item => item.Id == submissionId);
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
            await LockOwnedSubmissionAsync(database, instanceId, submissionId, mode, cancellationToken);
            return await submission.AnyAsync(item => item.Status == ExecutionStatus.Failed && item.Outcome == outcome, cancellationToken);
        }
        if (callerCancellation.IsCancellationRequested || !stillIncompatible())
        {
            return false;
        }

        if (mode == SubmissionMode.Asynchronous)
        {
            await SubmissionStore.QueueCallbacksAsync(database.CallbackDeliveries.Where(delivery =>
                delivery.SubmissionId == submissionId), completedAt, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static Task LockOwnedSubmissionAsync(
        TokueueDbContext database, Guid instanceId, Guid submissionId, SubmissionMode mode, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "Submissions"
            WHERE "Id" = {submissionId} AND "Mode" = {mode.ToString()}
                AND ({mode == SubmissionMode.Asynchronous} OR "AcceptingInstanceId" = {instanceId})
            FOR UPDATE
            """, cancellationToken);

    private static Task<DispatchAttempt?> FindStartedAttemptAsync(
        TokueueDbContext database, DispatchAttempt attempt, SubmissionMode mode, CancellationToken cancellationToken) =>
        OwnedAttempt(database, attempt, mode).AsNoTracking().SingleOrDefaultAsync(stored =>
            stored.Status == DispatchStatus.Started, cancellationToken);

    private static IQueryable<DispatchAttempt> OwnedAttempt(
        TokueueDbContext database, DispatchAttempt attempt, SubmissionMode mode) =>
        ExactAttempt(database, attempt).Where(stored => OwnedSubmissions(database, attempt.ExecutingInstanceId, mode)
            .Any(submission => submission.Id == stored.SubmissionId));

    private static IQueryable<DispatchAttempt> ExactAttempt(TokueueDbContext database, DispatchAttempt attempt) =>
        database.DispatchAttempts.Where(stored => stored.Id == attempt.Id && stored.SubmissionId == attempt.SubmissionId &&
            stored.ExecutingInstanceId == attempt.ExecutingInstanceId);

    private static IQueryable<Submission> OwnedSubmissions(TokueueDbContext database, Guid instanceId, SubmissionMode mode) =>
        database.Submissions.Where(submission =>
            submission.Mode == mode && (mode == SubmissionMode.Asynchronous || submission.AcceptingInstanceId == instanceId));

    private static IQueryable<Submission> LegacyAsyncSubmission(TokueueDbContext database, Guid submissionId) =>
        database.Submissions.Where(submission =>
            submission.Id == submissionId && submission.Mode == SubmissionMode.Asynchronous && submission.Status == ExecutionStatus.Queued &&
            (submission.InputBytes == null || submission.EstimatedPromptTokens == null));
}
