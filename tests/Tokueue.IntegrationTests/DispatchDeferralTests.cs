using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class DispatchDeferralTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    [Fact]
    public async Task A_pre_migration_asynchronous_row_can_defer_and_finish_with_the_original_delivery()
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        await using var database = OpenContext(connectionString);
        await database.Database.MigrateAsync("20261204162926_SynchronousDispatch", token);
        var accepted = Guid.NewGuid();
        var id = Guid.NewGuid();
        var key = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        const string payload = """{"model":"default","messages":[{"role":"user","content":"legacy"}]}""";
        await database.Database.ExecuteSqlAsync($"""
            INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt") VALUES ({key}, {new string('A', 64)}, {now});
            INSERT INTO "Submissions" ("Id", "RequestId", "AcceptingInstanceId", "ApiKeyId", "Mode", "Status",
                "ModelGroup", "ExpectedLatency", "OneShot", "RequiredCapabilities", "SourceSystem", "RequestBody", "AcceptedAt", "NextAttemptAt")
            VALUES ({id}, {Guid.NewGuid()}, {accepted}, {key}, 'Asynchronous', 'Queued',
                'default', 'Conversation', false, ARRAY['tool_use'], 'integration', {payload}, {now}, {now});
            INSERT INTO "CallbackDeliveries" ("Id", "SubmissionId", "Destination", "Status", "AttemptCount")
            VALUES ({deliveryId}, {id}, 'https://callbacks.example', 'WaitingForOutcome', 0);
            """, token);
        await database.Database.MigrateAsync(token);
        database.Database.HasPendingModelChanges().Should().BeFalse();

        var runningInstance = Guid.NewGuid();
        var legacy = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        legacy.Owner.Should().Be(accepted);
        legacy.RequiredCapabilities.Should().Equal(Capability.ToolUse);
        legacy.Demand.Should().BeNull();
        legacy.CanDispatch(runningInstance, now.AddSeconds(1)).Should().BeTrue();
        (await DispatchStore.ReadLegacyPayloadAsync(database, id, token)).Should().Be(payload);
        var demand = new InferenceDemand(64, 15, 20);
        await DispatchStore.SetDemandAsync(database, id, demand, token);
        (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which.Demand.Should().Be(demand);
        (await DispatchStore.ReadLegacyPayloadAsync(database, id, token)).Should().BeNull();

        var first = Attempt(id, runningInstance, now.AddSeconds(1));
        (await DispatchStore.ClaimAsync(database, first, token, token)).Should().BeNull();
        (await DispatchStore.ClaimAsync(database, first, token, token, mode: SubmissionMode.Asynchronous)).Should().NotBeNull();
        (await DispatchStore.ClaimAsync(database, first, token, token)).Should().BeNull();
        (await DispatchStore.ClaimAsync(database, first, token, token, stillEligible: () => false)).Should().BeNull();
        (await DispatchStore.ClaimAsync(database, first, token, token, stillEligible: () => false, mode: SubmissionMode.Asynchronous))
            .Should().NotBeNull();
        (await DispatchStore.ReadPayloadAsync(database, first, token, SubmissionMode.Asynchronous)).Should().Be(payload);
        var due = now.AddSeconds(5);
        (await DispatchStore.DeferAsync(database, first, now.AddSeconds(2), due, token, token, SubmissionMode.Asynchronous)).Should().BeTrue();
        (await DispatchStore.DeferAsync(database, first, now.AddSeconds(2), due, token, token)).Should().BeFalse();
        var deferred = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        deferred.CanDispatch(runningInstance, due.AddSeconds(-1)).Should().BeFalse();
        (await database.CallbackDeliveries.AsNoTracking().SingleAsync(token)).Status.Should().Be(DeliveryStatus.WaitingForOutcome);

        var next = Attempt(id, runningInstance, due);
        (await DispatchStore.ClaimAsync(database, next, token, token, mode: SubmissionMode.Asynchronous)).Should().NotBeNull();
        database.ChangeTracker.Clear();
        (await DispatchStore.ReadPayloadAsync(database, first, token, SubmissionMode.Asynchronous)).Should().BeNull();
        first.Status = DispatchStatus.Succeeded;
        first.Outcome = "{}";
        first.CompletedAt = due.AddSeconds(1);
        (await DispatchStore.CompleteAsync(database, first, token, token, SubmissionMode.Asynchronous)).Should().Be(DispatchCompletion.Abandoned);
        next.Status = DispatchStatus.Succeeded;
        next.Outcome = "{}";
        next.CompletedAt = due.AddSeconds(2);
        (await DispatchStore.CompleteAsync(database, next, token, token, SubmissionMode.Asynchronous)).Should().Be(DispatchCompletion.Committed);
        (await DispatchStore.CompleteAsync(database, next, token, token)).Should().Be(DispatchCompletion.Abandoned);
        (await DispatchStore.CompleteAsync(database, next, token, token, SubmissionMode.Asynchronous)).Should().Be(DispatchCompletion.Committed);

        var callback = await database.CallbackDeliveries.AsNoTracking().SingleAsync(token);
        callback.Id.Should().Be(deliveryId);
        callback.Status.Should().Be(DeliveryStatus.Pending);
        callback.NextAttemptAt.Should().BeCloseTo(next.CompletedAt!.Value, TimeSpan.FromMilliseconds(1));
        (await database.Submissions.AsNoTracking().SingleAsync(token)).AcceptingInstanceId.Should().Be(accepted);
    }

    [Fact]
    public async Task An_asynchronous_refusal_queues_the_callback_only_if_the_terminal_outcome_commits()
    {
        const string outcome = """{"error":{"code":"model_not_eligible"}}""";
        var token = TestContext.Current.CancellationToken;
        var (connectionString, accepted, id) = await SeedAsync(token, SubmissionMode.Asynchronous);
        await using var database = OpenContext(connectionString);
        var instance = Guid.NewGuid();
        var due = DateTimeOffset.UtcNow;
        var checks = 0;
        var delivery = await database.CallbackDeliveries.AsNoTracking().SingleAsync(token);
        (await DispatchStore.RefuseQueuedAsync(database, instance, id, outcome, due,
            () => ++checks == 1, token, token, SubmissionMode.Asynchronous)).Should().BeFalse();
        (await database.CallbackDeliveries.AsNoTracking().SingleAsync(token)).Status.Should().Be(DeliveryStatus.WaitingForOutcome);
        (await database.Submissions.AsNoTracking().SingleAsync(token)).Status.Should().Be(ExecutionStatus.Queued);

        (await DispatchStore.RefuseQueuedAsync(database, instance, id, outcome, due,
            () => true, token, token, SubmissionMode.Asynchronous)).Should().BeTrue();
        (await DispatchStore.RefuseQueuedAsync(database, instance, id, outcome, due,
            () => false, token, token, SubmissionMode.Asynchronous)).Should().BeTrue();
        var stored = await database.Submissions.AsNoTracking().SingleAsync(token);
        stored.AcceptingInstanceId.Should().Be(accepted);
        stored.Status.Should().Be(ExecutionStatus.Failed);
        (await database.DispatchAttempts.CountAsync(token)).Should().Be(0);
        var pending = await database.CallbackDeliveries.AsNoTracking().SingleAsync(token);
        pending.Id.Should().Be(delivery.Id);
        pending.Status.Should().Be(DeliveryStatus.Pending);
        pending.NextAttemptAt.Should().Be(stored.CompletedAt);
    }

    [Fact]
    public async Task Deferral_finishes_only_the_claimed_attempt_and_delays_the_next_claim()
    {
        var token = TestContext.Current.CancellationToken;
        var (connectionString, owner, id) = await SeedAsync(token);
        await using var database = OpenContext(connectionString);
        var now = DateTimeOffset.UnixEpoch;

        var first = Attempt(id, owner, now);
        (await DispatchStore.ClaimAsync(database, first, token, token)).Should().NotBeNull();
        var deferredAt = now.AddSeconds(1);
        var retryAt = now.AddSeconds(3);

        var unknown = Attempt(id, owner, now);
        (await DispatchStore.DeferAsync(database, unknown, deferredAt, retryAt, token, token)).Should().BeFalse();
        (await DispatchStore.DeferAsync(database, first, deferredAt, retryAt, new CancellationToken(true), token))
            .Should().BeFalse();
        (await database.Submissions.AsNoTracking().SingleAsync(token)).Status.Should().Be(ExecutionStatus.Dispatching);
        (await DispatchStore.DeferAsync(database, first, deferredAt, retryAt, token, token)).Should().BeTrue();
        (await DispatchStore.DeferAsync(database, first, deferredAt, retryAt.AddSeconds(10), token, token)).Should().BeTrue();

        var stored = await database.Submissions.AsNoTracking().SingleAsync(token);
        stored.Status.Should().Be(ExecutionStatus.Queued);
        stored.NextAttemptAt.Should().Be(retryAt);
        stored.Outcome.Should().BeNull();
        stored.CompletedAt.Should().BeNull();
        var storedAttempt = await database.DispatchAttempts.AsNoTracking().SingleAsync(token);
        storedAttempt.Status.Should().Be(DispatchStatus.Deferred);
        storedAttempt.CompletedAt.Should().Be(deferredAt);
        storedAttempt.InferenceDuration.Should().BeNull();

        (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle()
            .Which.CanDispatch(owner, retryAt.AddSeconds(-1)).Should().BeFalse();
        (await DispatchStore.ClaimAsync(database, Attempt(id, owner, retryAt.AddSeconds(-1)), token, token)).Should().BeNull();
        var ready = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        ready.CanDispatch(owner, retryAt).Should().BeTrue();
        ready.CanDispatch(Guid.NewGuid(), retryAt).Should().BeFalse();
        var second = Attempt(id, owner, retryAt);
        (await DispatchStore.ClaimAsync(database, second, token, token)).Should().NotBeNull();
        (await DispatchStore.DeferAsync(database, first, retryAt, retryAt.AddSeconds(1), token, token)).Should().BeTrue();
        (await database.Submissions.AsNoTracking().SingleAsync(token)).Status.Should().Be(ExecutionStatus.Dispatching);
    }

    [Fact]
    public async Task Refusal_rolls_back_when_a_fresh_snapshot_stops_proving_incompatibility()
    {
        const string outcome = """{"error":{"code":"model_not_eligible"}}""";
        var token = TestContext.Current.CancellationToken;
        var (connectionString, owner, id) = await SeedAsync(token);
        await using var database = OpenContext(connectionString);
        var checks = 0;

        (await DispatchStore.RefuseQueuedAsync(database, owner, id, outcome, DateTimeOffset.UtcNow,
            () => ++checks == 1, token, token)).Should().BeFalse();
        var submission = await database.Submissions.AsNoTracking().SingleAsync(token);
        submission.Status.Should().Be(ExecutionStatus.Queued);
        submission.Outcome.Should().BeNull();
    }

    [Fact]
    public async Task A_disconnect_during_deferral_rolls_back_the_submission_and_attempt_updates()
    {
        var token = TestContext.Current.CancellationToken;
        using var caller = new CancellationTokenSource();
        var (connectionString, owner, id) = await SeedAsync(token);
        var options = new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString)
            .AddInterceptors(new CancelAfterDeferring(caller)).Options;
        await using var database = new TokueueDbContext(options);
        var now = DateTimeOffset.UtcNow;
        var attempt = Attempt(id, owner, now);
        (await DispatchStore.ClaimAsync(database, attempt, caller.Token, token)).Should().NotBeNull();

        (await DispatchStore.DeferAsync(database, attempt, now, now, caller.Token, token)).Should().BeFalse();
        (await database.Submissions.AsNoTracking().SingleAsync(token)).Status.Should().Be(ExecutionStatus.Dispatching);
        (await database.DispatchAttempts.AsNoTracking().SingleAsync(token)).Status.Should().Be(DispatchStatus.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_feasibility_waits_for_an_unresolved_commit_before_reconciling_the_durable_result(bool claim)
    {
        const string outcome = """{"error":{"code":"model_not_eligible"}}""";
        var token = TestContext.Current.CancellationToken;
        var (connectionString, owner, id) = await SeedAsync(token);
        var attempt = Attempt(id, owner, DateTimeOffset.UnixEpoch);
        await using var original = OpenContext(connectionString);
        await using var transaction = await original.Database.BeginTransactionAsync(token);
        if (claim)
        {
            await original.Database.ExecuteSqlAsync($"""
                UPDATE "Submissions" SET "Status" = 'Dispatching', "NextAttemptAt" = NULL WHERE "Id" = {id}
                """, token);
            original.DispatchAttempts.Add(attempt);
            await original.SaveChangesAsync(token);
        }
        else
        {
            await original.Database.ExecuteSqlAsync($"""
                UPDATE "Submissions" SET "Status" = 'Failed', "Outcome" = {outcome}::jsonb WHERE "Id" = {id}
                """, token);
        }

        await using var retryDatabase = OpenContext(connectionString);
        var reconciliation = ReconcileAsync();
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync(token);
        await using var blocked = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%FOR UPDATE%')
            """, observer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (!(bool)(await blocked.ExecuteScalarAsync(timeout.Token))!)
            {
                reconciliation.IsCompleted.Should().BeFalse("the original transaction has not committed");
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }
        }
        finally
        {
            await transaction.CommitAsync(token);
        }

        (await reconciliation).Should().BeTrue();

        async Task<bool> ReconcileAsync() => claim
            ? (await DispatchStore.ClaimAsync(retryDatabase, attempt, token, token, stillEligible: () => false))?.Id == attempt.Id
            : await DispatchStore.RefuseQueuedAsync(retryDatabase, owner, id, outcome, attempt.StartedAt,
                () => false, token, token);
    }

    private async Task<(string ConnectionString, Guid Owner, Guid Id)> SeedAsync(
        CancellationToken token, SubmissionMode mode = SubmissionMode.Synchronous)
    {
        var connectionString = await postgres.CreateDatabaseAsync(token);
        await using var database = OpenContext(connectionString);
        await database.Database.MigrateAsync(token);

        var now = DateTimeOffset.UnixEpoch;
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var key = Guid.NewGuid();
        database.ApiKeys.Add(new ApiKey { Id = key, Verifier = new string('A', 64), CreatedAt = now });
        database.Submissions.Add(new Submission
        {
            Id = id,
            RequestId = Guid.NewGuid(),
            AcceptingInstanceId = owner,
            ApiKeyId = key,
            Mode = mode,
            Status = ExecutionStatus.Queued,
            ModelGroup = "default",
            RequiredCapabilities = [],
            SourceSystem = "integration",
            RequestBody = "{}",
            AcceptedAt = now,
            NextAttemptAt = now,
            Callback = mode == SubmissionMode.Asynchronous ? new CallbackDelivery
            {
                Id = Guid.NewGuid(),
                SubmissionId = id,
                Destination = "https://callbacks.example",
                Status = DeliveryStatus.WaitingForOutcome
            } : null
        });
        await database.SaveChangesAsync(token);

        return (connectionString, owner, id);
    }

    private static TokueueDbContext OpenContext(string connectionString) =>
        new(new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options);

    private sealed class CancelAfterDeferring(CancellationTokenSource caller) : DbCommandInterceptor
    {
        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"DispatchAttempts\"", StringComparison.Ordinal))
            {
                await caller.CancelAsync();
            }
            return result;
        }
    }

    private static DispatchAttempt Attempt(Guid submission, Guid owner, DateTimeOffset start) => new()
    {
        Id = Guid.NewGuid(),
        SubmissionId = submission,
        ExecutingInstanceId = owner,
        NodeId = "local",
        ModelId = "local",
        StartedAt = start,
        Status = DispatchStatus.Started
    };
}
