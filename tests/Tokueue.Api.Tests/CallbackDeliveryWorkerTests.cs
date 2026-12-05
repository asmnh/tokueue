using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class CallbackDeliveryWorkerTests
{
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CallbackDeliveryOptions Options = new(3, 2,
        TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
    private static readonly DueCallback Callback = new(Guid.NewGuid(), Guid.NewGuid(), "https://receiver.test/result", "{}", 1, Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public async Task Storage_retries_keep_the_same_claim_and_reuse_a_known_acknowledgment_without_resending()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var complete = NewSignal();
        var claimTimes = new List<DateTimeOffset>();
        var completions = new List<CallbackDeliveryUpdate>();
        var sends = 0;
        var reads = 0;
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .Returns(() => Interlocked.Increment(ref reads) switch
            {
                1 => Task.FromException<DueCallback?>(new TimeoutException()),
                2 => Task.FromResult<DueCallback?>(Callback),
                _ => Task.FromResult<DueCallback?>(null)
            });
        store.Setup(database => database.ClaimAsync(Callback.Id, 2, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, int _, DateTimeOffset startedAt, CancellationToken _) =>
            {
                claimTimes.Add(startedAt);
                return claimTimes.Count == 1 ? Task.FromException<bool>(new TimeoutException()) : Task.FromResult(true);
            });
        store.Setup(database => database.CompleteAsync(Callback.Id, 2, It.IsAny<CallbackDeliveryUpdate>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, int _, CallbackDeliveryUpdate update, CancellationToken _) =>
            {
                completions.Add(update);
                if (completions.Count == 1)
                {
                    return Task.FromException<int>(new TimeoutException());
                }
                complete.TrySetResult();
                return Task.FromResult(0);
            });
        using var worker = NewWorker(store, (callback, _) =>
        {
            callback.Should().Be(Callback);
            Interlocked.Increment(ref sends);
            return Task.FromResult(new CallbackSendResult(CallbackSendOutcome.Response, HttpStatusCode.NoContent));
        });
        await worker.StartAsync(TestCancellation);
        try
        {
            await complete.Task.WaitAsync(Timeout, TestCancellation);
        }
        finally
        {
            await worker.StopAsync(TestCancellation);
        }
        claimTimes.Should().Equal(claimTimes[0], claimTimes[0]);
        completions.Should().Equal(completions[0], completions[0]);
        completions[0].Status.Should().Be(DeliveryStatus.Delivered);
        sends.Should().Be(1);
    }

    [Fact]
    public async Task The_worker_does_not_send_a_candidate_without_a_durable_claim()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var scanAgain = NewSignal();
        var reads = 0;
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    return Task.FromResult<DueCallback?>(Callback);
                }
                scanAgain.TrySetResult();
                return Task.FromResult<DueCallback?>(null);
            });
        store.Setup(database => database.ClaimAsync(Callback.Id, 2, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        using var worker = NewWorker(store, (_, _) => throw new InvalidOperationException("Unexpected send."));
        await worker.StartAsync(TestCancellation);
        try
        {
            await scanAgain.Task.WaitAsync(Timeout, TestCancellation);
        }
        finally
        {
            await worker.StopAsync(TestCancellation);
        }
        store.Verify(database => database.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(),
            It.IsAny<CallbackDeliveryUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Stop_cancels_and_joins_the_active_sender_and_leaves_the_claim_for_recovery()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var entered = NewSignal();
        var unwound = NewSignal();
        var reads = 0;
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref reads) == 1 ? Callback : null);
        store.Setup(database => database.ClaimAsync(Callback.Id, 2, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var worker = NewWorker(store, async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unexpected send result.");
            }
            finally
            {
                unwound.TrySetResult();
            }
        });
        await worker.StartAsync(TestCancellation);
        await entered.Task.WaitAsync(Timeout, TestCancellation);
        await worker.StopAsync(TestCancellation).WaitAsync(Timeout, TestCancellation);
        unwound.Task.IsCompletedSuccessfully.Should().BeTrue();
        store.Verify(database => database.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(),
            It.IsAny<CallbackDeliveryUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Stop_interrupts_the_database_retry_delay()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var read = NewSignal();
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                read.TrySetResult();
                return Task.FromException<DueCallback?>(new TimeoutException());
            });
        using var worker = new CallbackDeliveryWorker(store.Object,
            (_, _) => throw new InvalidOperationException("Unexpected send."), Options with { PollInterval = TimeSpan.FromMinutes(1) },
            TimeProvider.System, NullLogger<CallbackDeliveryWorker>.Instance, new SynchronousScheduler(Guid.NewGuid()));
        await worker.StartAsync(TestCancellation);
        await read.Task.WaitAsync(Timeout, TestCancellation);
        await worker.StopAsync(TestCancellation).WaitAsync(Timeout, TestCancellation);
        store.Verify(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_timeout_releases_a_full_worker_slot_and_schedules_the_next_attempt()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var sendStarted = NewSignal();
        var releaseSend = NewSignal();
        var rescanned = NewSignal();
        var reads = 0;
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    return Task.FromResult<DueCallback?>(Callback);
                }
                rescanned.TrySetResult();
                return Task.FromResult<DueCallback?>(null);
            });
        store.Setup(database => database.ClaimAsync(Callback.Id, 2, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store.Setup(database => database.CompleteAsync(Callback.Id, 2, It.IsAny<CallbackDeliveryUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        using var worker = new CallbackDeliveryWorker(store.Object, async (_, cancellationToken) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task.WaitAsync(cancellationToken);
            return new CallbackSendResult(CallbackSendOutcome.TimedOut);
        }, Options with { MaxConcurrentReceivers = 1 }, TimeProvider.System, NullLogger<CallbackDeliveryWorker>.Instance, new SynchronousScheduler(Guid.NewGuid()));
        await worker.StartAsync(TestCancellation);
        try
        {
            await sendStarted.Task.WaitAsync(Timeout, TestCancellation);
            rescanned.Task.IsCompleted.Should().BeFalse();
            releaseSend.TrySetResult();
            await rescanned.Task.WaitAsync(Timeout, TestCancellation);
        }
        finally
        {
            await worker.StopAsync(TestCancellation);
        }
        store.Verify(database => database.CompleteAsync(Callback.Id, 2,
            It.Is<CallbackDeliveryUpdate>(update => update.Status == DeliveryStatus.Pending && update.Error == "timeout"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_read_that_finishes_during_shutdown_cannot_claim_or_send_work()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var readStarted = NewSignal();
        var readCancelled = NewSignal();
        var readFinished = NewSignal();
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .Returns(async (DateTimeOffset _, string[] _, int _, CancellationToken cancellationToken) =>
            {
                using var registered = cancellationToken.Register(() => readCancelled.TrySetResult());
                readStarted.TrySetResult();
                await readFinished.Task;
                return Callback;
            });
        using var worker = NewWorker(store, (_, _) => throw new InvalidOperationException("Unexpected send."));
        await worker.StartAsync(TestCancellation);
        await readStarted.Task.WaitAsync(Timeout, TestCancellation);
        var stop = worker.StopAsync(TestCancellation);
        try
        {
            await readCancelled.Task.WaitAsync(Timeout, TestCancellation);
        }
        finally
        {
            readFinished.TrySetResult();
            await stop.WaitAsync(Timeout, TestCancellation);
        }
        store.Verify(database => database.ClaimAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_unexpected_attempt_error_faults_the_worker_without_finishing_the_claim()
    {
        var store = new Mock<ICallbackDeliveryStore>();
        var sendStarted = NewSignal();
        var releaseSend = NewSignal();
        var failure = new InvalidOperationException("Unexpected send error.");
        var reads = 0;
        store.Setup(database => database.ReadDueAsync(It.IsAny<DateTimeOffset>(), It.IsAny<string[]>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref reads) == 1 ? Callback : null);
        store.Setup(database => database.ClaimAsync(Callback.Id, 2, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var worker = NewWorker(store, async (_, cancellationToken) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task.WaitAsync(cancellationToken);
            throw failure;
        });
        await worker.StartAsync(TestCancellation);
        try
        {
            await sendStarted.Task.WaitAsync(Timeout, TestCancellation);
            releaseSend.TrySetResult();
            var reported = await Assert.ThrowsAsync<InvalidOperationException>(
                () => worker.ExecuteTask!.WaitAsync(Timeout, TestCancellation));
            reported.Should().BeSameAs(failure);
        }
        finally
        {
            await worker.StopAsync(TestCancellation);
        }
        store.Verify(database => database.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(),
            It.IsAny<CallbackDeliveryUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CallbackDeliveryWorker NewWorker(
        Mock<ICallbackDeliveryStore> store, Func<DueCallback, CancellationToken, Task<CallbackSendResult>> send) =>
        new(store.Object, send, Options, TimeProvider.System, NullLogger<CallbackDeliveryWorker>.Instance, new SynchronousScheduler(Guid.NewGuid()));
}
