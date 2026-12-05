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
