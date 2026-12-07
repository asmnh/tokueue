using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class CallbackStoreTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Claims_only_due_terminal_async_work_and_retries_the_same_conditional_write()
    {
        var factory = await CreateDatabaseAsync();
        var first = NewSubmission("first", ExecutionStatus.Succeeded, DeliveryStatus.Pending, "{\"choices\":[]}", Now.AddSeconds(-1));
        var second = NewSubmission("second", ExecutionStatus.Failed, DeliveryStatus.Pending, "{\"error\":{}}", null);
        var other = NewSubmission("third", ExecutionStatus.Succeeded, DeliveryStatus.Pending, "{\"choices\":[]}", Now);
        await SeedAsync(factory, first, second, other,
            NewSubmission("invalid", ExecutionStatus.Dispatching, DeliveryStatus.Pending, "{}", Now.AddSeconds(-3)),
            NewSubmission("future", ExecutionStatus.Failed, DeliveryStatus.Pending, "{}", Now.AddSeconds(1)),
            NewSubmission("waiting", ExecutionStatus.Succeeded, DeliveryStatus.WaitingForOutcome, "{}", null),
            NewSubmission("missing", ExecutionStatus.Failed, DeliveryStatus.Pending, null, Now.AddSeconds(-5)),
            NewSubmission("sync", ExecutionStatus.Succeeded, DeliveryStatus.Pending, "{}", Now.AddSeconds(-4),
                mode: SubmissionMode.Synchronous));
        var store = new CallbackStore(factory);

        var firstDue = await store.ReadDueAsync(Now, [second.Callback!.Destination], 3, TestCancellation);
        firstDue.Should().NotBeNull();
        firstDue!.Id.Should().Be(first.Callback!.Id);
        firstDue.SubmissionId.Should().Be(first.Id);
        firstDue.AttemptCount.Should().Be(0);
        firstDue.Body.Should().Be("{\"choices\": []}");
        (await store.ClaimAsync(firstDue.Id, 1, Now.AddSeconds(-2), TestCancellation)).Should().BeFalse();
        (await store.ClaimAsync(firstDue.Id, 1, Now, TestCancellation)).Should().BeTrue();
        (await store.ClaimAsync(firstDue.Id, 1, Now, TestCancellation)).Should().BeTrue();
        (await store.ClaimAsync(firstDue.Id, 1, Now.AddSeconds(1), TestCancellation)).Should().BeFalse();

        var legacyDue = await store.ReadDueAsync(Now, [other.Callback!.Destination], 3, TestCancellation);
        legacyDue!.Id.Should().Be(second.Callback.Id);
        legacyDue.Body.Should().Be("{\"error\": {}}");
        (await store.ReadDueAsync(Now, [second.Callback.Destination, other.Callback.Destination], 3, TestCancellation))
            .Should().BeNull();
        await using var database = factory.CreateDbContext();
        var claimed = await database.CallbackDeliveries.FindAsync([firstDue.Id], TestCancellation);
        claimed!.Status.Should().Be(DeliveryStatus.Delivering);
        claimed.AttemptCount.Should().Be(1);
        claimed.LastAttemptAt.Should().Be(Now);
        claimed.NextAttemptAt.Should().BeNull();
    }

    [Fact]
    public async Task Completion_is_idempotent_and_stale_results_cannot_change_a_later_attempt()
    {
        var factory = await CreateDatabaseAsync();
        var submission = NewSubmission("first", ExecutionStatus.Succeeded, DeliveryStatus.Pending, "{}", Now);
        await SeedAsync(factory, submission);
        var store = new CallbackStore(factory);
        var id = submission.Callback!.Id;
        var secondAt = Now.AddSeconds(5);
        var retry = new CallbackDeliveryUpdate(DeliveryStatus.Pending, secondAt, null, "http_503");
        var delivered = new CallbackDeliveryUpdate(DeliveryStatus.Delivered, null, secondAt, null);

        (await store.ClaimAsync(id, 1, Now, TestCancellation)).Should().BeTrue();
        (await store.CompleteAsync(id, 1, retry, TestCancellation)).Should().Be(1);
        (await store.CompleteAsync(id, 1, retry, TestCancellation)).Should().Be(0);
        (await store.ClaimAsync(id, 2, secondAt, TestCancellation)).Should().BeTrue();
        (await store.CompleteAsync(id, 1, delivered, TestCancellation)).Should().Be(0);
        (await store.CompleteAsync(id, 2, delivered, TestCancellation)).Should().Be(1);
        (await store.CompleteAsync(id, 2, delivered, TestCancellation)).Should().Be(0);

        await using var database = factory.CreateDbContext();
        var stored = await database.CallbackDeliveries.SingleAsync(TestCancellation);
        stored.Status.Should().Be(DeliveryStatus.Delivered);
        stored.AttemptCount.Should().Be(2);
        stored.LastError.Should().Be("http_503");
        stored.LastAttemptAt.Should().Be(secondAt);
        stored.CompletedAt.Should().Be(secondAt);
        stored.NextAttemptAt.Should().BeNull();
        (await database.Submissions.SingleAsync(TestCancellation)).Outcome.Should().Be("{}");
    }

    [Fact]
    public async Task Recovery_retries_interrupted_work_with_budget_and_exhausts_final_or_legacy_attempts()
    {
        var factory = await CreateDatabaseAsync();
        var retry = NewSubmission("retry", ExecutionStatus.Failed, DeliveryStatus.Delivering, "{}", null, 2);
        var interrupted = NewSubmission("interrupted", ExecutionStatus.Succeeded, DeliveryStatus.Delivering, "{}", null, 3);
        var legacy = NewSubmission("legacy", ExecutionStatus.Failed, DeliveryStatus.Pending, "{}", Now, 4);
        var done = NewSubmission("done", ExecutionStatus.Failed, DeliveryStatus.Exhausted, "{}", null, 3);
        var delayed = NewSubmission("delayed", ExecutionStatus.Failed, DeliveryStatus.Pending, "{}", Now.AddDays(1), 2);
        await SeedAsync(factory, retry, interrupted, legacy, done, delayed);
        await using (var database = factory.CreateDbContext())
        {
            await using var transaction = await database.Database.BeginTransactionAsync(TestCancellation);
            await CallbackStore.RecoverInterruptedAsync(database, Now, 3, TestCancellation);
            await transaction.CommitAsync(TestCancellation);
        }
        await using var read = factory.CreateDbContext();
        var deliveries = await read.CallbackDeliveries.ToDictionaryAsync(delivery => delivery.Id, TestCancellation);
        var recovered = deliveries[retry.Callback!.Id];
        recovered.Status.Should().Be(DeliveryStatus.Pending);
        recovered.AttemptCount.Should().Be(2);
        recovered.LastError.Should().Be("interrupted");
        recovered.NextAttemptAt.Should().Be(Now);
        recovered.CompletedAt.Should().BeNull();
        var exhausted = deliveries[interrupted.Callback!.Id];
        exhausted.Status.Should().Be(DeliveryStatus.Exhausted);
        exhausted.AttemptCount.Should().Be(3);
        exhausted.LastError.Should().Be("interrupted");
        exhausted.NextAttemptAt.Should().BeNull();
        exhausted.CompletedAt.Should().Be(Now);
        var overBudget = deliveries[legacy.Callback!.Id];
        overBudget.Status.Should().Be(DeliveryStatus.Exhausted);
        overBudget.AttemptCount.Should().Be(4);
        overBudget.LastError.Should().Be("attempt_limit");
        overBudget.CompletedAt.Should().Be(Now);
        overBudget.NextAttemptAt.Should().BeNull();
        deliveries[done.Callback!.Id].CompletedAt.Should().BeNull();
        deliveries[delayed.Callback!.Id].NextAttemptAt.Should().Be(Now.AddDays(1));
    }

    private async Task<TestDatabase> CreateDatabaseAsync()
    {
        var factory = new TestDatabase(await postgres.CreateDatabaseAsync(TestCancellation));
        await using var database = factory.CreateDbContext();
        await database.Database.MigrateAsync(TestCancellation);
        return factory;
    }

    private static async Task SeedAsync(TestDatabase factory, params Submission[] submissions)
    {
        await using var database = factory.CreateDbContext();
        database.ApiKeys.Add(new ApiKey { Id = submissions[0].ApiKeyId, Verifier = "test", CreatedAt = Now });
        database.Submissions.AddRange(submissions);
        await database.SaveChangesAsync(TestCancellation);
    }

    private static Submission NewSubmission(string recipient, ExecutionStatus status, DeliveryStatus deliveryStatus,
        string? outcome, DateTimeOffset? nextAttemptAt, int attemptCount = 0, SubmissionMode mode = SubmissionMode.Asynchronous)
    {
        var id = Guid.NewGuid();
        return new Submission
        {
            Id = id,
            RequestId = Guid.NewGuid(),
            AcceptingInstanceId = Guid.NewGuid(),
            ApiKeyId = Guid.Parse("cc0ed0b3-d39c-41ed-9884-c9adf08223d4"),
            Mode = mode,
            Status = status,
            ModelGroup = "default",
            RequiredCapabilities = [],
            SourceSystem = "test",
            RequestBody = mode == SubmissionMode.Asynchronous ? "{}" : null,
            Outcome = mode == SubmissionMode.Asynchronous ? outcome : null,
            AcceptedAt = Now.AddMinutes(-1),
            CompletedAt = Now,
            Callback = new CallbackDelivery
            {
                Id = Guid.NewGuid(),
                SubmissionId = id,
                Destination = $"https://{recipient}.test/receive",
                Status = deliveryStatus,
                NextAttemptAt = nextAttemptAt,
                AttemptCount = attemptCount
            }
        };
    }

    private sealed class TestDatabase(string connectionString) : IDbContextFactory<TokueueDbContext>
    {
        public TokueueDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options);
    }
}
