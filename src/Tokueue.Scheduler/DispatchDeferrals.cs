namespace Tokueue.Scheduler;

internal sealed class DispatchDeferrals
{
    private readonly Dictionary<(Guid SubmissionId, DispatchPair Pair), DateTimeOffset> deferredUntil = new();

    public void Add(Guid submissionId, DispatchPair pair, DateTimeOffset retryAt) =>
        deferredUntil[(submissionId, pair)] = retryAt;

    public IReadOnlyList<DispatchTarget> AvailableTargets(Guid submissionId, IReadOnlyList<DispatchTarget> targets) =>
        deferredUntil.Count == 0 ? targets : targets.Where(target => !deferredUntil.ContainsKey((submissionId, target.Pair))).ToArray();

    public IReadOnlyDictionary<DispatchPair, DateTimeOffset>? Snapshot(Guid submissionId, IReadOnlyList<DispatchTarget> targets)
    {
        if (deferredUntil.Count == 0)
        {
            return null;
        }
        return targets.Where(target => deferredUntil.ContainsKey((submissionId, target.Pair)))
            .ToDictionary(target => target.Pair, target => deferredUntil[(submissionId, target.Pair)]);
    }

    public void Prune(DateTimeOffset now, IEnumerable<Guid> outstanding)
    {
        if (deferredUntil.Count == 0)
        {
            return;
        }

        var outstandingIds = outstanding.ToHashSet();
        foreach (var (key, retryAt) in deferredUntil)
        {
            if (retryAt <= now || !outstandingIds.Contains(key.SubmissionId))
            {
                deferredUntil.Remove(key);
            }
        }
    }
}
