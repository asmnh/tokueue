using Microsoft.EntityFrameworkCore;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed class RetentionStore(IDbContextFactory<TokueueDbContext> factory)
{
    public async Task<int> PurgeBatchAsync(
        DateTimeOffset fulfilledCutoff, DateTimeOffset exhaustedCutoff, int batchSize, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var eligible = database.Submissions
            .Where(item => item.NextAttemptAt == null && item.CompletedAt != null &&
                (item.Status == ExecutionStatus.Succeeded || item.Status == ExecutionStatus.Failed ||
                    (item.Status == ExecutionStatus.Abandoned && item.Mode == SubmissionMode.Synchronous)) &&
                !database.DispatchAttempts.Any(attempt => attempt.SubmissionId == item.Id && attempt.Status == DispatchStatus.Started))
            .Where(item => (item.Mode == SubmissionMode.Synchronous && item.Callback == null && item.CompletedAt <= fulfilledCutoff) ||
                (item.Mode == SubmissionMode.Asynchronous && item.Callback != null && item.Callback.NextAttemptAt == null &&
                    ((item.Callback.Status == DeliveryStatus.Delivered && item.CompletedAt <= fulfilledCutoff &&
                        item.Callback.CompletedAt <= fulfilledCutoff) ||
                    (item.Callback.Status == DeliveryStatus.Exhausted && item.CompletedAt <= exhaustedCutoff &&
                        item.Callback.CompletedAt <= exhaustedCutoff))))
            .OrderBy(item => item.CompletedAt).ThenBy(item => item.Id)
            .Take(batchSize)
            .Select(item => item.Id);

        // Select and delete inside one statement. The existing foreign keys cascade only the selected submissions' child rows.
        return await database.Submissions.Where(item => eligible.Contains(item.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
