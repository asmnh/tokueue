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
}
