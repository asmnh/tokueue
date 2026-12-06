using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class SubmissionRecoveryTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private const string Interrupted = """{"error":{"code":"execution_interrupted"}}""";

    [Fact]
    public async Task Recovery_allows_only_one_replay_without_any_attempt_history()
    {
        await using var database = await CreateDatabaseAsync();
        var submission = await SeedAsync(database);
        var queued = await RecoverAsync(database, Now);

        queued.Should().Be((0, 1));
        var current = await database.Submissions.AsNoTracking().SingleAsync(TestCancellation);
        current.Status.Should().Be(ExecutionStatus.Queued);
        current.NextAttemptAt.Should().Be(Now);
        current.Outcome.Should().BeNull();
        (await database.CallbackDeliveries.AsNoTracking().SingleAsync(TestCancellation)).Status
            .Should().Be(DeliveryStatus.WaitingForOutcome);

        await database.Submissions.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Status, ExecutionStatus.Dispatching), TestCancellation);
        var later = Now.AddMinutes(1);
        (await RecoverAsync(database, later)).Should().Be((1, 0));
        (await RecoverAsync(database, later.AddMinutes(1))).Should().Be((0, 0));

        current = await database.Submissions.AsNoTracking().SingleAsync(TestCancellation);
        current.Status.Should().Be(ExecutionStatus.Failed);
        current.CompletedAt.Should().Be(later);
        current.NextAttemptAt.Should().BeNull();
        current.Outcome.Should().Contain("execution_interrupted");
        var callback = await database.CallbackDeliveries.AsNoTracking().SingleAsync(TestCancellation);
        callback.Id.Should().Be(submission.Callback!.Id);
        callback.Destination.Should().Be(submission.Callback.Destination);
        callback.Status.Should().Be(DeliveryStatus.Pending);
        callback.NextAttemptAt.Should().Be(later);
        var measured = await database.StatusAdmissions.AsNoTracking().SingleAsync(TestCancellation);
        measured.SubmissionId.Should().Be(submission.Id);
        measured.Outcome.Should().Be(ExecutionStatus.Failed);
    }

    [Fact]
    public async Task Upgrade_consumes_the_retry_already_used_in_milestone_five()
    {
        var connectionString = await postgres.CreateDatabaseAsync(TestCancellation);
        await using var database = OpenDatabase(connectionString);
        await database.Database.MigrateAsync("20261204203221_PersistInferenceDemand", TestCancellation);
        var id = Guid.NewGuid();
        var key = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var callback = Guid.NewGuid();
        await database.Database.ExecuteSqlAsync($"""
            INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt") VALUES ({key}, 'test', {Now});
            INSERT INTO "Submissions" ("Id", "RequestId", "AcceptingInstanceId", "ApiKeyId", "Mode", "Status",
                "ModelGroup", "ExpectedLatency", "OneShot", "RequiredCapabilities", "SourceSystem", "RequestBody", "AcceptedAt")
            VALUES ({id}, {Guid.NewGuid()}, {owner}, {key}, 'Asynchronous', 'Dispatching',
                'general', 'Conversation', false, ARRAY[]::text[], 'test', {"{}"}, {Now});
            INSERT INTO "CallbackDeliveries" ("Id", "SubmissionId", "Destination", "Status", "AttemptCount")
            VALUES ({callback}, {id}, 'https://receiver.test/complete', 'WaitingForOutcome', 0);
            INSERT INTO "DispatchAttempts" ("Id", "SubmissionId", "ExecutingInstanceId", "NodeId", "ModelId", "Status", "StartedAt")
            VALUES ({Guid.NewGuid()}, {id}, {owner}, 'node', 'model', 'Interrupted', {Now.AddMinutes(-1)}),
                ({Guid.NewGuid()}, {id}, {owner}, 'node', 'model', 'Started', {Now});
            """, TestCancellation);

        await database.Database.MigrateAsync(TestCancellation);
        var retries = await database.Database.SqlQuery<int>($"""
            SELECT "InterruptedRetries" AS "Value" FROM "Submissions" WHERE "Id" = {id}
            """).SingleAsync(TestCancellation);
        retries.Should().Be(1);
        (await RecoverAsync(database, Now.AddMinutes(1))).Should().Be((1, 0));
        (await database.Submissions.AsNoTracking().SingleAsync(TestCancellation)).Status.Should().Be(ExecutionStatus.Failed);
        var delivery = await database.CallbackDeliveries.AsNoTracking().SingleAsync(TestCancellation);
        delivery.Id.Should().Be(callback);
        delivery.Status.Should().Be(DeliveryStatus.Pending);
        var retained = await database.StatusAdmissions.AsNoTracking().SingleAsync(TestCancellation);
        retained.SubmissionId.Should().Be(id);
        retained.AcceptedAt.Should().Be(Now);
        retained.Source.Should().StartWith("legacy-");
        retained.Outcome.Should().Be(ExecutionStatus.Failed);
        (await database.StatusExecutions.CountAsync(TestCancellation)).Should().Be(0);
        (await database.StatusCoverage.SingleAsync(TestCancellation)).CollectionStartedAt.Should().BeAfter(Now);
    }

    [Fact]
    public async Task Earlier_generation_cannot_start_complete_or_requeue_the_replayed_submission()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedAsync(database);
        var original = (await DispatchStore.ReadOutstandingAsync(database, TestCancellation)).Single();
        (await RecoverAsync(database, Now)).Should().Be((0, 1));
        var replay = (await DispatchStore.ReadOutstandingAsync(database, TestCancellation)).Single();
        replay.InterruptedRetries.Should().Be(1);
        (await SubmissionStore.ReadQueuedPayloadAsync(database, original, TestCancellation)).Should().BeNull();
        (await SubmissionStore.MarkDispatchingAsync(database, original, Now, TestCancellation, TestCancellation)).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, replay, Now, TestCancellation, TestCancellation)).Should().BeTrue();
        (await SubmissionStore.ReadSettledStatusAsync(database, original, TestCancellation)).Should().BeNull();
        (await SubmissionStore.RequeueUnsentAsync(database, original, Now, TimeSpan.Zero, TestCancellation)).Should().BeFalse();
        (await SubmissionStore.CompleteExecutionAsync(database, original, ExecutionStatus.Dispatching, ExecutionStatus.Failed,
            Interrupted, Now, TestCancellation, TestCancellation)).Should().Be(DispatchCompletion.Abandoned);
        (await SubmissionStore.ReadSettledStatusAsync(database, replay, TestCancellation)).Should().Be(ExecutionStatus.Dispatching);
        (await database.CallbackDeliveries.AsNoTracking().SingleAsync(TestCancellation)).Status.Should().Be(DeliveryStatus.WaitingForOutcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Result_reconciliation_waits_for_a_previous_writer_and_preserves_a_committed_outcome(bool committed)
    {
        await using var database = await CreateDatabaseAsync();
        await SeedAsync(database);
        var dispatch = (await DispatchStore.ReadOutstandingAsync(database, TestCancellation)).Single();
        await using var oldWrite = await database.Database.BeginTransactionAsync(TestCancellation);
        await database.Submissions.ExecuteUpdateAsync(setters => setters
            .SetProperty(submission => submission.Status, ExecutionStatus.Succeeded)
            .SetProperty(submission => submission.Outcome, "{}")
            .SetProperty(submission => submission.CompletedAt, Now), TestCancellation);
        await SubmissionStore.QueueCallbacksAsync(database.CallbackDeliveries, Now, TestCancellation);

        await using var reconciler = OpenDatabase(database.Database.GetConnectionString()!);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var status = SubmissionStore.ReadSettledStatusAsync(reconciler, dispatch, limit.Token);
        while (await database.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%FOR UPDATE%'
            """).SingleAsync(limit.Token) == 0)
        {
            // PostgreSQL caches activity details within a transaction unless requested to fetch them again.
            await database.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", limit.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token);
        }
        status.IsCompleted.Should().BeFalse();

        if (committed)
        {
            await oldWrite.CommitAsync(TestCancellation);
        }
        else
        {
            await oldWrite.RollbackAsync(TestCancellation);
        }
        (await status).Should().Be(committed ? ExecutionStatus.Succeeded : ExecutionStatus.Dispatching);
        var recovery = await SubmissionStore.CompleteExecutionAsync(reconciler, dispatch, ExecutionStatus.Dispatching,
            ExecutionStatus.Failed, Interrupted, Now.AddMinutes(1), TestCancellation, TestCancellation);
        recovery.Should().Be(committed ? DispatchCompletion.Abandoned : DispatchCompletion.Committed);
        var stored = await reconciler.Submissions.AsNoTracking().SingleAsync(TestCancellation);
        stored.Status.Should().Be(committed ? ExecutionStatus.Succeeded : ExecutionStatus.Failed);
        stored.Outcome.Should().Contain(committed ? "{}" : "execution_interrupted");
        var delivery = await reconciler.CallbackDeliveries.AsNoTracking().SingleAsync(TestCancellation);
        delivery.Status.Should().Be(DeliveryStatus.Pending);
        delivery.NextAttemptAt.Should().Be(committed ? Now : Now.AddMinutes(1));
    }

    private static async Task<(int Failed, int Requeued)> RecoverAsync(TokueueDbContext database, DateTimeOffset now)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(TestCancellation);
        var recovered = await SubmissionStore.RecoverAsynchronousSubmissionsAsync(database, Interrupted, now, 1, TestCancellation);
        await transaction.CommitAsync(TestCancellation);
        return recovered;
    }

    private async Task<TokueueDbContext> CreateDatabaseAsync()
    {
        var connectionString = await postgres.CreateDatabaseAsync(TestCancellation);
        var database = OpenDatabase(connectionString);
        await database.Database.MigrateAsync(TestCancellation);
        return database;
    }

    private static TokueueDbContext OpenDatabase(string connectionString) =>
        new(new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options);

    private static async Task<Submission> SeedAsync(TokueueDbContext database)
    {
        var key = new ApiKey { Id = Guid.NewGuid(), Verifier = "test", CreatedAt = Now };
        var id = Guid.NewGuid();
        var submission = new Submission
        {
            Id = id,
            RequestId = Guid.NewGuid(),
            AcceptingInstanceId = Guid.NewGuid(),
            ApiKeyId = key.Id,
            Mode = SubmissionMode.Asynchronous,
            Status = ExecutionStatus.Dispatching,
            ModelGroup = "general",
            RequiredCapabilities = [],
            SourceSystem = "test",
            RequestBody = "{}",
            AcceptedAt = Now.AddMinutes(-1),
            Callback = new CallbackDelivery
            {
                Id = Guid.NewGuid(),
                SubmissionId = id,
                Destination = "https://receiver.test/complete",
                Status = DeliveryStatus.WaitingForOutcome
            }
        };
        database.ApiKeys.Add(key);
        database.Submissions.Add(submission);
        await database.SaveChangesAsync(TestCancellation);
        return submission;
    }
}
