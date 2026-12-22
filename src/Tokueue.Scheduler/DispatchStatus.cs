using System.Collections.Concurrent;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Scheduler;

public sealed record ActiveDispatch(
    Guid Id, DispatchTarget Target, string ModelGroup, SubmissionMode Mode, LatencyClass LatencyClass, InferenceDemand Demand,
    DateTimeOffset AcceptedAt, DateTimeOffset AssignedAt, DateTimeOffset? DispatchedAt = null, double? FirstTokenSeconds = null,
    StatusExecutionResult? Result = null);

public sealed record ForecastWork(
    DispatchRequest Request, DateTimeOffset EligibleAt, IReadOnlyDictionary<DispatchPair, DateTimeOffset>? DeferredUntil = null);

public sealed record SchedulerStatus(
    DateTimeOffset ObservedAt, ForecastWork[] Queue, bool Truncated, CacheAffinity Affinity,
    IReadOnlyDictionary<string, long>? ResidencyGenerations = null);

public sealed class DispatchStatus(int historySize = 50)
{
    internal const int ForecastQueueLimit = 256;
    private readonly ConcurrentDictionary<Guid, ActiveDispatch> active = new();
    private readonly List<ActiveDispatch> recent = [];
    public ActiveDispatch[] Recent
    {
        get { lock (recent) return recent.ToArray(); }
    }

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
            var started = item with { DispatchedAt = now };
            lock (recent)
            {
                active[id] = started;
                recent.RemoveAll(job => job.Id == id);
                recent.Insert(0, started);
                if (recent.Count > historySize) recent.RemoveAt(historySize);
            }
        }
    }

    internal void FirstToken(Guid id, double seconds)
    {
        if (active.TryGetValue(id, out var item))
        {
            var updated = item with { FirstTokenSeconds = seconds };
            if (active.TryUpdate(id, updated, item)) UpdateRecent(updated);
        }
    }

    internal void Finish(Guid id, StatusExecutionResult? result = null)
    {
        if (active.TryRemove(id, out var item) && result is not null)
            UpdateRecent(item with { Result = result });
    }

    private void UpdateRecent(ActiveDispatch item)
    {
        lock (recent)
        {
            var index = recent.FindIndex(job => job.Id == item.Id);
            if (index >= 0) recent[index] = item;
        }
    }
}
