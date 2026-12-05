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
            new Row(18, "execution-attempt-active", ExecutionStatus.Succeeded, exhausted, StartedAttempt: true),
            new Row(19, "async-no-callback", ExecutionStatus.Succeeded, exhausted, Asynchronous: true));

        await clock.TickAsync(Now);
        await ObserveAsync(15);
        (await RemainingAsync()).Should().BeEquivalentTo([
            "sync-young", "sync-no-timestamp", "sync-queued", "sync-dispatching", "async-young-delivery",
            "async-young-execution", "exhausted-inspection-period", "delivery-pending", "delivery-active", "delivery-waiting",
            "delivery-no-timestamp", "execution-retry-scheduled", "delivery-retry-scheduled", "execution-attempt-active", "async-no-callback"
        ]);
        await using var database = OpenDatabase();
        (await database.DispatchAttempts.CountAsync(TestCancellation)).Should().Be(15);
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
        await using var database = OpenDatabase();
        (await database.DispatchAttempts.CountAsync(TestCancellation)).Should().Be(0);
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
            var id = new Guid(row.Id, 0, 0, new byte[8]);
            database.Submissions.Add(new Submission
            {
                Id = id,
                RequestId = Guid.NewGuid(),
                AcceptingInstanceId = Guid.NewGuid(),
                ApiKeyId = key,
                Mode = row.Callback.HasValue || row.Asynchronous ? SubmissionMode.Asynchronous : SubmissionMode.Synchronous,
                Status = row.Execution,
                ModelGroup = "default",
                SourceSystem = row.Name,
                RequestBody = "{}",
                Outcome = "{}",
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
            database.DispatchAttempts.Add(new DispatchAttempt
            {
                Id = Guid.NewGuid(), SubmissionId = id, ExecutingInstanceId = Guid.NewGuid(), ModelId = "local", NodeId = "local",
                Status = row.StartedAttempt ? DispatchStatus.Started : DispatchStatus.Succeeded, StartedAt = Now.AddYears(-2)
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

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestCancellation);
    }

    private sealed record Row(int Id, string Name, ExecutionStatus Execution, DateTimeOffset? ExecutionCompletedAt,
        DeliveryStatus? Callback = null, DateTimeOffset? DeliveryCompletedAt = null, DateTimeOffset? ExecutionRetry = null,
        DateTimeOffset? DeliveryRetry = null, bool StartedAttempt = false, bool Asynchronous = false);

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
