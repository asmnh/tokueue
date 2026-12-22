using System.Collections.Concurrent;
using System.Threading.Channels;
using Tokueue.Core;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public sealed record DispatchTarget(string NodeId, string ModelId, Uri BaseUrl, string BackendModel)
{
    public string? Revision { get; init; }
    public DispatchPair Pair => new(NodeId, ModelId);
    public string PhysicalNode => PhysicalNodeKey(BaseUrl);
    public (string Node, string Model) PhysicalModel(string? canonicalModel = null) =>
        (PhysicalNode, canonicalModel ?? BackendModel);

    public static string PhysicalNodeKey(Uri address) =>
        address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
}

public sealed record DispatchTiming(DateTimeOffset Started, double? FirstTokenSeconds = null);

public sealed class SynchronousWaiter(
    CancellationToken cancellation, IReadOnlyList<DispatchTarget> targets, InferenceDemand demand, string requestBody, string? promptCacheKey, bool streaming)
{
    private readonly TaskCompletionSource<InferenceResponse> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<InferenceStreamChunk>? stream = streaming
        ? Channel.CreateBounded<InferenceStreamChunk>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true
        })
        : null;
    private int committed;
    private volatile DispatchTiming? timing;
    public DispatchTiming? Timing { get => timing; internal set => timing = value; }

    public CancellationToken Cancellation { get; } = cancellation;
    public IReadOnlyList<DispatchTarget> Targets { get; } = targets;
    public InferenceDemand Demand { get; } = demand;
    public string RequestBody { get; } = requestBody;
    public string? PromptCacheKey { get; } = promptCacheKey;
    public Task<InferenceResponse> Response => completion.Task;
    public ChannelReader<InferenceStreamChunk>? Chunks => stream?.Reader;
    internal ChannelWriter<InferenceStreamChunk>? ChunkWriter => stream?.Writer;
    public bool IsLive => Volatile.Read(ref committed) != 0 && !Cancellation.IsCancellationRequested;

    internal void MarkCommitted() => Volatile.Write(ref committed, 1);

    public void Complete(InferenceResponse response)
    {
        completion.TrySetResult(response);
        stream?.Writer.TryComplete();
    }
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

    public SynchronousWaiter Register(
        Guid id, IReadOnlyList<DispatchTarget> targets, CancellationToken cancellation, string requestBody, InferenceDemand demand = default, string? promptCacheKey = null,
        bool streaming = false)
    {
        var waiter = new SynchronousWaiter(cancellation, targets, demand, requestBody, promptCacheKey, streaming);
        if (!waiters.TryAdd(id, waiter))
        {
            throw new InvalidOperationException("The submission already has a synchronous waiter.");
        }
        return waiter;
    }

    public void SignalCommitted(SynchronousWaiter waiter)
    {
        waiter.MarkCommitted();
        Wake();
    }

    public void Wake() => wake.Writer.TryWrite(true);

    public void Unregister(Guid id) => waiters.TryRemove(id, out _);

    public SynchronousWaiter? GetLive(Guid id) =>
        waiters.TryGetValue(id, out var waiter) && waiter.IsLive ? waiter : null;

    public async Task WaitForWorkAsync(CancellationToken cancellationToken) =>
        await wake.Reader.ReadAsync(cancellationToken);
}
