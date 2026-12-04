using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed record DispatchRequest(QueuedSubmission Submission, IReadOnlyList<DispatchTarget> Targets, InferenceDemand Demand = default);
public sealed record RankedDispatch(QueuedSubmission Submission, DispatchTarget Target, DispatchScore Score);

public sealed record DispatchScore(
    double QueueAgeSeconds,
    int UrgencyBoost,
    bool PreferredModel,
    bool CacheHit,
    bool? IsResident,
    double LoadCost,
    int? AvailableSlots,
    double? MemoryPressure,
    bool? EstimatedContextFit)
{
    public double Total => QueueAgeSeconds + UrgencyBoost + (PreferredModel ? 8 : 0) + (CacheHit ? 6 : 0) +
        (IsResident == true ? 6 : 0) - LoadCost + Math.Clamp(AvailableSlots ?? 0, 0, 8) - (MemoryPressure ?? 0) * 4 - (EstimatedContextFit == false ? 15 : 0);
}

public static class DispatchRanking
{
    public static RankedDispatch[] Rank(
        IEnumerable<DispatchRequest> requests,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> observations,
        CacheAffinity affinity,
        DateTimeOffset now,
        Func<DispatchTarget, TimeSpan?>? recentLoadTime = null,
        Func<DispatchTarget, long>? managedGeneration = null)
    {
        var ranked = new List<RankedDispatch>();
        foreach (var request in requests)
        {
            foreach (var target in request.Targets)
            {
                var observation = observations.GetValueOrDefault(target.Pair);
                if (observation?.CanRun(request.Demand, now) == false)
                {
                    continue;
                }

                ranked.Add(new RankedDispatch(request.Submission, target,
                    Score(request, target, observation, affinity, now,
                        observation?.IsResident == true ? null : recentLoadTime?.Invoke(target),
                        managedGeneration?.Invoke(target) ?? 0)));
            }
        }

        return ranked.OrderByDescending(candidate => candidate.Score.Total)
            .ThenBy(candidate => candidate.Submission.AcceptedAt)
            .ThenBy(candidate => candidate.Submission.Id)
            .ThenBy(candidate => candidate.Target.ModelId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Target.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static DispatchScore Score(
        DispatchRequest request, DispatchTarget target, DispatchObservation? observation, CacheAffinity affinity,
        DateTimeOffset now, TimeSpan? recentLoadTime, long managedGeneration)
    {
        var submission = request.Submission;
        // Queue age has no cap so that bounded preferences cannot starve comparable older work.
        var age = Math.Max(0, (now - submission.AcceptedAt).TotalSeconds);
        var urgency = submission.ExpectedLatency switch
        {
            LatencyClass.Immediate => 40,
            LatencyClass.Conversation => 30,
            LatencyClass.ReactiveJob => 20,
            LatencyClass.Background => 10,
            _ => 0
        };

        var preferredModel = target.ModelId.Equals(submission.SpecificModel, StringComparison.OrdinalIgnoreCase);
        var cacheHit = affinity.Matches(submission, target.Pair, observation?.ResidencyGeneration ?? 0, managedGeneration);
        var loadCost = Math.Clamp((recentLoadTime ?? observation?.EstimatedLoadTime)?.TotalSeconds ?? 0, 0, 120) / 10;
        var pressure = observation?.MemoryPressure is >= 0 and <= 1 ? observation.MemoryPressure : null;

        return new DispatchScore(age, urgency, preferredModel, cacheHit, observation?.IsResident,
            loadCost, observation?.AvailableSlots, pressure, request.Demand.EstimateFitsContext(observation?.ContextTokens));
    }
}
