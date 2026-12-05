using System.Data.Common;
using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokueue.Core;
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostgreSQL_loss_at_the_marker_prevents_an_unconfirmed_backend_send(bool asynchronous)
    {
        using var logs = new DispatchLogs();
        var outage = new LoseDatabaseAtMarker(() => postgres.DisableConnectionsAsync(connectionString, TestCancellation));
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

    private sealed class LoseDatabaseAtMarker(Func<Task> disable) : DbCommandInterceptor
    {
        private int activated;
        public TaskCompletionSource Offline { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"Submissions\"", StringComparison.Ordinal) &&
                command.CommandText.Split("WHERE", 2)[0].Contains("\"Status\" = 'Dispatching'", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref activated, 1) == 0)
            {
                await disable();
                Offline.TrySetResult();
            }
            return result;
        }
    }
}
