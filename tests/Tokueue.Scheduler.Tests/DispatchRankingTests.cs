using AwesomeAssertions;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class DispatchRankingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DispatchTarget Alpha = new("alpha", "model", new Uri("http://alpha.example"), "model");
    private static readonly DispatchTarget Beta = new("beta", "model", new Uri("http://beta.example"), "model");

    [Fact]
    public void Latency_orders_equal_age_requests_and_aging_eventually_beats_a_steady_stream_of_immediate_arrivals()
    {
        var waiting = Enumerable.Range(0, 5)
            .Select(index => new DispatchRequest(Submission((LatencyClass)index), [Alpha]))
            .Reverse();
        Rank(waiting).Select(item => item.Submission.ExpectedLatency).Should().Equal(
            LatencyClass.Immediate, LatencyClass.Conversation, LatencyClass.ReactiveJob, LatencyClass.Background, LatencyClass.Batch);

        var older = Submission(LatencyClass.Batch);
        var winners = Enumerable.Range(0, 7).Select(interval =>
        {
            var now = Now.AddSeconds(interval * 30);
            var arrival = Submission(LatencyClass.Immediate, now);
            return Rank([new(arrival, [Alpha]), new(older, [Alpha])], now: now)[0].Submission;
        }).ToArray();

        winners[0].ExpectedLatency.Should().Be(LatencyClass.Immediate);
        winners.Should().Contain(older);
        winners[^1].Should().BeSameAs(older);
    }

    [Fact]
    public void Eligible_concrete_preference_beats_an_equivalent_alternative()
    {
        var preferred = Beta with { ModelId = "preferred" };
        var requested = new DispatchRequest(Submission(specificModel: "PREFERRED"), [Alpha, preferred]);

        Rank([requested])[0].Target.Should().Be(preferred);
        Rank([requested with { Targets = [Alpha] }])[0].Target.Should().Be(Alpha);
    }

    [Theory]
    [InlineData("resident")]
    [InlineData("load-time")]
    [InlineData("slots")]
    [InlineData("memory-pressure")]
    public void Machine_signals_change_the_order_of_otherwise_equivalent_pairs(string signal)
    {
        var (alpha, beta) = signal switch
        {
            "resident" => (new DispatchObservation(IsResident: false), new DispatchObservation(IsResident: true)),
            "load-time" => (new DispatchObservation(EstimatedLoadTime: TimeSpan.FromSeconds(30)),
                new DispatchObservation(EstimatedLoadTime: TimeSpan.FromSeconds(2))),
            "slots" => (new DispatchObservation(AvailableSlots: 1), new DispatchObservation(AvailableSlots: 2)),
            _ => (new DispatchObservation(MemoryPressure: 0.9), new DispatchObservation(MemoryPressure: 0.2))
        };

        // Alpha wins a true tie. Give Beta the better observation so the assertion detects ignored inputs.
        var request = new DispatchRequest(Submission(), [Alpha, Beta]);
        Rank([request])[0].Target.Should().Be(Alpha);
        Rank([request], new Dictionary<DispatchPair, DispatchObservation>
        {
            [Alpha.Pair] = alpha,
            [Beta.Pair] = beta
        })[0].Target.Should().Be(Beta);
    }

    [Fact]
    public void A_confirmed_full_pair_is_excluded_and_missing_observations_leave_other_pairs_available()
    {
        var request = new DispatchRequest(Submission(), [Alpha, Beta]);
        Rank([request], new Dictionary<DispatchPair, DispatchObservation>
        {
            [Alpha.Pair] = new(AvailableSlots: 0)
        }).Select(candidate => candidate.Target).Should().Equal(Beta);

        Rank([request with { Targets = [Alpha] }], new Dictionary<DispatchPair, DispatchObservation>
        {
            [Alpha.Pair] = new(AvailableSlots: 0)
        }).Should().BeEmpty();
    }

    [Fact]
    public void Scoped_affinity_beats_a_tie_only_for_the_same_caller_model_and_hint()
    {
        var affinity = new CacheAffinity();
        var owner = Guid.NewGuid();
        var initial = Submission(apiKeyId: owner, cacheKey: "shared");
        affinity.Record(initial, Beta.Pair);

        var followUp = Submission(apiKeyId: owner, cacheKey: "shared");
        Rank([new(followUp, [Alpha, Beta])], affinity: affinity)[0].Target.Should().Be(Beta);

        var differentCaller = Submission(apiKeyId: Guid.NewGuid(), cacheKey: "shared");
        var differentHint = Submission(apiKeyId: owner, cacheKey: "different");
        var oneshot = Submission(apiKeyId: owner, cacheKey: "shared", oneShot: true);
        foreach (var request in new[] { differentCaller, differentHint, oneshot })
        {
            Rank([new(request, [Alpha, Beta])], affinity: affinity)[0].Target.Should().Be(Alpha);
        }

        affinity.Matches(followUp, new DispatchPair(Beta.NodeId, "different-model")).Should().BeFalse();
        affinity.Matches(followUp, new DispatchPair("BETA", "MODEL")).Should().BeTrue();
        affinity.Forget(Beta.Pair);
        affinity.Record(oneshot, Beta.Pair);
        affinity.Record(Submission(apiKeyId: owner), Beta.Pair);
        affinity.Matches(followUp, Beta.Pair).Should().BeFalse();
    }

    [Fact]
    public void Key_identity_does_not_change_scores_without_an_affinity_match()
    {
        var first = Submission(apiKeyId: Guid.NewGuid());
        var second = Submission(apiKeyId: Guid.NewGuid());

        var ordered = Rank([new(first, [Alpha]), new(second, [Alpha])]);

        ordered[0].Score.Should().Be(ordered[1].Score);
    }

    [Fact]
    public void Score_ties_use_admission_time_then_submission_model_and_node_ids()
    {
        var lowId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var highId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var earlier = Submission(acceptedAt: Now.AddSeconds(1), id: highId);
        var later = Submission(acceptedAt: Now.AddSeconds(2), id: lowId);
        var first = Submission(id: lowId);
        var second = Submission(id: highId);
        var otherModel = Alpha with { ModelId = "other" };

        Rank([new(later, [Alpha]), new(earlier, [Alpha])]).Select(candidate => candidate.Submission)
            .Should().Equal(earlier, later);
        Rank([new(second, [Alpha]), new(first, [otherModel, Beta, Alpha])]).Select(candidate => (candidate.Submission, candidate.Target))
            .Should().Equal((first, Alpha), (first, Beta), (first, otherModel), (second, Alpha));
    }

    private static RankedDispatch[] Rank(
        IEnumerable<DispatchRequest> requests,
        IReadOnlyDictionary<DispatchPair, DispatchObservation>? observations = null,
        CacheAffinity? affinity = null, DateTimeOffset? now = null) =>
        DispatchRanking.Rank(requests, observations ?? new Dictionary<DispatchPair, DispatchObservation>(), affinity ?? new CacheAffinity(), now ?? Now);

    private static QueuedSubmission Submission(
        LatencyClass latency = LatencyClass.Conversation, DateTimeOffset? acceptedAt = null, Guid? id = null,
        Guid? apiKeyId = null, string? cacheKey = null, bool oneShot = false, string? specificModel = null) =>
        new(id ?? Guid.NewGuid(), Guid.NewGuid(), apiKeyId ?? Guid.NewGuid(), acceptedAt ?? Now,
            latency, specificModel, cacheKey, oneShot);
}
