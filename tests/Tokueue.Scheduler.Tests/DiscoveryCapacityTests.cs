using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class DiscoveryCapacityTests
{
    [Fact]
    public void Health_is_per_machine_even_without_routes_or_residents()
    {
        var now = DateTimeOffset.UtcNow;
        NodeReport Node(string name, bool online, int loaded, int loading) =>
            new(name, now, now.AddSeconds(1), online, loaded, loading, null, null, []);
        var cold = Node("a", true, 0, 0);
        Assert.Equal((1, 0, 0), PilotTelemetry.Counts([cold], now));
        NodeReport[] fleet = [Node("b", false, 1, 0), cold, Node("c", true, 2, 1)];
        Assert.Equal((1, 2, 1), PilotTelemetry.Counts(fleet, now));
        Assert.Equal((0, 0, 0), PilotTelemetry.Counts(fleet, now.AddSeconds(1)));
    }

    [Fact]
    public void Competing_starts_share_remaining_headroom_and_count_one_physical_model_once()
    {
        var now = DateTimeOffset.UtcNow;
        var caps = new NodeCapacity(4, 100, 3, [new("a", null, null, 30, false, false), new("b", null, null, 30, false, false)])
        { AvailableMiB = 50 };
        var targets = new[] { "a", "alias", "b" }.Select(id =>
            new DispatchTarget("node", id, new Uri("http://node"), id == "alias" ? "a" : id)).ToArray();
        var snapshot = targets.ToDictionary(t => t.Pair, t => new DispatchObservation(CanonicalModel:t.BackendModel, Resources:caps));
        var ranked = targets.Select(t => new RankedDispatch(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            now, default, null, null, true), t, new(0,0,false,false,false,0,1,0,true)));
        var leases = new DispatchCapacity().Allocate(ranked, snapshot);
        Assert.Equal(["a","a"], leases.Select(x => x.Lease.Model));
        foreach (var lease in leases) lease.Lease.Dispose();
    }
}
