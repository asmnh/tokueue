using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class SubmissionStoreTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    [Theory]
    [InlineData(SubmissionMode.Synchronous, "prompt", null, null)]
    [InlineData(SubmissionMode.Synchronous, null, "{}", null)]
    [InlineData(SubmissionMode.Synchronous, null, null, "cache")]
    [InlineData(SubmissionMode.Asynchronous, null, null, null)]
    public async Task Database_rejects_payload_columns_that_do_not_match_the_execution_mode(
        SubmissionMode mode, string? body, string? result, string? cacheKey)
    {
        var token = TestContext.Current.CancellationToken;
        var (connectionString, _, id) = await SeedAsync(token, mode);
        await using var database = OpenContext(connectionString);
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            database.Submissions.Where(item => item.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.RequestBody, body)
                .SetProperty(item => item.Outcome, result)
                .SetProperty(item => item.PromptCacheKey, cacheKey), token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal("CK_Submissions_PayloadByMode", failure.ConstraintName);
    }

    [Fact]
    public async Task A_pre_migration_asynchronous_row_can_dispatch_and_finish_with_the_original_delivery()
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
        var current = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        current.Demand.Should().Be(demand);
        (await DispatchStore.ReadLegacyPayloadAsync(database, id, token)).Should().BeNull();
        (await SubmissionStore.ReadQueuedPayloadAsync(database, current, token)).Should().Be(payload);

        var wrongMode = current with { Mode = SubmissionMode.Synchronous };
        var start = now.AddSeconds(1);
        (await SubmissionStore.ReadQueuedPayloadAsync(database, wrongMode, token)).Should().BeNull();
        (await SubmissionStore.MarkDispatchingAsync(database, wrongMode, start, token, token)).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, current, start, token, token)).Should().BeTrue();
        (await SubmissionStore.MarkDispatchingAsync(database, current, start, token, token)).Should().BeFalse();
        (await SubmissionStore.ReadQueuedPayloadAsync(database, current, token)).Should().BeNull();
        (await database.CallbackDeliveries.AsNoTracking().SingleAsync(token)).Status.Should().Be(DeliveryStatus.WaitingForOutcome);

        var completedAt = start.AddSeconds(1);
        (await SubmissionStore.CompleteExecutionAsync(database, wrongMode, ExecutionStatus.Dispatching,
            ExecutionStatus.Succeeded, "{}", completedAt, token, token)).Should().Be(DispatchCompletion.Abandoned);
        (await SubmissionStore.CompleteExecutionAsync(database, current, ExecutionStatus.Queued,
            ExecutionStatus.Succeeded, "{}", completedAt, token, token)).Should().Be(DispatchCompletion.Abandoned);
        (await SubmissionStore.CompleteExecutionAsync(database, current, ExecutionStatus.Dispatching,
            ExecutionStatus.Succeeded, "{}", completedAt, token, token)).Should().Be(DispatchCompletion.Committed);
        (await SubmissionStore.CompleteExecutionAsync(database, current, ExecutionStatus.Dispatching,
            ExecutionStatus.Failed, "{\"unexpected\":true}", completedAt.AddSeconds(1), token, token)).Should().Be(DispatchCompletion.Abandoned);

        var callback = await database.CallbackDeliveries.AsNoTracking().SingleAsync(token);
        callback.Id.Should().Be(deliveryId);
        callback.Status.Should().Be(DeliveryStatus.Pending);
        callback.NextAttemptAt.Should().BeCloseTo(completedAt, TimeSpan.FromMilliseconds(1));
        var stored = await database.Submissions.AsNoTracking().SingleAsync(token);
        stored.AcceptingInstanceId.Should().Be(accepted);
        stored.Outcome.Should().Be("{}");
        stored.CompletedAt.Should().Be(callback.NextAttemptAt);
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
        var pending = await database.CallbackDeliveries.AsNoTracking().SingleAsync(token);
        pending.Id.Should().Be(delivery.Id);
        pending.Status.Should().Be(DeliveryStatus.Pending);
        pending.NextAttemptAt.Should().Be(stored.CompletedAt);
    }

    [Fact]
    public async Task An_unsent_marker_can_requeue_only_the_current_execution()
    {
        var token = TestContext.Current.CancellationToken;
        var (connectionString, owner, _) = await SeedAsync(token);
        await using var database = OpenContext(connectionString);
        var now = DateTimeOffset.UnixEpoch;
        var current = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        var staleRetry = current with { InterruptedRetries = current.InterruptedRetries + 1 };
        var wrongOwner = current with { Owner = Guid.NewGuid() };
        var delay = TimeSpan.FromSeconds(3);
        var retryRequestedAt = now.AddSeconds(1);
        var retryAt = retryRequestedAt + delay;

        (await SubmissionStore.MarkDispatchingAsync(database, wrongOwner, now, token, token)).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, staleRetry, now, token, token)).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, current, now, token, token)).Should().BeTrue();
        (await SubmissionStore.ReadSettledStatusAsync(database, current, token)).Should().Be(ExecutionStatus.Dispatching);
        (await SubmissionStore.RequeueUnsentAsync(database, staleRetry, now, delay, token)).Should().BeFalse();
        (await SubmissionStore.RequeueUnsentAsync(database, current, now, delay, token)).Should().BeTrue();
        (await SubmissionStore.RequeueUnsentAsync(database, current, retryRequestedAt, delay, token)).Should().BeTrue();

        var stored = await database.Submissions.AsNoTracking().SingleAsync(token);
        stored.Status.Should().Be(ExecutionStatus.Queued);
        stored.NextAttemptAt.Should().Be(retryAt);
        stored.Outcome.Should().BeNull();
        stored.CompletedAt.Should().BeNull();
        stored.InterruptedRetries.Should().Be(current.InterruptedRetries);

        (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle()
            .Which.CanDispatch(owner, retryAt.AddSeconds(-1)).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, current, retryAt.AddSeconds(-1), token, token)).Should().BeFalse();
        var ready = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;
        ready.CanDispatch(owner, retryAt).Should().BeTrue();
        ready.CanDispatch(Guid.NewGuid(), retryAt).Should().BeFalse();
        (await SubmissionStore.MarkDispatchingAsync(database, ready, retryAt, token, token)).Should().BeTrue();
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
    public async Task A_disconnect_during_the_dispatch_marker_write_rolls_back_the_transition()
    {
        var token = TestContext.Current.CancellationToken;
        using var caller = new CancellationTokenSource();
        var (connectionString, _, _) = await SeedAsync(token);
        var options = new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString)
            .AddInterceptors(new CancelAfterMarkingDispatching(caller)).Options;
        await using var database = new TokueueDbContext(options);
        var now = DateTimeOffset.UtcNow;
        var current = (await DispatchStore.ReadOutstandingAsync(database, token)).Should().ContainSingle().Which;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SubmissionStore.MarkDispatchingAsync(database, current, now, caller.Token, token));
        var stored = await database.Submissions.AsNoTracking().SingleAsync(token);
        stored.Status.Should().Be(ExecutionStatus.Queued);
        stored.NextAttemptAt.Should().Be(current.NextAttemptAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reconciliation_waits_for_an_unresolved_marker_or_terminal_write(bool claim)
    {
        const string outcome = """{"error":{"code":"model_not_eligible"}}""";
        var token = TestContext.Current.CancellationToken;
        var (connectionString, owner, id) = await SeedAsync(token);
        await using var original = OpenContext(connectionString);
        var current = (await DispatchStore.ReadOutstandingAsync(original, token)).Should().ContainSingle().Which;
        await using var transaction = await original.Database.BeginTransactionAsync(token);
        if (claim)
        {
            await original.Database.ExecuteSqlAsync($"""
                UPDATE "Submissions" SET "Status" = 'Dispatching', "NextAttemptAt" = NULL WHERE "Id" = {id}
                """, token);
        }
        else
        {
            await original.Database.ExecuteSqlAsync($"""
                UPDATE "Submissions" SET "Status" = 'Failed' WHERE "Id" = {id}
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
            ? await SubmissionStore.ReadSettledStatusAsync(retryDatabase, current, token) == ExecutionStatus.Dispatching
            : await DispatchStore.RefuseQueuedAsync(retryDatabase, owner, id, outcome, DateTimeOffset.UnixEpoch,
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
            RequestBody = mode == SubmissionMode.Asynchronous ? "{}" : null,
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

    private sealed class CancelAfterMarkingDispatching(CancellationTokenSource caller) : DbCommandInterceptor
    {
        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result > 0 && DispatchTransactionInterceptor.IsSubmissionTransition(command, ExecutionStatus.Dispatching))
            {
                await caller.CancelAsync();
            }
            return result;
        }
    }

}
