using Microsoft.EntityFrameworkCore;
using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed record DueCallback(
    Guid Id, Guid SubmissionId, string Destination, string Body, int AttemptCount, Guid RequestId, Guid AcceptingInstanceId,
    byte[]? RejectionBody = null, string? RejectionContentType = null, int? RejectionStatus = null);

public sealed record CallbackDeliveryUpdate(
    DeliveryStatus Status, DateTimeOffset? NextAttemptAt, DateTimeOffset? CompletedAt, string? Error);

public interface ICallbackDeliveryStore
{
    Task<DueCallback?> ReadDueAsync(DateTimeOffset now, string[] busyDestinations, int maxAttempts, CancellationToken cancellationToken);
    Task<bool> ClaimAsync(Guid id, int attemptNumber, DateTimeOffset startedAt, CancellationToken cancellationToken);
    Task<int> CompleteAsync(Guid id, int attemptNumber, CallbackDeliveryUpdate update, CancellationToken cancellationToken);
}

public sealed class CallbackStore(IDbContextFactory<TokueueDbContext> factory) : ICallbackDeliveryStore
{
    public async Task<DueCallback?> ReadDueAsync(
        DateTimeOffset now, string[] busyDestinations, int maxAttempts, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var due = from delivery in database.CallbackDeliveries
                  join submission in database.Submissions on delivery.SubmissionId equals submission.Id
                  where delivery.Status == DeliveryStatus.Pending && delivery.AttemptCount < maxAttempts &&
                        (delivery.NextAttemptAt == null || delivery.NextAttemptAt <= now) &&
                        !busyDestinations.Contains(delivery.Destination) &&
                        submission.Mode == SubmissionMode.Asynchronous && submission.Outcome != null &&
                        (submission.Status == ExecutionStatus.Succeeded || submission.Status == ExecutionStatus.Failed)
                  orderby delivery.NextAttemptAt ?? submission.CompletedAt ?? submission.AcceptedAt, delivery.Id
                  select new DueCallback(delivery.Id, delivery.SubmissionId, delivery.Destination,
                      submission.Outcome!, delivery.AttemptCount, submission.RequestId, submission.AcceptingInstanceId,
                      delivery.RejectionBody, delivery.RejectionContentType, delivery.RejectionStatus);
        return await due.FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> ClaimAsync(Guid id, int attemptNumber, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var delivery = database.CallbackDeliveries.Where(item => item.Id == id);
        var changed = await delivery.Where(item => item.Status == DeliveryStatus.Pending &&
                item.AttemptCount == attemptNumber - 1 && (item.NextAttemptAt == null || item.NextAttemptAt <= startedAt))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, DeliveryStatus.Delivering)
                .SetProperty(item => item.AttemptCount, attemptNumber)
                .SetProperty(item => item.LastAttemptAt, startedAt)
                .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null), cancellationToken);
        // A retry can see the same claim after its original commit acknowledgment was lost.
        return changed == 1 || await delivery.AnyAsync(item => item.Status == DeliveryStatus.Delivering &&
            item.AttemptCount == attemptNumber && item.LastAttemptAt == startedAt, cancellationToken);
    }

    public async Task<int> CompleteAsync(Guid id, int attemptNumber, CallbackDeliveryUpdate update, CancellationToken cancellationToken)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        // An acknowledgment of the database write can also be lost. Repeating the conditional write is safe.
        return await database.CallbackDeliveries
            .Where(item => item.Id == id && item.Status == DeliveryStatus.Delivering && item.AttemptCount == attemptNumber)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, update.Status)
                .SetProperty(item => item.NextAttemptAt, update.NextAttemptAt)
                .SetProperty(item => item.CompletedAt, update.CompletedAt)
                .SetProperty(item => item.LastError, item => update.Error ?? item.LastError), cancellationToken);
    }

    public static Task<int> RecoverInterruptedAsync(
        TokueueDbContext database, DateTimeOffset now, int maxAttempts, CancellationToken cancellationToken) =>
        database.CallbackDeliveries
            .Where(item => item.Status == DeliveryStatus.Delivering ||
                (item.Status == DeliveryStatus.Pending && item.AttemptCount >= maxAttempts))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, item => item.AttemptCount < maxAttempts ? DeliveryStatus.Pending : DeliveryStatus.Exhausted)
                .SetProperty(item => item.NextAttemptAt, item => item.AttemptCount < maxAttempts ? now : (DateTimeOffset?)null)
                .SetProperty(item => item.CompletedAt, item => item.AttemptCount < maxAttempts ? (DateTimeOffset?)null : now)
                .SetProperty(item => item.LastError, item => item.Status == DeliveryStatus.Delivering
                    ? "interrupted"
                    : item.LastError ?? "attempt_limit"), cancellationToken);
}
