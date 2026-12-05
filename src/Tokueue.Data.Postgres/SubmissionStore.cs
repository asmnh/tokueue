using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public static class SubmissionStore
{
    public static async Task PersistAdmissionAsync(
        TokueueDbContext database, Submission submission, CancellationToken cancellationToken)
    {
        await using var transaction = submission.Mode == SubmissionMode.Synchronous
            ? await database.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (transaction is not null)
        {
            await LockAdmissionsAsync(database, [submission.Id], cancellationToken);
        }

        database.Submissions.Add(submission);
        await database.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public static Task<string?> ReadQueuedPayloadAsync(
        TokueueDbContext database, OutstandingSubmission row, CancellationToken cancellationToken) =>
        CurrentExecution(database, row).Where(submission => submission.Status == ExecutionStatus.Queued)
            .Select(submission => submission.RequestBody).SingleOrDefaultAsync(cancellationToken);

    public static async Task<bool> MarkDispatchingAsync(
        TokueueDbContext database, OutstandingSubmission row, DateTimeOffset now, DispatchAttempt audit,
        CancellationToken caller, CancellationToken cancellationToken)
    {
        caller.ThrowIfCancellationRequested();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var changed = await CurrentExecution(database, row).Where(submission => submission.Status == ExecutionStatus.Queued &&
            (submission.NextAttemptAt == null || submission.NextAttemptAt <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Dispatching)
                .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);
        if (changed == 0)
        {
            return false;
        }

        database.DispatchAttempts.Add(audit);
        await database.SaveChangesAsync(cancellationToken);
        caller.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public static async Task<ExecutionStatus?> ReadSettledStatusAsync(
        TokueueDbContext database, OutstandingSubmission row, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockExecutionAsync(database, row.Submission.Id, cancellationToken);
        return await CurrentExecution(database, row).Select(submission => (ExecutionStatus?)submission.Status)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public static async Task<bool> RequeueUnsentAsync(
        TokueueDbContext database, OutstandingSubmission row, DateTimeOffset now, TimeSpan delay, Guid auditId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockExecutionAsync(database, row.Submission.Id, cancellationToken);
        var dueAt = now + delay;
        var changed = await CurrentExecution(database, row).Where(submission =>
                submission.Status == ExecutionStatus.Dispatching || submission.Status == ExecutionStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Queued)
                .SetProperty(submission => submission.NextAttemptAt, dueAt), cancellationToken);
        if (changed == 1)
        {
            await CloseAuditAsync(database, auditId, DispatchStatus.Deferred, now, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return changed == 1;
    }

    public static async Task<DispatchCompletion> CompleteExecutionAsync(
        TokueueDbContext database, OutstandingSubmission row, ExecutionStatus? expectedStatus, ExecutionStatus terminalStatus,
        string outcome, DateTimeOffset completedAt, DispatchAttempt? audit, CancellationToken caller,
        CancellationToken cancellationToken, Guid? openAudit = null)
    {
        caller.ThrowIfCancellationRequested();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var execution = CurrentExecution(database, row);
        var open = expectedStatus is { } expected
            ? execution.Where(submission => submission.Status == expected)
            : execution.Where(submission => submission.Status == ExecutionStatus.Queued || submission.Status == ExecutionStatus.Dispatching);

        int changed;
        try
        {
            changed = await open
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(submission => submission.Status, terminalStatus)
                    .SetProperty(submission => submission.Outcome, outcome)
                    .SetProperty(submission => submission.CompletedAt, completedAt)
                    .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.NumericValueOutOfRange)
        {
            return DispatchCompletion.InvalidOutcome;
        }
        if (changed == 0)
        {
            return DispatchCompletion.Abandoned;
        }

        if (audit is not null)
        {
            database.DispatchAttempts.Update(audit);
            await database.SaveChangesAsync(cancellationToken);
        }
        else if (openAudit is { } id)
        {
            await CloseAuditAsync(database, id, DispatchStatus.Failed, completedAt, cancellationToken);
        }
        if (row.Mode == SubmissionMode.Asynchronous)
        {
            await QueueCallbacksAsync(database.CallbackDeliveries.Where(delivery => delivery.SubmissionId == row.Submission.Id),
                completedAt, cancellationToken);
        }
        caller.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return DispatchCompletion.Committed;
    }

    private static Task<int> CloseAuditAsync(TokueueDbContext database, Guid id, DispatchStatus status,
        DateTimeOffset completedAt, CancellationToken cancellationToken) =>
        database.DispatchAttempts.Where(attempt => attempt.Id == id && attempt.Status == DispatchStatus.Started)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(attempt => attempt.Status, status)
                .SetProperty(attempt => attempt.CompletedAt, completedAt), cancellationToken);

    private static IQueryable<Submission> CurrentExecution(TokueueDbContext database, OutstandingSubmission row) =>
        database.Submissions.Where(submission => submission.Id == row.Submission.Id && submission.Mode == row.Mode &&
            submission.AcceptingInstanceId == row.Owner && submission.InterruptedRetries == row.InterruptedRetries);

    // An earlier UPDATE or COMMIT may be unresolved. Read the status in a new statement after acquiring the row lock.
    private static Task LockExecutionAsync(TokueueDbContext database, Guid submissionId, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "Submissions" WHERE "Id" = {submissionId} FOR UPDATE
            """, cancellationToken);

    public static Task<int> AbandonAsync(
        IQueryable<Submission> submissions, DateTimeOffset abandonedAt, CancellationToken cancellationToken) =>
        submissions.ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.Status, ExecutionStatus.Abandoned)
            .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(submission => submission.CompletedAt, abandonedAt), cancellationToken);

    public static Task<int> QueueCallbacksAsync(
        IQueryable<CallbackDelivery> deliveries, DateTimeOffset dueAt, CancellationToken cancellationToken) =>
        deliveries.Where(delivery => delivery.Status == DeliveryStatus.WaitingForOutcome)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(delivery => delivery.Status, DeliveryStatus.Pending)
                .SetProperty(delivery => delivery.NextAttemptAt, dueAt), cancellationToken);

    public static async Task<(int Failed, int Requeued)> RecoverAsynchronousSubmissionsAsync(
        TokueueDbContext database, string outcome, DateTimeOffset interruptedAt, int maxInterruptedRetries,
        CancellationToken cancellationToken)
    {
        var outstanding = database.Submissions.Where(submission =>
            submission.Mode == SubmissionMode.Asynchronous && submission.Status == ExecutionStatus.Dispatching);

        var requeued = 0;
        if (maxInterruptedRetries > 0)
        {
            requeued = await outstanding.Where(submission => submission.InterruptedRetries < maxInterruptedRetries)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(submission => submission.Status, ExecutionStatus.Queued)
                    .SetProperty(submission => submission.InterruptedRetries, submission => submission.InterruptedRetries + 1)
                    .SetProperty(submission => submission.NextAttemptAt, interruptedAt), cancellationToken);
        }

        await QueueCallbacksAsync(database.CallbackDeliveries.Where(delivery =>
            outstanding.Any(submission => submission.Id == delivery.SubmissionId)), interruptedAt, cancellationToken);
        var failed = await outstanding.ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.Status, ExecutionStatus.Failed)
            .SetProperty(submission => submission.Outcome, outcome)
            .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(submission => submission.CompletedAt, interruptedAt), cancellationToken);
        return (failed, requeued);
    }

    public static async Task AbandonDisconnectedAsync(
        TokueueDbContext database,
        Guid instanceId,
        IReadOnlyList<(Guid Id, DateTimeOffset AbandonedAt)> batch,
        CancellationToken cancellationToken)
    {
        var ids = batch.Select(item => item.Id).ToArray();
        var times = batch.Select(item => item.AbandonedAt).ToArray();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // An admission with a lost COMMIT acknowledgment may still be invisible until PostgreSQL releases its transaction lock.
        await LockAdmissionsAsync(database, ids, cancellationToken);
        await database.Database.ExecuteSqlAsync($"""
            UPDATE "Submissions" AS s
            SET "Status" = {ExecutionStatus.Abandoned.ToString()}, "NextAttemptAt" = NULL, "CompletedAt" = cancelled.abandoned_at
            FROM unnest({ids}::uuid[], {times}::timestamptz[]) AS cancelled(id, abandoned_at)
            WHERE s."Id" = cancelled.id AND s."AcceptingInstanceId" = {instanceId}
                AND s."Mode" = {SubmissionMode.Synchronous.ToString()}
                AND s."Status" IN ({ExecutionStatus.Queued.ToString()}, {ExecutionStatus.Dispatching.ToString()})
            """, cancellationToken);

        // A claim can commit a new attempt while the submission update waits for its row lock.
        // A second statement sees that attempt with a fresh Read Committed snapshot.
        await database.Database.ExecuteSqlAsync($"""
            UPDATE "DispatchAttempts" AS a
            SET "Status" = {DispatchStatus.Interrupted.ToString()}, "CompletedAt" = s."CompletedAt"
            FROM "Submissions" AS s
            WHERE a."SubmissionId" = s."Id" AND a."Status" = {DispatchStatus.Started.ToString()}
                AND s."Id" = ANY({ids}) AND s."AcceptingInstanceId" = {instanceId}
                AND s."Mode" = {SubmissionMode.Synchronous.ToString()} AND s."Status" = {ExecutionStatus.Abandoned.ToString()}
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static Task LockAdmissionsAsync(TokueueDbContext database, Guid[] submissionIds, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended(admitted.id::text, 0))
            FROM unnest({submissionIds}::uuid[]) AS admitted(id) ORDER BY admitted.id
            """, cancellationToken);
}
