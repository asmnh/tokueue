using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Data.Postgres.Tests;

public sealed class DispatchStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execution_writes_do_not_open_storage_for_an_already_cancelled_caller(bool markDispatching)
    {
        await using var database = new TokueueDbContext(new DbContextOptions<TokueueDbContext>());
        var caller = new CancellationToken(canceled: true);
        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var row = new OutstandingSubmission(
            new QueuedSubmission(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now, LatencyClass.Immediate, null, null, false),
            ExecutionStatus.Queued, SubmissionMode.Synchronous, Guid.NewGuid(), null, "default", [], null, 0);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => markDispatching
            ? SubmissionStore.MarkDispatchingAsync(database, row, now, caller, token)
            : (Task)SubmissionStore.CompleteExecutionAsync(database, row, ExecutionStatus.Queued, ExecutionStatus.Failed,
                "{}", now, caller, token));
    }

    [Fact]
    public async Task Queued_refusal_does_not_open_storage_for_an_already_cancelled_caller()
    {
        await using var database = new TokueueDbContext(new DbContextOptions<TokueueDbContext>());

        var refused = await DispatchStore.RefuseQueuedAsync(database, Guid.NewGuid(), Guid.NewGuid(), "{}", DateTimeOffset.UtcNow,
            () => true, new CancellationToken(canceled: true), TestContext.Current.CancellationToken);

        refused.Should().BeFalse();
    }
}
