using AwesomeAssertions;
using Tokueue.Core;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class DispatchCapacityTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly DispatchTarget Alpha = new("node", "alpha", new("http://machine.example/"), "alpha-alias");
    private static readonly DispatchTarget Alias = new("node-alias", "alpha-alias", new("http://MACHINE.example:80"), "second-alias");
    private static readonly DispatchTarget Beta = new("node", "beta", Alpha.BaseUrl, "beta");
    private static readonly DispatchTarget Other = new("other", "alpha", new("http://other.example"), "alpha");

    [Fact]
    public void The_last_physical_slot_goes_to_one_ranked_request_and_another_node_can_still_run()
    {
        var capacity = new DispatchCapacity();
        var first = Candidate(Alpha);
        var second = Candidate(Alias);
        var fallback = second with { Target = Other };
        var snapshot = Snapshot((Alpha, "alpha"), (Alias, "alpha"));

        var selected = capacity.Allocate([first, second, fallback, first with { Target = Other }], snapshot);
        selected.Select(allocation => allocation.Dispatch).Should().Equal(first, fallback);
        capacity.Allocate([second], snapshot).Should().BeEmpty();

        selected[0].Lease.Dispose();
        selected[0].Lease.Dispose();
        capacity.Allocate([second], snapshot).Should().ContainSingle();
    }

    [Fact]
    public void Parallel_waiters_for_the_same_cold_model_share_one_memory_footprint()
    {
        var capacity = new DispatchCapacity();
        var first = Candidate(Alpha);
        var alias = Candidate(Alias);
        var otherModel = Candidate(Beta);
        var resources = new NodeCapacity(3, 10, 3,
            [new("alpha", null, null, 10, false, false), new("beta", null, null, 10, false, false)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Alias, "alpha"), (Beta, "beta"));

        var selected = capacity.Allocate([first, alias, otherModel], snapshot);
        selected.Select(allocation => allocation.Dispatch).Should().Equal(first, alias);
        capacity.IsReserved(Alpha.BaseUrl, "alpha").Should().BeTrue();
        capacity.IsReserved(Alpha.BaseUrl, "beta").Should().BeFalse();
        selected[0].Lease.Dispose();
        capacity.Allocate([otherModel], snapshot).Should().BeEmpty();
        selected[1].Lease.Dispose();
        capacity.Allocate([otherModel], snapshot).Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, 7)]
    [InlineData(6, null)]
    public void Missing_estimates_cannot_reserve_memory_for_a_cold_model(int? occupiedEstimate, int? coldEstimate)
    {
        var resources = new NodeCapacity(2, 10, 2,
            [new("alpha", 2, 0, occupiedEstimate, true, true), new("beta", null, null, coldEstimate, false, false)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Beta, "beta"));
        var capacity = new DispatchCapacity();

        capacity.Allocate([Candidate(Beta)], snapshot).Should().BeEmpty();
        capacity.Allocate([Candidate(Alpha)], snapshot).Should().ContainSingle();
    }

    [Fact]
    public void A_reservation_cannot_prepare_or_start_after_its_physical_model_changes_or_it_is_released()
    {
        var snapshot = Snapshot((Alias, "alpha"));
        var observation = snapshot[Alias.Pair];
        var capacity = new DispatchCapacity();
        var lease = capacity.Allocate([Candidate(Alias)], snapshot).Single().Lease;
        var reassigned = observation with { CanonicalModel = "beta" };
        lease.CanPrepare(reassigned).Should().BeFalse();
        lease.TryStart(reassigned).Should().BeFalse();
        lease.CanPrepare(observation).Should().BeTrue();
        lease.TryStart(observation).Should().BeTrue();
        lease.TryStart(observation).Should().BeFalse();
        lease.Dispose();
        lease.CanPrepare(observation).Should().BeFalse();
        lease.TryStart(observation).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Cold_preparation_can_only_reclaim_proven_idle_unreserved_models(bool busy, bool pinned, bool allowed)
    {
        var capacity = new DispatchCapacity();
        var resources = new NodeCapacity(3, 10, 1,
            [new("alpha", 3, busy ? 1 : 0, 10, true, !busy), new("beta", null, null, 10, false, false)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Beta, "beta"));
        if (pinned)
        {
            capacity.Allocate([Candidate(Alpha)], snapshot).Should().ContainSingle();
        }

        capacity.Allocate([Candidate(Beta)], snapshot).Should().HaveCount(allowed ? 1 : 0);
    }

    [Fact]
    public void A_later_warm_candidate_cannot_pin_the_idle_footprint_already_promised_to_a_cold_candidate()
    {
        var capacity = new DispatchCapacity();
        var cold = Candidate(Beta);
        var warm = Candidate(Alpha);
        var resources = new NodeCapacity(2, 10, 2,
            [new("alpha", 2, 0, 10, true, true), new("beta", null, null, 10, false, false)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Beta, "beta"));

        capacity.Allocate([cold, warm], snapshot).Select(allocation => allocation.Dispatch).Should().Equal(cold);
    }

    [Fact]
    public void An_eviction_and_a_dispatch_cannot_hold_the_same_physical_model_at_once()
    {
        var capacity = new DispatchCapacity();
        var candidate = Candidate(Alias);
        var snapshot = Snapshot((Alias, "alpha"));
        var eviction = capacity.TryBeginEviction(Alpha.BaseUrl, "alpha")!;
        eviction.Should().NotBeNull();
        capacity.TryBeginEviction(Alias.BaseUrl, "alpha").Should().BeNull();
        capacity.Allocate([candidate], snapshot).Should().BeEmpty();
        eviction.Dispose();

        var newer = capacity.TryBeginEviction(Alias.BaseUrl, "alpha")!;
        eviction.Dispose();
        capacity.Allocate([candidate], snapshot).Should().BeEmpty();
        newer.Dispose();

        using var lease = capacity.Allocate([candidate], snapshot).Single().Lease;
        capacity.TryBeginEviction(Alpha.BaseUrl, "alpha").Should().BeNull();
    }

    [Fact]
    public void A_busy_slot_cannot_be_attributed_to_a_local_call_merely_because_the_probe_started_later()
    {
        var capacity = new DispatchCapacity();
        var resources = new NodeCapacity(2, null, null, [new("alpha", 2, 0, null, true, true)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Alias, "alpha"));
        var first = capacity.Allocate([Candidate(Alpha)], snapshot).Single();
        first.Lease.TryStart(snapshot[Alpha.Pair]).Should().BeTrue();

        var busy = resources with { Models = [new("alpha", 2, 1, null, true, false)] };
        var stale = Snapshot(busy, (Alpha, "alpha"), (Alias, "alpha"));
        capacity.Allocate([Candidate(Alias)], stale).Should().BeEmpty();

        var fresh = stale.ToDictionary(entry => entry.Key, entry => entry.Value with { ObservedAt = Now.AddSeconds(2) });
        capacity.Allocate([Candidate(Alias)], fresh).Should().BeEmpty();

        var second = capacity.Allocate([Candidate(Alias)], snapshot).Single();
        second.Lease.TryStart(snapshot[Alias.Pair]).Should().BeTrue();
        capacity.Allocate([Candidate(Alias)], snapshot).Should().BeEmpty();
    }

    [Fact]
    public void The_readiness_result_limits_new_calls_on_a_cold_model_with_fewer_actual_slots()
    {
        var capacity = new DispatchCapacity();
        var resources = new NodeCapacity(2, 10, 2, [new("alpha", null, null, 10, false, false)]);
        var snapshot = Snapshot(resources, (Alpha, "alpha"), (Alias, "alpha"));
        var selected = capacity.Allocate([Candidate(Alpha), Candidate(Alias)], snapshot);
        selected.Should().HaveCount(2);
        selected[0].Lease.TryStart(snapshot[Alpha.Pair], verifiedTotalSlots: 1, verifiedBusySlots: 0).Should().BeTrue();
        selected[1].Lease.TryStart(snapshot[Alias.Pair], verifiedTotalSlots: 1, verifiedBusySlots: 0).Should().BeFalse();
    }

    [Fact]
    public void A_late_database_commit_cannot_overwrite_the_cache_affinity_of_a_newer_call()
    {
        var affinity = new CacheAffinity();
        var first = Candidate(Alpha).Submission with { PromptCacheKey = "first" };
        var second = Candidate(Alpha).Submission with { PromptCacheKey = "second" };
        var older = affinity.Begin(Alpha.PhysicalModel());
        var newer = affinity.Begin(Alpha.PhysicalModel());
        affinity.Record(second, Alpha.PhysicalModel(), 2, dispatchVersion: newer);
        affinity.Record(first, Alpha.PhysicalModel(), 1, dispatchVersion: older);

        affinity.Matches(first, Alpha.PhysicalModel(), 1).Should().BeFalse();
        affinity.Matches(second, Alpha.PhysicalModel(), 1).Should().BeFalse();
        affinity.Matches(second, Alpha.PhysicalModel(), 2).Should().BeTrue();
    }

    private static RankedDispatch Candidate(DispatchTarget target) => new(
        new QueuedSubmission(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, LatencyClass.Immediate, null, null, false),
        target, new DispatchScore(0, 0, false, false, null, 0, null, null, null));

    private static Dictionary<DispatchPair, DispatchObservation> Snapshot(params (DispatchTarget Target, string Model)[] targets) =>
        Snapshot(new NodeCapacity(1, null, null, []), targets);

    private static Dictionary<DispatchPair, DispatchObservation> Snapshot(
        NodeCapacity resources, params (DispatchTarget Target, string Model)[] targets) =>
        targets.ToDictionary(item => item.Target.Pair,
            item => new DispatchObservation(ObservedAt: Now, Resources: resources, CanonicalModel: item.Model));
}
