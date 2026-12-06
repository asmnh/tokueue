using System.Collections.Concurrent;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Scheduler;

public sealed record ActiveDispatch(
    Guid Id, DispatchTarget Target, string ModelGroup, SubmissionMode Mode, LatencyClass LatencyClass, InferenceDemand Demand,
    DateTimeOffset AcceptedAt, DateTimeOffset AssignedAt, DateTimeOffset? DispatchedAt = null, double? FirstTokenSeconds = null);

public sealed record ForecastWork(
    DispatchRequest Request, DateTimeOffset EligibleAt, IReadOnlyDictionary<DispatchPair, DateTimeOffset>? DeferredUntil = null);

public sealed record SchedulerStatus(
    DateTimeOffset ObservedAt, ForecastWork[] Queue, bool Truncated, CacheAffinity Affinity,
    IReadOnlyDictionary<string, long>? ResidencyGenerations = null);

public sealed class DispatchStatus
{
    internal const int ForecastQueueLimit = 256;
    private readonly ConcurrentDictionary<Guid, ActiveDispatch> active = new();
    private SchedulerStatus? latest;

    public SchedulerStatus? Latest => Volatile.Read(ref latest);
    public ActiveDispatch[] Active => active.Values.ToArray();

    internal void Publish(DateTimeOffset now, List<ForecastWork> work, bool truncated, CacheAffinity affinity,
        IReadOnlyDictionary<string, long> residencyGenerations) =>
        Volatile.Write(ref latest, new SchedulerStatus(now, work.ToArray(), truncated, affinity.Snapshot(), residencyGenerations));

    internal void Assign(OutstandingSubmission row, DispatchTarget target, InferenceDemand demand, DateTimeOffset now) =>
        active[row.Submission.Id] = new(row.Submission.Id, target, row.ModelGroup, row.Mode, row.Submission.ExpectedLatency,
            demand, row.Submission.AcceptedAt, now);

    internal void Start(Guid id, DateTimeOffset now)
    {
        if (active.TryGetValue(id, out var item))
        {
            active.TryUpdate(id, item with { DispatchedAt = now }, item);
        }
    }

    internal void FirstToken(Guid id, double seconds)
    {
        if (active.TryGetValue(id, out var item))
        {
            active.TryUpdate(id, item with { FirstTokenSeconds = seconds }, item);
        }
    }

    internal void Finish(Guid id) => active.TryRemove(id, out _);
}
