using Tokueue.Core;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public class QueueForecastTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-06T15:00:00Z");
    private static readonly DispatchTarget Busy = new("busy", "chat", new Uri("http://busy"), "chat");
    private static readonly DispatchTarget Idle = new("idle", "other", new Uri("http://idle"), "other");

    [Fact]
    public void Unknown_timing_and_stale_or_unhealthy_rigs_are_distinct()
    {
        var arrival = Request(LatencyClass.Immediate, Busy);
        Assert.Equal("stale_observations", Predict(arrival, new()
        {
            [Busy.Pair] = Observation(Busy, 0) with { ValidUntil = Now }
        }).UnavailableReason);
        Assert.Equal("no_healthy_eligible_rig", Predict(arrival, new()
        {
            [Busy.Pair] = Observation(Busy, 0) with { CanDispatch = false }
        }).UnavailableReason);
        Assert.Equal("insufficient_timing_data", Predict(arrival, new()
        {
            [Busy.Pair] = Observation(Busy, 1)
        }).UnavailableReason);
    }

    [Fact]
    public void Incompatible_idle_rig_does_not_shorten_busy_rig_wait_and_cold_load_is_included()
    {
        var arrival = Request(LatencyClass.Immediate, Busy);
        var observations = new Dictionary<DispatchPair, DispatchObservation>
        {
            [Busy.Pair] = Observation(Busy, 1) with { IsResident = false, CanPrepareWhenFree = true, CanDispatch = false },
            [Idle.Pair] = Observation(Idle, 0)
        };
        var prediction = Predict(arrival, observations, timings: new() { [Busy.Pair] = new(12, 4) });
        Assert.Equal(1, prediction.EligibleRigCount);
        Assert.Equal(16, prediction.Seconds);
    }

    [Fact]
    public void Reuses_ranking_and_reservations_without_changing_production_capacity()
    {
        var arrival = Request(LatencyClass.Batch, Busy);
        var older = Request(LatencyClass.Immediate, Busy);
        var observations = new Dictionary<DispatchPair, DispatchObservation> { [Busy.Pair] = Observation(Busy, 0) };
        var work = new[] { new ForecastWork(older, Now) };
        var timings = new Dictionary<DispatchPair, ForecastTiming> { [Busy.Pair] = new(6, null) };

        Assert.Equal(6, Predict(arrival, observations, work, timings).Seconds);
        var capacity = new DispatchCapacity();
        var allocations = capacity.Allocate(DispatchRanking.Rank([older], observations, new(), Now), observations);
        Assert.Single(allocations);
        var active = new ActiveDispatch(older.Submission.Id, Busy, "default", SubmissionMode.Synchronous, LatencyClass.Immediate,
            default, Now, Now, Now.AddSeconds(-2));
        Assert.True(allocations[0].Lease.TryStart(observations[Busy.Pair]));
        observations[Busy.Pair] = Observation(Busy, 1);
        for (var read = 0; read < 2; read++)
        {
            var estimate = Predict(arrival, observations, work, timings, capacity, [active]);
            Assert.Equal(4, estimate.Seconds);
            Assert.True(capacity.IsReserved(Busy.BaseUrl, Busy.BackendModel));
        }
        allocations[0].Lease.Dispose();
        Assert.False(capacity.IsReserved(Busy.BaseUrl, Busy.BackendModel));
    }

    [Fact]
    public void Deferral_expiry_lets_higher_ranked_work_claim_a_slot_before_it_frees()
    {
        var arrival = Request(LatencyClass.Batch, Busy);
        var older = Request(LatencyClass.Immediate, Busy);
        var observations = new Dictionary<DispatchPair, DispatchObservation> { [Busy.Pair] = Observation(Busy, 1) };
        var work = new[] { new ForecastWork(older, Now, new Dictionary<DispatchPair, DateTimeOffset> { [Busy.Pair] = Now.AddSeconds(2) }) };
        var timings = new Dictionary<DispatchPair, ForecastTiming> { [Busy.Pair] = new(6, null) };

        Assert.Equal(12, Predict(arrival, observations, work, timings).Seconds);
    }

    [Fact]
    public void An_existing_shared_preparation_counts_once_and_unknown_slots_do_not_imply_free_capacity()
    {
        var arrival = Request(LatencyClass.Batch, Busy);
        var older = Request(LatencyClass.Immediate, Busy);
        var observation = Observation(Busy, 0) with { IsResident = false, IsLoading = true, AvailableSlots = 1 };
        observation = observation with { Resources = observation.Resources! with { MaxSlots = 2,
            Models = [new(Busy.BackendModel, 2, 0, null, true, false)] } };
        var observations = new Dictionary<DispatchPair, DispatchObservation> { [Busy.Pair] = observation };
        var timings = new Dictionary<DispatchPair, ForecastTiming> { [Busy.Pair] = new(6, 8) };
        var capacity = new DispatchCapacity();
        var allocation = Assert.Single(capacity.Allocate(DispatchRanking.Rank([older], observations, new(), Now), observations));
        var active = new ActiveDispatch(older.Submission.Id, Busy, "default", SubmissionMode.Synchronous, LatencyClass.Immediate,
            default, Now.AddSeconds(-3), Now.AddSeconds(-3));
        Assert.Equal(5, Predict(arrival, observations, timings: timings, capacity: capacity, active: [active]).Seconds);
        allocation.Lease.Dispose();

        observations[Busy.Pair] = observation with { Resources = observation.Resources with
            { Models = [new(Busy.BackendModel, 2, null, null, true, false)] } };
        Assert.Equal("insufficient_timing_data", Predict(arrival, observations, timings: timings).UnavailableReason);
    }

    private static DispatchObservation Observation(DispatchTarget target, int busy) =>
        new(IsResident: true, AvailableSlots: 1 - busy, CanDispatch: true, ObservedAt: Now, ValidUntil: Now.AddSeconds(3),
            CanonicalModel: target.BackendModel, Resources: new(1, null, null, [new(target.BackendModel, 1, busy, null, true, false)]));

    private static DispatchRequest Request(LatencyClass latency, DispatchTarget target) =>
        new(new(Guid.NewGuid(), Guid.Empty, Guid.Empty, Now, latency, null, null, true), [target]);

    private static WaitForecast Predict(DispatchRequest request, Dictionary<DispatchPair, DispatchObservation> observations,
        ForecastWork[]? work = null, Dictionary<DispatchPair, ForecastTiming>? timings = null, DispatchCapacity? capacity = null,
        ActiveDispatch[]? active = null) =>
        QueueForecast.Estimate(request, Now, new(Now, work ?? [], false, new()), observations, (capacity ?? new()).Snapshot(),
            active ?? [], timings ?? new());
}
