using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public enum DispatchCompletion
{
    Committed,
    Abandoned,
    InvalidOutcome,
    StorageUnavailable
}

public sealed record OutstandingSubmission(
    QueuedSubmission Submission, ExecutionStatus Status, SubmissionMode Mode, Guid Owner, DateTimeOffset? NextAttemptAt,
    string ModelGroup, Capability[] RequiredCapabilities, InferenceDemand? Demand, int InterruptedRetries,
    string? RequestValidator = null, string? ResponseValidator = null, bool AllowWithoutVerification = false)
{
    public bool CanDispatch(Guid instanceId, DateTimeOffset now) =>
        Status == ExecutionStatus.Queued && (Mode == SubmissionMode.Asynchronous || Owner == instanceId) &&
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
            .Join(database.ApiKeys, submission => submission.ApiKeyId, key => key.Id,
                (submission, key) => new OutstandingSubmission(
                new QueuedSubmission(submission.Id, submission.RequestId, submission.ApiKeyId, submission.AcceptedAt,
                    submission.ExpectedLatency, submission.SpecificModel, submission.PromptCacheKey, submission.OneShot),
                submission.Status, submission.Mode, submission.AcceptingInstanceId, submission.NextAttemptAt,
                submission.ModelGroup, submission.RequiredCapabilities,
                submission.InputBytes.HasValue && submission.EstimatedPromptTokens.HasValue
                    ? new InferenceDemand(submission.InputBytes.Value, submission.EstimatedPromptTokens.Value,
                        submission.RequestedCompletionTokens)
                    : null, submission.InterruptedRetries, key.RequestValidator, key.ResponseValidator, key.AllowWithoutVerification))
            .ToArrayAsync(cancellationToken);

    public static Task<string?> ReadLegacyPayloadAsync(TokueueDbContext database, Guid submissionId, CancellationToken cancellationToken) =>
        LegacyAsyncSubmission(database, submissionId).Select(submission => submission.RequestBody).SingleOrDefaultAsync(cancellationToken);

    public static Task<int> SetDemandAsync(
        TokueueDbContext database, Guid submissionId, InferenceDemand demand, CancellationToken cancellationToken) =>
        LegacyAsyncSubmission(database, submissionId).ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.InputBytes, demand.InputBytes)
            .SetProperty(submission => submission.EstimatedPromptTokens, demand.EstimatedPromptTokens)
            .SetProperty(submission => submission.RequestedCompletionTokens, demand.RequestedCompletionTokens), cancellationToken);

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
        var storedOutcome = mode == SubmissionMode.Asynchronous ? outcome : null;
        var changed = stillIncompatible()
            ? await submission.Where(item => item.Status == ExecutionStatus.Queued)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, ExecutionStatus.Failed)
                    .SetProperty(item => item.Outcome, storedOutcome)
                    .SetProperty(item => item.CompletedAt, completedAt)
                    .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null), cancellationToken)
            : 0;

        if (changed == 0)
        {
            // Recheck the terminal outcome after an unresolved commit releases the submission row.
            await LockOwnedSubmissionAsync(database, instanceId, submissionId, mode, cancellationToken);
            return await submission.AnyAsync(item => item.Status == ExecutionStatus.Failed && item.Outcome == storedOutcome, cancellationToken);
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

    private static IQueryable<Submission> OwnedSubmissions(TokueueDbContext database, Guid instanceId, SubmissionMode mode) =>
        database.Submissions.Where(submission =>
            submission.Mode == mode && (mode == SubmissionMode.Asynchronous || submission.AcceptingInstanceId == instanceId));

    private static IQueryable<Submission> LegacyAsyncSubmission(TokueueDbContext database, Guid submissionId) =>
        database.Submissions.Where(submission =>
            submission.Id == submissionId && submission.Mode == SubmissionMode.Asynchronous && submission.Status == ExecutionStatus.Queued &&
            (submission.InputBytes == null || submission.EstimatedPromptTokens == null));
}
