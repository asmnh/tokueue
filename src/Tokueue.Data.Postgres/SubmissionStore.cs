using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed record ValidatorRejection(int Status, string ContentType, byte[] Body);

public sealed record Disconnect(Guid Id, DateTimeOffset AbandonedAt, DateTimeOffset? Started = null, double? FirstTokenSeconds = null);

public static class SubmissionStore
{
    public static async Task PersistAdmissionAsync(
        TokueueDbContext database, Submission submission, CancellationToken cancellationToken, string? publicSource = null)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        if (submission.Mode == SubmissionMode.Synchronous)
        {
            await LockAdmissionsAsync(database, [submission.Id], cancellationToken);
        }

        // Supply the display-safe source before the trigger's legacy fallback runs. Both rows commit together.
        if (publicSource is not null)
        {
            await database.Database.ExecuteSqlAsync($"""
                INSERT INTO "StatusAdmissions" ("ApiKeyId", "SubmissionId", "AcceptedAt", "Source", "Outcome")
                VALUES ({submission.ApiKeyId}, {submission.Id}, {submission.AcceptedAt}, {publicSource}, {submission.Status.ToString()})
                ON CONFLICT ("SubmissionId") DO NOTHING
                """, cancellationToken);
        }
        database.Submissions.Add(submission);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static Task<bool> IsQueuedAsync(
        TokueueDbContext database, OutstandingSubmission row, CancellationToken cancellationToken) =>
        CurrentExecution(database, row).TagWith("Check selected synchronous submission")
            .AnyAsync(submission => submission.Status == ExecutionStatus.Queued, cancellationToken);

    public static Task<string?> ReadQueuedPayloadAsync(
        TokueueDbContext database, OutstandingSubmission row, CancellationToken cancellationToken) =>
        CurrentExecution(database, row).Where(submission => submission.Status == ExecutionStatus.Queued)
            .Select(submission => submission.RequestBody).SingleOrDefaultAsync(cancellationToken);

    public static async Task<bool> MarkDispatchingAsync(
        TokueueDbContext database, OutstandingSubmission row, DateTimeOffset now,
        CancellationToken caller, CancellationToken cancellationToken, StatusExecution? measurement = null)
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

        if (measurement is not null)
        {
            database.StatusExecutions.Add(measurement);
            await database.SaveChangesAsync(cancellationToken);
        }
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
        TokueueDbContext database, OutstandingSubmission row, DateTimeOffset now, TimeSpan delay,
        CancellationToken cancellationToken, Guid? unsentAttemptId = null)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockExecutionAsync(database, row.Submission.Id, cancellationToken);
        var dueAt = now + delay;
        var changed = await CurrentExecution(database, row).Where(submission =>
                submission.Status == ExecutionStatus.Dispatching || submission.Status == ExecutionStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(submission => submission.Status, ExecutionStatus.Queued)
                .SetProperty(submission => submission.NextAttemptAt, dueAt), cancellationToken);
        if (unsentAttemptId is { } id && changed == 1)
        {
            await database.StatusExecutions.Where(item => item.Id == id && item.DispatchedAt == null).ExecuteDeleteAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return changed == 1;
    }

    public static async Task<DispatchCompletion> CompleteExecutionAsync(
        TokueueDbContext database, OutstandingSubmission row, ExecutionStatus? expectedStatus, ExecutionStatus terminalStatus,
        string outcome, DateTimeOffset completedAt, CancellationToken caller,
        CancellationToken cancellationToken, StatusExecutionResult? measurement = null, ValidatorRejection? rejection = null)
    {
        caller.ThrowIfCancellationRequested();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var execution = CurrentExecution(database, row);
        var open = expectedStatus is { } expected
            ? execution.Where(submission => submission.Status == expected)
            : execution.Where(submission => submission.Status == ExecutionStatus.Queued || submission.Status == ExecutionStatus.Dispatching);

        var storedOutcome = row.Mode == SubmissionMode.Asynchronous ? outcome : null;
        int changed;
        try
        {
            changed = await open
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(submission => submission.Status, terminalStatus)
                    .SetProperty(submission => submission.Outcome, storedOutcome)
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

        if (measurement is not null)
        {
            await database.StatusExecutions.Where(item => item.Id == measurement.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.DispatchedAt, measurement.DispatchedAt)
                .SetProperty(item => item.FinishedAt, measurement.FinishedAt)
                .SetProperty(item => item.QueueSeconds, measurement.QueueSeconds)
                .SetProperty(item => item.ExecutionSeconds, measurement.ExecutionSeconds)
                .SetProperty(item => item.FirstTokenSeconds, measurement.FirstTokenSeconds)
                .SetProperty(item => item.OutputTokens, measurement.OutputTokens)
                .SetProperty(item => item.DecodeTokensPerSecond, measurement.DecodeTokensPerSecond), cancellationToken);
        }

        if (row.Mode == SubmissionMode.Asynchronous)
        {
            var deliveries = database.CallbackDeliveries.Where(delivery => delivery.SubmissionId == row.Submission.Id);
            if (rejection is not null)
            {
                await deliveries.ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.RejectionStatus, rejection.Status)
                    .SetProperty(d => d.RejectionContentType, rejection.ContentType)
                    .SetProperty(d => d.RejectionBody, rejection.Body), cancellationToken);
            }
            await QueueCallbacksAsync(deliveries,
                completedAt, cancellationToken);
        }
        caller.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return DispatchCompletion.Committed;
    }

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
        IReadOnlyList<Disconnect> batch,
        CancellationToken cancellationToken)
    {
        var ids = batch.Select(item => item.Id).ToArray();
        var starts = batch.Select(item => item.Started).ToArray();
        var tokens = batch.Select(item => item.FirstTokenSeconds).ToArray();
        var times = batch.Select(item => item.AbandonedAt).ToArray();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // An admission with a lost COMMIT acknowledgment may still be invisible until PostgreSQL releases its transaction lock.
        await LockAdmissionsAsync(database, ids, cancellationToken);
        await database.Database.ExecuteSqlAsync($"""
            WITH cancelled AS (
                SELECT * FROM unnest({ids}::uuid[], {times}::timestamptz[]) AS t(id, abandoned_at)
            )
            UPDATE "Submissions" AS s
            SET "Status" = {ExecutionStatus.Abandoned.ToString()}, "NextAttemptAt" = NULL, "CompletedAt" = cancelled.abandoned_at
            FROM cancelled
            WHERE s."Id" = cancelled.id AND s."AcceptingInstanceId" = {instanceId}
                AND s."Mode" = {SubmissionMode.Synchronous.ToString()}
                AND s."Status" IN ({ExecutionStatus.Queued.ToString()}, {ExecutionStatus.Dispatching.ToString()});

            -- The AFTER trigger has recorded the outcome. A claim alone does not establish an inference start.
            UPDATE "StatusAdmissions" a SET "DispatchedAt" = c.started, "FirstTokenSeconds" = c.first_token,
                "DroppedInQueue" = c.started IS NULL
            FROM unnest({ids}::uuid[], {times}::timestamptz[], {starts}::timestamptz[], {tokens}::float8[])
                AS c(id, abandoned_at, started, first_token)
            JOIN "Submissions" s ON s."Id" = c.id AND s."AcceptingInstanceId" = {instanceId}
                AND s."Mode" = {SubmissionMode.Synchronous.ToString()} AND s."Status" = {ExecutionStatus.Abandoned.ToString()}
                AND s."CompletedAt" = c.abandoned_at
            WHERE a."SubmissionId" = c.id
            """, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    private static Task LockAdmissionsAsync(TokueueDbContext database, Guid[] submissionIds, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended(admitted.id::text, 0))
            FROM unnest({submissionIds}::uuid[]) AS admitted(id) ORDER BY admitted.id
            """, cancellationToken);
}
