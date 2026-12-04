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
        var waiter = scheduler.Register(id, Target, lifetime.Token);

        scheduler.InstanceId.Should().Be(instanceId);
        scheduler.GetLive(id).Should().BeNull();
        scheduler.LiveSubmissionIds().Should().BeEmpty();

        scheduler.SignalCommitted(waiter);
        await scheduler.WaitForWorkAsync(TestContext.Current.CancellationToken);
        scheduler.GetLive(id).Should().BeSameAs(waiter);
        scheduler.LiveSubmissionIds().Should().Equal(id);
        waiter.Target.Should().Be(Target);
        var completion = new InferenceResponse(200, "{}");
        waiter.Complete(completion);
        (await waiter.Response).Should().Be(completion);

        await lifetime.CancelAsync();
        scheduler.GetLive(id).Should().BeNull();
        scheduler.LiveSubmissionIds().Should().BeEmpty();
        scheduler.Unregister(id);
        scheduler.GetLive(id).Should().BeNull();
    }

    [Fact]
    public async Task Wakeups_coalesce_and_duplicate_waiters_do_not_replace_the_original()
    {
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var id = Guid.NewGuid();
        var waiter = scheduler.Register(id, Target, CancellationToken.None);
        Assert.Throws<InvalidOperationException>(() => scheduler.Register(id, Target, CancellationToken.None));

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
}
