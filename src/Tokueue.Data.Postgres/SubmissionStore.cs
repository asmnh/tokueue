using System.Data;
using Microsoft.EntityFrameworkCore;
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

    public static Task<int> AbandonAsync(
        IQueryable<Submission> submissions, DateTimeOffset abandonedAt, CancellationToken cancellationToken) =>
        submissions.ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.Status, ExecutionStatus.Abandoned)
            .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(submission => submission.CompletedAt, abandonedAt), cancellationToken);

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
