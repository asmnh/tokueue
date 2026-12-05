using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class RetentionWorkerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly RetentionOptions Options = new(true, TimeSpan.FromDays(3), TimeSpan.FromDays(9), 4, TimeSpan.FromMilliseconds(20));
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Disabled_workers_never_query_storage()
    {
        using var worker = new RetentionWorker((_, _, _, _) => throw new InvalidOperationException("Unexpected purge."),
            Options with { Enabled = false }, new FixedClock(), NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(TestCancellation);
        await worker.ExecuteTask!.WaitAsync(Deadline, TestCancellation);
    }

    [Fact]
    public async Task Each_retry_recomputes_cutoffs_and_passes_the_configured_batch_size()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var clock = new FixedClock();
        using var worker = new RetentionWorker((fulfilled, exhausted, size, _) =>
        {
            size.Should().Be(4);
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    fulfilled.Should().Be(Now.AddDays(-3));
                    exhausted.Should().Be(Now.AddDays(-9));
                    clock.Advance(TimeSpan.FromDays(1));
                    return Task.FromException<int>(new TimeoutException());
                case 2:
                    fulfilled.Should().Be(Now.AddDays(-2));
                    exhausted.Should().Be(Now.AddDays(-8));
                    return Task.FromResult(1);
                default:
                    completed.TrySetResult();
                    return Task.FromResult(0);
            }
        }, Options, clock, NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(TestCancellation);
        try
        {
            await completed.Task.WaitAsync(Deadline, TestCancellation);
        }
        finally
        {
            await worker.StopAsync(TestCancellation);
        }
    }

    [Fact]
    public async Task Shutdown_cancels_the_in_flight_database_operation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new RetentionWorker(async (_, _, _, cancellationToken) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            finally
            {
                finished.TrySetResult();
            }
        }, Options, new FixedClock(), NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(TestCancellation);
        await started.Task.WaitAsync(Deadline, TestCancellation);
        await worker.StopAsync(TestCancellation).WaitAsync(Deadline, TestCancellation);
        finished.Task.IsCompletedSuccessfully.Should().BeTrue();
    }

    private sealed class FixedClock : TimeProvider
    {
        private long ticks = Now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }
}
