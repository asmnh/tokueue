using System.Collections.Concurrent;
using System.Threading.Channels;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed record DispatchTarget(string NodeId, string ModelId, Uri BaseUrl, string BackendModel);

public sealed class SynchronousWaiter(CancellationToken cancellation, DispatchTarget target)
{
    private readonly TaskCompletionSource<InferenceResponse> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int committed;

    public CancellationToken Cancellation { get; } = cancellation;
    public DispatchTarget Target { get; } = target;
    public Task<InferenceResponse> Response => completion.Task;
    public bool IsLive => Volatile.Read(ref committed) != 0 && !Cancellation.IsCancellationRequested;

    internal void MarkCommitted() => Volatile.Write(ref committed, 1);

    public void Complete(InferenceResponse response) => completion.TrySetResult(response);
}

public sealed class SynchronousScheduler(Guid instanceId)
{
    private readonly ConcurrentDictionary<Guid, SynchronousWaiter> waiters = new();
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });

    public Guid InstanceId { get; } = instanceId;

    public SynchronousWaiter Register(Guid id, DispatchTarget target, CancellationToken cancellation)
    {
        var waiter = new SynchronousWaiter(cancellation, target);
        if (!waiters.TryAdd(id, waiter))
        {
            throw new InvalidOperationException("The submission already has a synchronous waiter.");
        }
        return waiter;
    }

    public void SignalCommitted(SynchronousWaiter waiter)
    {
        waiter.MarkCommitted();
        wake.Writer.TryWrite(true);
    }

    public void Unregister(Guid id) => waiters.TryRemove(id, out _);

    public Guid[] LiveSubmissionIds() => waiters.Where(entry => entry.Value.IsLive).Select(entry => entry.Key).ToArray();

    public SynchronousWaiter? GetLive(Guid id) =>
        waiters.TryGetValue(id, out var waiter) && waiter.IsLive ? waiter : null;

    public async Task WaitForWorkAsync(CancellationToken cancellationToken) =>
        await wake.Reader.ReadAsync(cancellationToken);
}
