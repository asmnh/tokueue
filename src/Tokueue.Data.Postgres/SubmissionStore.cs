using Microsoft.EntityFrameworkCore;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public static class SubmissionStore
{
    public static Task<int> AbandonAsync(
        IQueryable<Submission> submissions, DateTimeOffset abandonedAt, CancellationToken cancellationToken) =>
        submissions.ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.Status, ExecutionStatus.Abandoned)
            .SetProperty(submission => submission.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(submission => submission.CompletedAt, abandonedAt), cancellationToken);

    public static Task<int> AbandonDisconnectedAsync(
        TokueueDbContext database,
        Guid instanceId,
        IReadOnlyList<(Guid Id, DateTimeOffset AbandonedAt)> batch,
        CancellationToken cancellationToken)
    {
        var ids = batch.Select(item => item.Id).ToArray();
        var times = batch.Select(item => item.AbandonedAt).ToArray();
        return database.Database.ExecuteSqlAsync($"""
            UPDATE "Submissions" AS s
            SET "Status" = {ExecutionStatus.Abandoned.ToString()}, "NextAttemptAt" = NULL, "CompletedAt" = cancelled.abandoned_at
            FROM unnest({ids}::uuid[], {times}::timestamptz[]) AS cancelled(id, abandoned_at)
            WHERE s."Id" = cancelled.id AND s."AcceptingInstanceId" = {instanceId}
                AND s."Mode" = {SubmissionMode.Synchronous.ToString()} AND s."Status" = {ExecutionStatus.Queued.ToString()}
            """, cancellationToken);
    }
}
