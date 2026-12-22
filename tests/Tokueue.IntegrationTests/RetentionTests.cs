using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Api;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class RetentionTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private string connectionString = null!;

    public async ValueTask InitializeAsync() => connectionString = await postgres.CreateDatabaseAsync(TestCancellation);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_default_host_starts_without_scheduling_purges()
    {
        var clock = new ManualClock();
        await using var api = Start(clock);
        using var client = api.CreateClient();
        await SeedAsync(new Row(1, "old", ExecutionStatus.Succeeded, Now.AddYears(-1)));
        var worker = api.Services.GetServices<IHostedService>().OfType<RetentionWorker>().Should().ContainSingle().Which;
        await worker.ExecuteTask!.WaitAsync(Deadline, TestCancellation);
        clock.HasTimer.Should().BeFalse();
        (await RemainingAsync()).Should().Equal("old");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Upgrading_milestone_five_preserves_recovery_budgets_callback_identity_and_retention(int retryBudget)
    {
        await SeedMilestoneFiveAsync();
        var preservedBeforeUpgrade = await PreservedLegacyStateAsync();
        var clock = new ManualClock();
        await using (var upgraded = Start(clock,
            ("Routing:AsyncExecution:MaxInterruptedRetries", retryBudget.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("Callbacks:Delivery:MaxAttempts", "3")))
        {
            using var client = upgraded.CreateClient();
            var worker = upgraded.Services.GetServices<IHostedService>().OfType<RetentionWorker>().Should().ContainSingle().Which;
            await worker.ExecuteTask!.WaitAsync(Deadline, TestCancellation);
            clock.HasTimer.Should().BeFalse();
            (await ScalarAsync<bool>("""SELECT to_regclass('"DispatchAttempts"') IS NULL """)).Should().BeTrue();
            (await RemainingAsync()).Should().HaveCount(12);
            (await PreservedLegacyStateAsync()).Should().Be(preservedBeforeUpgrade);

            await using var database = OpenDatabase();
            var rows = await database.Submissions.Include(item => item.Callback)
                .ToDictionaryAsync(item => item.SourceSystem, TestCancellation);
            foreach (var synchronous in rows.Values.Where(row => row.Mode == SubmissionMode.Synchronous))
            {
                synchronous.RequestBody.Should().BeNull();
                synchronous.Outcome.Should().BeNull();
                synchronous.PromptCacheKey.Should().BeNull();
            }
            rows["queued-deferred"].Status.Should().Be(ExecutionStatus.Queued);
            rows["queued-deferred"].InterruptedRetries.Should().Be(1);
            foreach (var name in new[] { "sync-queued", "sync-inflight" })
            {
                var submission = rows[name];
                submission.Status.Should().Be(ExecutionStatus.Abandoned);
                submission.NextAttemptAt.Should().BeNull();
                submission.CompletedAt.Should().NotBeNull();
                submission.Outcome.Should().BeNull();
            }
            AssertInterrupted(rows["inflight-budget-used"]);
            rows["inflight-budget-used"].InterruptedRetries.Should().Be(1);
            foreach (var name in new[] { "inflight", "inflight-without-attempt-row" })
            {
                var submission = rows[name];
                submission.InterruptedRetries.Should().Be(retryBudget);
                if (retryBudget == 0)
                {
                    AssertInterrupted(submission);
                }
                else
                {
                    submission.Status.Should().Be(ExecutionStatus.Queued);
                    submission.NextAttemptAt.Should().NotBeNull();
                    submission.CompletedAt.Should().BeNull();
                    submission.Outcome.Should().BeNull();
                    submission.Callback!.Status.Should().Be(DeliveryStatus.WaitingForOutcome);
                }
            }
            var interruptedDelivery = rows["callback-inflight"].Callback!;
            interruptedDelivery.Status.Should().Be(DeliveryStatus.Pending);
            interruptedDelivery.AttemptCount.Should().Be(2);
            interruptedDelivery.LastError.Should().Be("interrupted");
            interruptedDelivery.NextAttemptAt.Should().NotBeNull();
            var finalDelivery = rows["callback-final-inflight"].Callback!;
            finalDelivery.Status.Should().Be(DeliveryStatus.Exhausted);
            finalDelivery.AttemptCount.Should().Be(3);
            finalDelivery.LastError.Should().Be("interrupted");
            finalDelivery.CompletedAt.Should().NotBeNull();
            finalDelivery.NextAttemptAt.Should().BeNull();

            (await ScalarAsync<long>("""
                SELECT count(*) FROM "CallbackDeliveries" d JOIN "Submissions" s ON s."Id" = d."SubmissionId"
                WHERE d."Id" = md5('callback-' || s."SourceSystem")::uuid
                    AND s."Id" = md5('submission-' || s."SourceSystem")::uuid
                    AND s."RequestId" = md5('request-' || s."SourceSystem")::uuid
                    AND d."Destination" = 'https://callback.test/receive'
                """)).Should().Be(9);
        }

        await ExecuteAsync("""
            UPDATE "Submissions" SET "Status" = 'Dispatching', "NextAttemptAt" = NULL
            WHERE "SourceSystem" = 'queued-deferred' OR
                ("SourceSystem" IN ('inflight', 'inflight-without-attempt-row') AND "Status" = 'Queued')
            """);
        var restartClock = new ManualClock();
        await using var restarted = Start(restartClock, ("Retention:Enabled", "true"),
            ("Routing:AsyncExecution:MaxInterruptedRetries", "1"), ("Callbacks:Delivery:MaxAttempts", "3"));
        using var restartedClient = restarted.CreateClient();
        await using var recoveredDatabase = OpenDatabase();
        var recovered = await recoveredDatabase.Submissions.Include(item => item.Callback).ToArrayAsync(TestCancellation);
        foreach (var submission in recovered.Where(item => item.SourceSystem is "queued-deferred" or "inflight" or
            "inflight-budget-used" or "inflight-without-attempt-row"))
        {
            AssertInterrupted(submission);
        }

        await restartClock.TickAsync(DateTimeOffset.UtcNow);
        await ObserveAsync(9);
        (await RemainingAsync()).Should().BeEquivalentTo([
            "queued-deferred", "sync-queued", "sync-inflight", "inflight", "inflight-without-attempt-row", "inflight-budget-used",
            "pending-outcome", "callback-inflight", "callback-final-inflight"
        ]);
        (await recoveredDatabase.CallbackDeliveries.CountAsync(TestCancellation)).Should().Be(7);
    }

    [Fact]
    public async Task Retiring_attempt_history_preserves_a_retry_consumed_by_submission_recovery()
    {
        const string recoveryMigration = "20261205153711_SubmissionRecovery";
        var id = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        await using (var predecessor = OpenDatabase())
        {
            await predecessor.Database.MigrateAsync(recoveryMigration, TestCancellation);
            // The predecessor schema predates encrypted credentials and validator settings.
            var keyId = Guid.NewGuid();
            await predecessor.Database.ExecuteSqlAsync($"""
                INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt") VALUES ({keyId}, 'legacy-key', {Now})
                """, TestCancellation);
            predecessor.DatabaseInitializations.Add(new DatabaseInitialization { Id = 1, InitializedAt = Now });
            predecessor.Submissions.Add(new Submission
            {
                Id = id,
                RequestId = Guid.NewGuid(),
                AcceptingInstanceId = Guid.NewGuid(),
                ApiKeyId = keyId,
                Mode = SubmissionMode.Asynchronous,
                Status = ExecutionStatus.Dispatching,
                ModelGroup = "default",
                RequiredCapabilities = [],
                SourceSystem = "interrupted-replay",
                RequestBody = """{"model":"default","messages":[{"role":"user","content":"Legacy request"}]}""",
                AcceptedAt = Now
            });
            await predecessor.SaveChangesAsync(TestCancellation);
            await predecessor.Database.ExecuteSqlAsync($"""
                INSERT INTO "CallbackDeliveries" ("Id", "SubmissionId", "Destination", "Status", "AttemptCount")
                VALUES ({deliveryId}, {id}, 'https://callback.test/receive', 'WaitingForOutcome', 0)
                """, TestCancellation);

            // This legacy marker has no matching attempt row. The first restart grants and records one retry.
            await using var transaction = await predecessor.Database.BeginTransactionAsync(TestCancellation);
            var recovery = await SubmissionStore.RecoverAsynchronousSubmissionsAsync(predecessor, "{}", Now.AddSeconds(1),
                maxInterruptedRetries: 1, TestCancellation);
            recovery.Should().Be((0, 1));
            await transaction.CommitAsync(TestCancellation);
            await predecessor.Database.ExecuteSqlAsync($"""
                UPDATE "Submissions" SET "Status" = 'Dispatching', "NextAttemptAt" = NULL
                    WHERE "Id" = {id} AND "Status" = 'Queued' AND "InterruptedRetries" = 1;
                INSERT INTO "DispatchAttempts" ("Id", "SubmissionId", "ExecutingInstanceId", "NodeId", "ModelId", "Status", "StartedAt")
                    SELECT gen_random_uuid(), "Id", "AcceptingInstanceId", 'legacy-node', 'legacy-model', 'Started', {Now.AddSeconds(2)}
                    FROM "Submissions" WHERE "Id" = {id};
                """, TestCancellation);
            (await ScalarAsync<long>("""SELECT count(*) FROM "DispatchAttempts" WHERE "Status" = 'Interrupted' """)).Should().Be(0);
        }

        await using var api = Start(new ManualClock(), ("Routing:AsyncExecution:MaxInterruptedRetries", "1"));
        using var client = api.CreateClient();
        (await ScalarAsync<bool>("""SELECT to_regclass('"DispatchAttempts"') IS NULL """)).Should().BeTrue();
        await using var upgraded = OpenDatabase();
        var submission = await upgraded.Submissions.Include(item => item.Callback).SingleAsync(TestCancellation);
        AssertInterrupted(submission);
        submission.InterruptedRetries.Should().Be(1);
        submission.Callback!.Id.Should().Be(deliveryId);
    }

    private static void AssertInterrupted(Submission submission)
    {
        submission.Status.Should().Be(ExecutionStatus.Failed);
        submission.NextAttemptAt.Should().BeNull();
        submission.CompletedAt.Should().NotBeNull();
        using var outcome = System.Text.Json.JsonDocument.Parse(submission.Outcome!);
        outcome.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("execution_interrupted");
        submission.Callback!.Status.Should().Be(DeliveryStatus.Pending);
        submission.Callback.NextAttemptAt.Should().Be(submission.CompletedAt);
        submission.Callback.AttemptCount.Should().Be(0);
    }

    [Fact]
    public async Task Purge_requires_terminal_execution_and_mature_terminal_delivery_and_cascades_only_eligible_work()
    {
        var clock = new ManualClock();
        await using var api = Start(clock, ("Retention:Enabled", "true"));
        using var client = api.CreateClient();
        var fulfilled = Now.AddDays(-7);
        var exhausted = Now.AddDays(-30);
        await SeedAsync(
            new Row(1, "sync-due", ExecutionStatus.Succeeded, fulfilled),
            new Row(2, "sync-abandoned", ExecutionStatus.Abandoned, fulfilled.AddSeconds(-1)),
            new Row(3, "sync-young", ExecutionStatus.Failed, fulfilled.AddSeconds(1)),
            new Row(4, "sync-no-timestamp", ExecutionStatus.Succeeded, null),
            new Row(5, "sync-queued", ExecutionStatus.Queued, fulfilled),
            new Row(6, "sync-dispatching", ExecutionStatus.Dispatching, fulfilled),
            new Row(7, "async-due", ExecutionStatus.Succeeded, fulfilled, DeliveryStatus.Delivered, fulfilled),
            new Row(8, "async-young-delivery", ExecutionStatus.Succeeded, fulfilled, DeliveryStatus.Delivered, fulfilled.AddSeconds(1)),
            new Row(9, "async-young-execution", ExecutionStatus.Succeeded, fulfilled.AddSeconds(1), DeliveryStatus.Delivered, fulfilled),
            new Row(10, "exhausted-due", ExecutionStatus.Failed, exhausted, DeliveryStatus.Exhausted, exhausted),
            new Row(11, "exhausted-inspection-period", ExecutionStatus.Failed, exhausted, DeliveryStatus.Exhausted, exhausted.AddSeconds(1)),
            new Row(12, "delivery-pending", ExecutionStatus.Succeeded, exhausted, DeliveryStatus.Pending, exhausted),
            new Row(13, "delivery-active", ExecutionStatus.Succeeded, exhausted, DeliveryStatus.Delivering, exhausted),
            new Row(14, "delivery-waiting", ExecutionStatus.Succeeded, exhausted, DeliveryStatus.WaitingForOutcome, exhausted),
            new Row(15, "delivery-no-timestamp", ExecutionStatus.Succeeded, exhausted, DeliveryStatus.Delivered),
            new Row(16, "execution-retry-scheduled", ExecutionStatus.Failed, exhausted, DeliveryStatus.Exhausted, exhausted,
                ExecutionRetry: Now.AddMinutes(1)),
            new Row(17, "delivery-retry-scheduled", ExecutionStatus.Failed, exhausted, DeliveryStatus.Exhausted, exhausted,
                DeliveryRetry: Now.AddMinutes(1)),
            new Row(18, "async-no-callback", ExecutionStatus.Succeeded, exhausted, Asynchronous: true));

        await clock.TickAsync(Now);
        await ObserveAsync(14);
        (await RemainingAsync()).Should().BeEquivalentTo([
            "sync-young", "sync-no-timestamp", "sync-queued", "sync-dispatching", "async-young-delivery",
            "async-young-execution", "exhausted-inspection-period", "delivery-pending", "delivery-active", "delivery-waiting",
            "delivery-no-timestamp", "execution-retry-scheduled", "delivery-retry-scheduled", "async-no-callback"
        ]);
        await using var database = OpenDatabase();
        (await database.CallbackDeliveries.CountAsync(TestCancellation)).Should().Be(9);
        (await database.ApiKeys.CountAsync(TestCancellation)).Should().Be(1);
        (await database.DatabaseInitializations.CountAsync(TestCancellation)).Should().Be(1);
    }

    [Fact]
    public async Task Each_tick_deletes_at_most_one_stable_batch_and_database_overrides_survive_restart()
    {
        var initial = new ManualClock();
        var overdue = Now.AddDays(-15);
        await using (var setup = Start(initial))
        {
            using var client = setup.CreateClient();
            await SeedAsync(
                new Row(5, "later", ExecutionStatus.Succeeded, overdue.AddDays(1)),
                new Row(3, "equal-third", ExecutionStatus.Succeeded, overdue),
                new Row(2, "equal-second", ExecutionStatus.Succeeded, overdue),
                new Row(1, "equal-first", ExecutionStatus.Failed, overdue),
                new Row(4, "new", ExecutionStatus.Succeeded, Now));
            await ExecuteAsync("""
                INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES
                    ('Retention:Enabled', 'true'), ('Retention:BatchSize', '2'), ('Retention:PollIntervalSeconds', '15')
                """);
        }

        var firstClock = new ManualClock();
        await using (var first = Start(firstClock, ("Retention:Enabled", "false"), ("Retention:BatchSize", "1")))
        {
            using var client = first.CreateClient();
            await firstClock.TickAsync(Now);
            await ObserveAsync(3);
            firstClock.Period.Should().Be(TimeSpan.FromSeconds(15));
            (await RemainingAsync()).Should().BeEquivalentTo(["equal-third", "later", "new"]);
        }

        var restartClock = new ManualClock();
        await using var restarted = Start(restartClock);
        using var restartedClient = restarted.CreateClient();
        await restartClock.TickAsync(Now.AddSeconds(15));
        await ObserveAsync(1);
        (await RemainingAsync()).Should().Equal("new");
        await using var database = OpenDatabase();
        (await database.RoutingOverrides.CountAsync(TestCancellation)).Should().Be(3);
    }

    [Fact]
    public async Task An_invalid_persisted_retention_setting_prevents_startup()
    {
        await using (var setup = Start(new ManualClock()))
        {
            using var client = setup.CreateClient();
            await ExecuteAsync("""
                INSERT INTO "RoutingOverrides" ("Key", "Value") VALUES ('Retention:FulfilledDays', '0')
                """);
        }
        await using var invalid = Start(new ManualClock(), ("Retention:FulfilledDays", "7"));
        Assert.Throws<InvalidOperationException>(() => invalid.CreateClient()).Message.Should().Contain("Retention:FulfilledDays");
    }

    [Fact]
    public async Task A_rejected_batch_rolls_back_and_the_next_tick_retries_after_storage_recovers()
    {
        var clock = new ManualClock();
        using var logs = new WorkerLogs();
        await using var api = Start(clock, ("Retention:Enabled", "true")).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        await SeedAsync(
            new Row(1, "old", ExecutionStatus.Succeeded, Now.AddDays(-8)),
            new Row(2, "refused", ExecutionStatus.Succeeded, Now.AddDays(-8)));
        await ExecuteAsync("""
            CREATE FUNCTION refuse_retention() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF OLD."SourceSystem" = 'refused' THEN RAISE EXCEPTION 'private fixture diagnostics'; END IF;
                RETURN OLD;
            END;
            $$;
            CREATE TRIGGER reject_retention BEFORE DELETE ON "Submissions"
                FOR EACH ROW EXECUTE FUNCTION refuse_retention();
            """);

        await clock.TickAsync(Now);
        await logs.StorageFailure.Task.WaitAsync(Deadline, TestCancellation);
        (await RemainingAsync()).Should().Equal("old", "refused");
        logs.Messages.Should().NotContain(message => message.Contains("private fixture diagnostics", StringComparison.Ordinal));
        await ExecuteAsync("""DROP TRIGGER reject_retention ON "Submissions"; DROP FUNCTION refuse_retention()""");
        await clock.TickAsync(Now.AddHours(1));
        await ObserveAsync(0);
    }

    [Fact]
    public async Task Shutdown_cancels_a_blocked_PostgreSQL_batch_and_a_later_host_can_retry_it()
    {
        var clock = new ManualClock();
        await using (var api = Start(clock, ("Retention:Enabled", "true")))
        {
            using var client = api.CreateClient();
            await SeedAsync(new Row(1, "old", ExecutionStatus.Succeeded, Now.AddDays(-8)));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestCancellation);
            await using var transaction = await connection.BeginTransactionAsync(TestCancellation);
            await using var rowLock = new NpgsqlCommand("""SELECT 1 FROM "Submissions" FOR UPDATE""", connection, transaction);
            await rowLock.ExecuteNonQueryAsync(TestCancellation);
            await clock.TickAsync(Now);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
            timeout.CancelAfter(Deadline);
            await using var observer = new NpgsqlConnection(connectionString);
            await observer.OpenAsync(timeout.Token);
            await using var blocked = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database()
                    AND wait_event_type = 'Lock' AND query LIKE 'DELETE FROM "Submissions"%')
                """, observer);
            while (!(bool)(await blocked.ExecuteScalarAsync(timeout.Token))!)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }
            await api.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            (await RemainingAsync()).Should().Equal("old");
            await transaction.RollbackAsync(TestCancellation);
        }

        var restartClock = new ManualClock();
        await using var restarted = Start(restartClock, ("Retention:Enabled", "true"));
        using var restartedClient = restarted.CreateClient();
        await restartClock.TickAsync(Now.AddHours(1));
        await ObserveAsync(0);
    }

    private WebApplicationFactory<Program> Start(ManualClock clock, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", "retention-test-key");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                settings.Select(setting => KeyValuePair.Create<string, string?>(setting.Key, setting.Value))));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                foreach (var type in new[] { typeof(FleetDispatch), typeof(FleetObserver), typeof(CallbackDeliveryWorker) })
                {
                    services.Remove(services.Single(service => service.ImplementationType == type));
                }
            });
        });

    private async Task SeedAsync(params Row[] rows)
    {
        await using var database = OpenDatabase();
        var key = await database.ApiKeys.Select(item => item.Id).SingleAsync(TestCancellation);
        foreach (var row in rows)
        {
            var asynchronous = row.Callback.HasValue || row.Asynchronous;
            var id = new Guid(row.Id, 0, 0, new byte[8]);
            database.Submissions.Add(new Submission
            {
                Id = id,
                RequestId = Guid.NewGuid(),
                AcceptingInstanceId = Guid.NewGuid(),
                ApiKeyId = key,
                Mode = asynchronous ? SubmissionMode.Asynchronous : SubmissionMode.Synchronous,
                Status = row.Execution,
                ModelGroup = "default",
                SourceSystem = row.Name,
                RequestBody = asynchronous ? "{}" : null,
                Outcome = asynchronous ? "{}" : null,
                RequiredCapabilities = [],
                AcceptedAt = Now.AddYears(-2),
                NextAttemptAt = row.ExecutionRetry,
                CompletedAt = row.ExecutionCompletedAt,
                Callback = row.Callback is { } status ? new CallbackDelivery
                {
                    Id = Guid.NewGuid(), SubmissionId = id, Destination = "https://callback.test/receive",
                    Status = status, CompletedAt = row.DeliveryCompletedAt, NextAttemptAt = row.DeliveryRetry
                } : null
            });
        }
        await database.SaveChangesAsync(TestCancellation);
    }

    private async Task<string[]> RemainingAsync()
    {
        await using var database = OpenDatabase();
        return await database.Submissions.OrderBy(item => item.Id).Select(item => item.SourceSystem).ToArrayAsync(TestCancellation);
    }

    private async Task ObserveAsync(int expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(Deadline);
        while ((await RemainingAsync()).Length != expected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private TokueueDbContext OpenDatabase() =>
        new(new DbContextOptionsBuilder<TokueueDbContext>().UseNpgsql(connectionString).Options);

    private async Task SeedMilestoneFiveAsync()
    {
        await using var database = OpenDatabase();
        await database.Database.MigrateAsync("20261204203221_PersistInferenceDemand", TestCancellation);
        await ExecuteAsync("""
            INSERT INTO "ApiKeys" ("Id", "Verifier", "CreatedAt") VALUES
                (md5('legacy-key')::uuid, 'legacy-key-verifier', '2026-01-01');
            INSERT INTO "DatabaseInitializations" ("Id", "InitializedAt") VALUES (1, '2026-01-01');

            WITH legacy(name, mode, execution, delivery, attempts) AS (VALUES
                ('queued-deferred', 'Asynchronous', 'Queued', 'WaitingForOutcome', 0),
                ('inflight', 'Asynchronous', 'Dispatching', 'WaitingForOutcome', 0),
                ('inflight-without-attempt-row', 'Asynchronous', 'Dispatching', 'WaitingForOutcome', 0),
                ('inflight-budget-used', 'Asynchronous', 'Dispatching', 'WaitingForOutcome', 0),
                ('sync-queued', 'Synchronous', 'Queued', NULL, 0),
                ('sync-inflight', 'Synchronous', 'Dispatching', NULL, 0),
                ('pending-outcome', 'Asynchronous', 'Succeeded', 'Pending', 2),
                ('callback-inflight', 'Asynchronous', 'Succeeded', 'Delivering', 2),
                ('callback-final-inflight', 'Asynchronous', 'Failed', 'Delivering', 3),
                ('delivered-old', 'Asynchronous', 'Succeeded', 'Delivered', 1),
                ('exhausted-old', 'Asynchronous', 'Failed', 'Exhausted', 3),
                ('completed-sync', 'Synchronous', 'Succeeded', NULL, 0)
            ), submissions AS (
                INSERT INTO "Submissions" ("Id", "RequestId", "AcceptingInstanceId", "ApiKeyId", "Mode", "Status",
                    "ModelGroup", "ExpectedLatency", "OneShot", "RequiredCapabilities", "SourceSystem", "PromptCacheKey", "RequestBody",
                    "AcceptedAt", "NextAttemptAt", "CompletedAt", "Outcome", "InputBytes", "EstimatedPromptTokens", "RequestedCompletionTokens")
                SELECT md5('submission-' || name)::uuid, md5('request-' || name)::uuid, md5('legacy-instance')::uuid,
                    md5('legacy-key')::uuid, mode, execution, 'default', 'Conversation', false, ARRAY[]::text[], name, 'cache-' || name,
                    '{"messages":[{"role":"user","content":"Legacy request"}]}', '2026-01-01',
                    CASE WHEN execution = 'Queued' THEN '2026-01-02'::timestamptz END,
                    CASE WHEN execution IN ('Succeeded', 'Failed') THEN '2026-01-03'::timestamptz END,
                    CASE WHEN execution IN ('Succeeded', 'Failed') THEN jsonb_build_object('legacy_result', name) END, 64, 20, 32
                FROM legacy RETURNING "Id", "SourceSystem"
            )
            INSERT INTO "CallbackDeliveries" ("Id", "SubmissionId", "Destination", "Status", "AttemptCount",
                "NextAttemptAt", "LastAttemptAt", "CompletedAt", "LastError")
            SELECT md5('callback-' || name)::uuid, "Id", 'https://callback.test/receive', delivery, attempts,
                CASE WHEN delivery = 'Pending' THEN '2026-01-06'::timestamptz END,
                CASE WHEN attempts > 0 THEN '2026-01-05'::timestamptz END,
                CASE WHEN delivery IN ('Delivered', 'Exhausted') THEN '2026-01-05'::timestamptz END,
                CASE WHEN attempts > 1 THEN 'legacy_callback_error' END
            FROM legacy JOIN submissions ON "SourceSystem" = name WHERE delivery IS NOT NULL;

            WITH attempts(name, status) AS (VALUES
                ('queued-deferred', 'Interrupted'), ('queued-deferred', 'Deferred'), ('inflight', 'Started'),
                ('inflight-budget-used', 'Interrupted'), ('inflight-budget-used', 'Started'), ('sync-inflight', 'Started'),
                ('pending-outcome', 'Succeeded'), ('callback-inflight', 'Succeeded'), ('callback-final-inflight', 'Failed'),
                -- A stale Started row must not hide the already committed outcome or delay retention.
                ('delivered-old', 'Started'), ('delivered-old', 'Succeeded'), ('exhausted-old', 'Failed'), ('completed-sync', 'Succeeded')
            )
            INSERT INTO "DispatchAttempts" ("Id", "SubmissionId", "ExecutingInstanceId", "NodeId", "ModelId", "Status", "StartedAt", "CompletedAt")
            SELECT gen_random_uuid(), "Id", "AcceptingInstanceId", 'legacy-node', 'legacy-model', status, '2026-01-01',
                CASE WHEN status <> 'Started' THEN '2026-01-01'::timestamptz END
            FROM attempts JOIN "Submissions" ON "SourceSystem" = name;
            """);
    }

    private Task<string> PreservedLegacyStateAsync() => ScalarAsync<string>("""
        SELECT jsonb_build_object(
            'submissions', jsonb_agg((to_jsonb(s) - 'InterruptedRetries') -
                CASE WHEN s."Mode" = 'Synchronous' THEN ARRAY['RequestBody','Outcome','PromptCacheKey'] ELSE ARRAY[]::text[] END ORDER BY s."Id"),
            'deliveries', jsonb_agg(to_jsonb(d) - ARRAY['RejectionBody','RejectionStatus','RejectionContentType'] ORDER BY d."Id") FILTER (WHERE d."Id" IS NOT NULL AND
                s."SourceSystem" NOT IN ('callback-inflight', 'callback-final-inflight')))
        FROM "Submissions" s LEFT JOIN "CallbackDeliveries" d ON d."SubmissionId" = s."Id"
        WHERE s."SourceSystem" IN ('queued-deferred', 'pending-outcome', 'delivered-old', 'exhausted-old', 'completed-sync',
            'callback-inflight', 'callback-final-inflight')
        """);

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(TestCancellation))!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestCancellation);
    }

    private sealed record Row(int Id, string Name, ExecutionStatus Execution, DateTimeOffset? ExecutionCompletedAt,
        DeliveryStatus? Callback = null, DateTimeOffset? DeliveryCompletedAt = null, DateTimeOffset? ExecutionRetry = null,
        DateTimeOffset? DeliveryRetry = null, bool Asynchronous = false);

    private sealed class ManualClock : TimeProvider
    {
        private long ticks = Now.UtcTicks;
        private readonly TaskCompletionSource<PulseTimer> timer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasTimer => timer.Task.IsCompleted;
        public TimeSpan Period { get; private set; }
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var pulse = new PulseTimer(callback, state);
            Period = period;
            timer.SetResult(pulse);
            return pulse;
        }

        public async Task TickAsync(DateTimeOffset now)
        {
            Interlocked.Exchange(ref ticks, now.UtcTicks);
            (await timer.Task.WaitAsync(Deadline, TestCancellation)).Tick();
        }

        private sealed class PulseTimer(TimerCallback callback, object? state) : ITimer
        {
            public void Tick() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class WorkerLogs : ILoggerProvider, ILogger
    {
        public TaskCompletionSource StorageFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Enqueue(message + exception);
            if (message.Contains("Submission retention storage failed", StringComparison.Ordinal))
            {
                StorageFailure.TrySetResult();
            }
        }
    }
}
