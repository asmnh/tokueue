using System.Data.Common;
using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokueue.Api;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class DispatchTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task A_crash_after_the_marker_or_after_the_reply_delivers_uncertainty_without_another_send(
        bool replyReceived, int priorCalls)
    {
        var beforeSend = new PauseAfterMarkerCommit();
        var afterReply = new PauseDispatchCommit(DispatchStatus.Succeeded);
        var paused = replyReceived ? afterReply.Started.Task : beforeSend.Committed.Task;
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        Guid submission;
        Guid delivery;
        await using (var original = Start(backend, replyReceived ? afterReply : beforeSend))
        {
            using var client = original.CreateClient();
            using var response = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
            submission = await ReadSubmissionId(response);
            try
            {
                await paused.WaitAsync(Deadline, TestCancellation);
                backend.CallCount.Should().Be(priorCalls);
                (await Scalar<string>("""SELECT "Status" FROM "Submissions" WHERE "Id" = @id AND "Outcome" IS NULL """, submission))
                    .Should().Be("Dispatching");
                delivery = await Scalar<Guid>("""
                    SELECT "Id" FROM "CallbackDeliveries" WHERE "SubmissionId" = @id AND "Status" = 'WaitingForOutcome'
                    """, submission);
                await original.DisposeAsync().AsTask().WaitAsync(Deadline, TestCancellation);
            }
            finally
            {
                beforeSend.Resume.TrySetResult();
                afterReply.Resume.TrySetResult();
            }
        }

        await using var restarted = Start(backend);
        using var connected = restarted.CreateClient();
        (await Scalar<long>("""
            SELECT count(*) FROM "Submissions" s JOIN "CallbackDeliveries" c ON c."SubmissionId" = s."Id"
            WHERE c."Id" = @id AND c."Status" = 'Pending' AND s."Status" = 'Failed'
                AND s."Outcome"->'error'->>'code' = 'execution_interrupted'
            """, delivery)).Should().Be(1);
        restarted.Services.GetRequiredService<SynchronousScheduler>().Wake();
        backend.CallCount.Should().Be(priorCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PostgreSQL_loss_at_the_marker_prevents_an_unconfirmed_backend_send(bool asynchronous, bool markerCommitted)
    {
        using var logs = new DispatchLogs();
        var outage = new LoseDatabaseAtMarker(markerCommitted, () => postgres.DisableConnectionsAsync(connectionString, TestCancellation));
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, outage).WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();
        var pending = Complete(client, asynchronous: asynchronous, cancellationToken: TestCancellation);
        try
        {
            await outage.Offline.Task.WaitAsync(Deadline, TestCancellation);
            using var accepted = await pending;
            accepted.StatusCode.Should().Be(asynchronous ? HttpStatusCode.Created : HttpStatusCode.ServiceUnavailable);
            if (!asynchronous)
            {
                (await ReadErrorCode(accepted)).Should().Be("storage_unavailable");
            }
            await Observe(() => Task.FromResult(logs.Messages.Any(message => message.Contains("Dispatch storage failed for confirm"))));
            backend.CallCount.Should().Be(0);
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }

        if (asynchronous)
        {
            await Observe("""
                SELECT count(*) FROM "Submissions" s JOIN "CallbackDeliveries" c ON c."SubmissionId" = s."Id"
                WHERE s."Status" = 'Succeeded' AND c."Status" = 'Pending' AND s."InterruptedRetries" = 0
                """, 1);
            backend.CallCount.Should().Be(1);
            if (markerCommitted)
            {
                await Scalar<int>("""
                    UPDATE "CallbackDeliveries" SET "Status" = 'Delivered', "CompletedAt" = CURRENT_TIMESTAMP, "NextAttemptAt" = NULL
                    RETURNING 1
                    """);
                var cutoff = DateTimeOffset.UtcNow.AddDays(1);
                (await api.Services.GetRequiredService<RetentionStore>().PurgeBatchAsync(cutoff, cutoff, 10, TestCancellation))
                    .Should().Be(1);
            }
        }
        else
        {
            await Observe("""
                SELECT count(*) FROM "Submissions"
                WHERE "Status" = 'Failed' AND "Outcome"->'error'->>'code' = 'storage_unavailable'
                """, 1);
            backend.CallCount.Should().Be(0);
        }
    }

    [Fact]
    public async Task An_unconfirmed_asynchronous_admission_never_returns_created()
    {
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend);
        using var client = api.CreateClient();
        await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        try
        {
            using var response = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadErrorCode(response)).Should().Be("storage_unavailable");
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }
        (await Scalar<long>("""SELECT count(*) FROM "Submissions" """)).Should().Be(0);
        (await Scalar<long>("""SELECT count(*) FROM "CallbackDeliveries" """)).Should().Be(0);
        backend.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_new_observation_after_marker_commit_redirects_the_unsent_request(bool movedAlias, bool outageDuringUndo)
    {
        var marker = new PauseAfterMarkerCommit();
        using var logs = new DispatchLogs();
        await using var primary = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var alternate = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(primary, marker).WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Nodes:alternate:BaseUrl"] = alternate.Address,
                ["Routing:Models:local:Nodes"] = "local,alternate"
            }));
            builder.ConfigureServices(services => services.Remove(
                services.Single(service => service.ImplementationType == typeof(FleetObserver))));
        });
        using var client = api.CreateClient();
        var observations = api.Services.GetRequiredService<DispatchObservations>();
        var first = new DispatchPair("local", "local");
        var second = new DispatchPair("alternate", "local");
        observations.Publish(new Dictionary<DispatchPair, DispatchObservation>
        {
            [first] = new(CanonicalModel: "backend-model"),
            [second] = new(CanDispatch: false)
        });
        var pending = Complete(client, cancellationToken: TestCancellation);
        try
        {
            await marker.Committed.Task.WaitAsync(Deadline, TestCancellation);
            observations.Publish(new Dictionary<DispatchPair, DispatchObservation>
            {
                [first] = movedAlias ? new(CanonicalModel: "new-model") : new(CanDispatch: false),
                [second] = new(CanonicalModel: "backend-model")
            });
            if (outageDuringUndo)
            {
                await postgres.DisableConnectionsAsync(connectionString, TestCancellation);
            }
            marker.Resume.TrySetResult();
            if (outageDuringUndo)
            {
                await Observe(() => Task.FromResult(logs.Messages.Any(message => message.Contains("Dispatch storage failed for requeue_unsent"))));
                primary.CallCount.Should().Be(0);
                alternate.CallCount.Should().Be(0);
            }
        }
        finally
        {
            marker.Resume.TrySetResult();
            if (outageDuringUndo)
            {
                await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
            }
        }
        using var result = await pending;
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.CallCount.Should().Be(0);
        alternate.CallCount.Should().Be(1);
        (await Scalar<int>("""SELECT "InterruptedRetries" FROM "Submissions" """)).Should().Be(0);
    }

    [Fact]
    public async Task Disconnect_cannot_send_while_caller_token_cancellation_is_propagating()
    {
        var marker = new PauseAfterMarkerCommit();
        var payload = new PausePayloadRead();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, marker).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<TokueueDbContext>(options => options.AddInterceptors(payload))));
        api.UseKestrel();
        using var client = api.CreateClient();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        using var releaseParentToken = new ManualResetEventSlim();
        var parentTokenPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Complete(client, cancellationToken: disconnect.Token);
        try
        {
            await payload.Started.Task.WaitAsync(Deadline, TestCancellation);
            var id = await Scalar<Guid>("""SELECT "Id" FROM "Submissions" """);
            var waiter = api.Services.GetRequiredService<SynchronousScheduler>().GetLive(id)!;
            using var registration = waiter.Cancellation.Register(() =>
            {
                parentTokenPaused.TrySetResult();
                releaseParentToken.Wait(Deadline);
            });
            payload.Resume.TrySetResult();
            await marker.Committed.Task.WaitAsync(Deadline, TestCancellation);
            await disconnect.CancelAsync();
            await parentTokenPaused.Task.WaitAsync(Deadline, TestCancellation);
            var capacity = api.Services.GetRequiredService<DispatchCapacity>();
            var node = new Uri(backend.Address);
            try
            {
                capacity.IsReserved(node, "backend-model").Should().BeTrue();
                marker.Resume.TrySetResult();
                await Observe(() => Task.FromResult(!capacity.IsReserved(node, "backend-model")));
                backend.CallCount.Should().Be(0);
            }
            finally
            {
                releaseParentToken.Set();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally
        {
            releaseParentToken.Set();
            payload.Resume.TrySetResult();
            marker.Resume.TrySetResult();
        }
    }

    [Fact]
    public async Task Repeated_marker_write_failures_delay_scans_of_still_queued_work()
    {
        var failure = new FailMarkerCommit();
        var queries = new SubmissionReadQueries();
        var clock = new StepClock();
        await using var backend = await FakeBackend.StartAsync(_ => Task.FromResult((200, Completion)));
        await using var api = Start(backend, failure).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<TokueueDbContext>(options => options.AddInterceptors(queries));
        }));
        using var client = api.CreateClient();
        using var accepted = await Complete(client, asynchronous: true, cancellationToken: TestCancellation);
        await ReadSubmissionId(accepted);
        var scheduler = api.Services.GetRequiredService<SynchronousScheduler>();
        for (var failures = 1; failures <= 2; failures++)
        {
            await Observe(() => Task.FromResult(failure.Count == failures));
            await Observe("""
                SELECT count(*) FROM "Submissions" WHERE "Status" = 'Queued' AND "NextAttemptAt" > "AcceptedAt"
                """, 1);
            var scans = queries.Commands.Count;
            scheduler.Wake();
            await Observe(() => Task.FromResult(queries.Commands.Count > scans));
            failure.Count.Should().Be(failures);
            backend.CallCount.Should().Be(0);
            clock.Advance(TimeSpan.FromSeconds(1));
            scheduler.Wake();
        }
        await Observe("""SELECT count(*) FROM "Submissions" WHERE "Status" = 'Succeeded' AND "InterruptedRetries" = 0 """, 1);
        backend.CallCount.Should().Be(1);
    }

    private sealed class FailMarkerCommit : DbTransactionInterceptor
    {
        private int count;
        public int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<DispatchAttempt>().Any(attempt => attempt.Entity.Status == DispatchStatus.Started) &&
                Interlocked.Increment(ref count) <= 2)
            {
                throw new Npgsql.NpgsqlException("The marker failed before COMMIT while PostgreSQL was still reachable.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PauseAfterMarkerCommit : DbTransactionInterceptor
    {
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<DispatchAttempt>().Any(attempt => attempt.Entity.Status == DispatchStatus.Started))
            {
                Committed.TrySetResult();
                await Resume.Task.WaitAsync(Deadline, cancellationToken);
            }
        }
    }

    private sealed class LoseDatabaseAtMarker(bool committed, Func<Task> disable) : DbTransactionInterceptor
    {
        private int activated;
        public TaskCompletionSource Offline { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!committed)
            {
                await DisableAtMarkerAsync(eventData);
            }
            return result;
        }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (committed && await DisableAtMarkerAsync(eventData))
            {
                throw new Npgsql.NpgsqlException("Lost the committed dispatch marker acknowledgment.");
            }
        }

        private async Task<bool> DisableAtMarkerAsync(DbContextEventData eventData)
        {
            if (!eventData.Context!.ChangeTracker.Entries<DispatchAttempt>().Any(attempt => attempt.Entity.Status == DispatchStatus.Started) ||
                Interlocked.Exchange(ref activated, 1) != 0)
            {
                return false;
            }
            await disable();
            Offline.TrySetResult();
            return true;
        }
    }
}
