using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Data.Postgres.Tests;

public sealed class DispatchStoreTests
{
    [Fact]
    public async Task Claim_does_not_open_storage_for_an_already_cancelled_caller()
    {
        await using var database = new TokueueDbContext(new DbContextOptions<TokueueDbContext>());
        var attempt = new DispatchAttempt
        {
            Id = Guid.NewGuid(),
            SubmissionId = Guid.NewGuid(),
            ExecutingInstanceId = Guid.NewGuid(),
            ModelId = "local",
            NodeId = "local",
            Status = DispatchStatus.Started,
            StartedAt = DateTimeOffset.UtcNow
        };

        var result = await DispatchStore.ClaimAsync(
            database, attempt, new CancellationToken(canceled: true), TestContext.Current.CancellationToken);

        result.Should().BeNull();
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
