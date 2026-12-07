using AwesomeAssertions;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class SynchronousSchedulerTests
{
    private static readonly DispatchTarget Target = new("node", "model", new Uri("http://inference.example"), "backend");

    [Fact]
    public async Task Only_a_committed_live_waiter_can_be_selected_and_receive_a_result()
    {
        var instanceId = Guid.NewGuid();
        var scheduler = new SynchronousScheduler(instanceId);
        using var lifetime = new CancellationTokenSource();
        var id = Guid.NewGuid();
        var waiter = scheduler.Register(id, [Target], lifetime.Token, "{}");

        scheduler.InstanceId.Should().Be(instanceId);
        scheduler.GetLive(id).Should().BeNull();

        scheduler.SignalCommitted(waiter);
        await scheduler.WaitForWorkAsync(TestContext.Current.CancellationToken);
        scheduler.GetLive(id).Should().BeSameAs(waiter);
        waiter.Targets.Should().Equal(Target);
        var completion = new InferenceResponse(200, "{}");
        waiter.Complete(completion);
        (await waiter.Response).Should().Be(completion);

        await lifetime.CancelAsync();
        scheduler.GetLive(id).Should().BeNull();
        scheduler.Unregister(id);
        scheduler.GetLive(id).Should().BeNull();
    }

    [Fact]
    public async Task Streaming_waiter_buffers_one_chunk_blocks_producers_and_closes_after_completion()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var waiter = scheduler.Register(Guid.NewGuid(), [Target], lifetime.Token, "{}", streaming: true);
        var output = waiter.Chunks!;
        var input = waiter.ChunkWriter!;
        var first = new InferenceStreamChunk("first", false);
        var second = new InferenceStreamChunk("second", true);

        await input.WriteAsync(first, lifetime.Token);
        var pending = input.WriteAsync(second, lifetime.Token).AsTask();
        pending.IsCompleted.Should().BeFalse();
        (await output.ReadAsync(lifetime.Token)).Should().Be(first);
        await pending;

        var blocked = input.WriteAsync(first, lifetime.Token).AsTask();
        blocked.IsCompleted.Should().BeFalse();
        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);

        var result = new InferenceResponse(200, "{}");
        waiter.Complete(result);
        (await output.ReadAsync(TestContext.Current.CancellationToken)).Should().Be(second);
        (await output.WaitToReadAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
        (await waiter.Response).Should().Be(result);
    }

    [Fact]
    public async Task Publishing_observations_wakes_the_scheduler_and_captures_an_immutable_case_insensitive_snapshot()
    {
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var observations = new DispatchObservations(scheduler);
        observations.Snapshot.Should().BeEmpty();

        var waiting = scheduler.WaitForWorkAsync(TestContext.Current.CancellationToken);
        var incoming = new Dictionary<DispatchPair, DispatchObservation>
        {
            [Target.Pair] = new(AvailableSlots: 0)
        };
        observations.Publish(incoming);
        incoming.Clear();

        await waiting;
        observations.Snapshot[new DispatchPair("NODE", "MODEL")].AvailableSlots.Should().Be(0);
        observations.Publish(incoming);
        observations.Snapshot.Should().BeEmpty();
    }

    [Fact]
    public async Task Wakeups_coalesce_and_duplicate_waiters_do_not_replace_the_original()
    {
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var id = Guid.NewGuid();
        var waiter = scheduler.Register(id, [Target], CancellationToken.None, "{}");
        Assert.Throws<InvalidOperationException>(() => scheduler.Register(id, [Target], CancellationToken.None, "{}"));

        scheduler.SignalCommitted(waiter);
        scheduler.SignalCommitted(waiter);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await scheduler.WaitForWorkAsync(lifetime.Token);
        var next = scheduler.WaitForWorkAsync(lifetime.Token);
        next.IsCompleted.Should().BeFalse();
        scheduler.GetLive(id).Should().BeSameAs(waiter);

        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task A_wake_that_arrives_after_a_scan_begins_is_retained_for_the_next_scan()
    {
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var cancellation = TestContext.Current.CancellationToken;
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ReadTwoWakes()
        {
            await scheduler.WaitForWorkAsync(cancellation);
            scanStarted.SetResult();
            await release.Task.WaitAsync(cancellation);
            await scheduler.WaitForWorkAsync(cancellation);
        }

        var scanned = ReadTwoWakes();
        scheduler.Wake();
        await scanStarted.Task.WaitAsync(cancellation);
        scheduler.Wake();
        scheduler.Wake();
        release.SetResult();
        await scanned.WaitAsync(TimeSpan.FromSeconds(2), cancellation);
    }
}
