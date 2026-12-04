using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Tokueue.Api;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class FleetObserverTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProbeSettings Settings = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), 2);
    private static readonly DispatchPair Pair = new("node", "primary");
    private static readonly RoutingNode Node = new(new Uri("http://node.example"), 3, 100);

    [Fact]
    public void Combines_measured_context_and_slots_with_configured_limits_and_resident_memory_estimates()
    {
        var model = Model("primary", "primary-alias", 60, 1024);
        var backup = Model("backup", "backup", 35);
        var report = Ready(MachineMode.Router,
            new MachineModel("actual-name", ["primary-alias"], MachineResidency.Loaded, 4, 1, 128),
            new MachineModel("backup", [], MachineResidency.Loaded, 2, 1));

        var projected = Project(Node, [model, backup], report);

        projected[Pair].CanDispatch.Should().BeTrue();
        projected[Pair].IsResident.Should().BeTrue();
        projected[Pair].AvailableSlots.Should().Be(1);
        projected[Pair].ContextTokens.Should().Be(128);
        projected[Pair].MemoryPressure.Should().Be(0.95);
        projected[Pair].EstimatedLoadTime.Should().Be(TimeSpan.Zero);
        projected[Pair].ValidUntil.Should().Be(Now.AddSeconds(3));
    }

    [Fact]
    public void Unknown_external_memory_is_unmeasured_and_a_known_over_budget_lower_bound_still_blocks_dispatch()
    {
        var model = Model("primary", "backend", 90, 512);
        var other = Model("other", "other", 30);
        var report = Ready(MachineMode.Router,
            new MachineModel("backend", [], MachineResidency.Loaded, 1, 0, 1024),
            new MachineModel("other", [], MachineResidency.Loading),
            new MachineModel("external", [], MachineResidency.Loaded));

        var projected = Project(Node, [model, other], report)[Pair];
        projected.CanDispatch.Should().BeFalse();
        projected.ContextTokens.Should().Be(512);
        projected.MemoryPressure.Should().BeNull();
    }

    [Theory]
    [InlineData(MachineResidency.Loaded, true, true)]
    [InlineData(MachineResidency.Sleeping, true, false)]
    [InlineData(MachineResidency.Registered, false, false)]
    [InlineData(MachineResidency.Loading, false, false)]
    [InlineData(MachineResidency.Unknown, false, false)]
    public void Dispatch_requires_a_serving_child_and_missing_slot_metrics_use_the_configured_limit(
        MachineResidency residency, bool serving, bool resident)
    {
        var result = Project(Node with { MemoryBudgetMiB = null }, [Model("primary", "backend")],
            Ready(MachineMode.Fixed, new MachineModel("backend", [], residency)))[Pair];

        result.CanDispatch.Should().Be(serving);
        result.IsResident.Should().Be(resident);
        result.AvailableSlots.Should().Be(serving ? Node.MaxSlots : 0);
    }

    [Theory]
    [InlineData(MachineResidency.Registered, true, true)]
    [InlineData(MachineResidency.Registered, false, false)]
    [InlineData(MachineResidency.Loading, false, true)]
    [InlineData(MachineResidency.Failed, true, true)]
    [InlineData(MachineResidency.Failed, false, false)]
    [InlineData(MachineResidency.Unknown, false, false)]
    [InlineData(MachineResidency.Downloading, false, false)]
    public void Router_cold_candidates_get_a_provisional_slot_only_if_preparation_is_allowed(
        MachineResidency state, bool allowed, bool preparable)
    {
        var result = Project(Node, [Model("primary", "backend")],
            Ready(MachineMode.Router, new MachineModel("backend", [], state, ColdStartAllowed: allowed)))[Pair];

        result.CanDispatch.Should().Be(preparable);
        result.AvailableSlots.Should().Be(preparable ? 1 : 0);
        result.EstimatedLoadTime.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_fixed_model_name_mismatch_is_definitive_only_while_the_measurement_is_fresh()
    {
        var result = Project(Node, [Model("primary", "backend")],
            Ready(MachineMode.Fixed, new MachineModel("Backend", [], MachineResidency.Loaded)))[Pair];

        result.FixedModelMismatch.Should().BeTrue();
        result.ProvesIncompatible(default, Now).Should().BeTrue();
        result.ProvesIncompatible(default, Now.AddMinutes(1)).Should().BeFalse();

        var offline = Project(Node, [Model("primary", "backend")],
            new MachineObservation(Now, MachineMode.Unknown, MachineAvailability.Unavailable, null, []))[Pair];
        offline.CanDispatch.Should().BeFalse();
        offline.ProvesIncompatible(default, Now).Should().BeFalse();
    }

    [Fact]
    public void Residency_generation_changes_after_a_loss_or_a_stale_interval()
    {
        var models = new[] { Model("primary", "backend") };
        var running = Ready(MachineMode.Router, new MachineModel("backend", [], MachineResidency.Loaded));
        var first = Project(Node, models, running);
        var lost = Project(Node, models,
            Ready(MachineMode.Router, new MachineModel("backend", [], MachineResidency.Registered)), first);
        var returned = Project(Node, models, running, lost);
        var stale = Project(Node, models, running with { ObservedAt = Now.AddMinutes(1) }, returned);

        lost[Pair].ResidencyGeneration.Should().NotBe(first[Pair].ResidencyGeneration);
        returned[Pair].ResidencyGeneration.Should().Be(lost[Pair].ResidencyGeneration);
        stale[Pair].ResidencyGeneration.Should().NotBe(returned[Pair].ResidencyGeneration);
    }

    [Fact]
    public void Moving_an_alias_between_resident_models_changes_the_generation()
    {
        var models = new[] { Model("primary", "backend") };
        var first = Project(Node, models, Ready(MachineMode.Router,
            new MachineModel("one", ["backend"], MachineResidency.Loaded),
            new MachineModel("two", [], MachineResidency.Loaded)));
        var moved = Project(Node, models, Ready(MachineMode.Router,
            new MachineModel("one", [], MachineResidency.Loaded),
            new MachineModel("two", ["backend"], MachineResidency.Loaded)), first);

        moved[Pair].IsResident.Should().BeTrue();
        moved[Pair].CanonicalModel.Should().Be("two");
        moved[Pair].ResidencyGeneration.Should().BeGreaterThan(first[Pair].ResidencyGeneration);
    }

    [Fact]
    public async Task A_slow_probe_times_out_without_preventing_other_nodes_from_publishing_and_recovering()
    {
        var routing = Fleet("slow", "healthy");
        var scheduler = new SynchronousScheduler(Guid.NewGuid());
        var observations = new DispatchObservations(scheduler);
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = new FleetObserver(routing, new ProbeClient(async (uri, cancellation) =>
        {
            if (uri.Host == "slow.example" && !allowRecovery.Task.IsCompleted)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                }
                finally
                {
                    slowCancelled.TrySetResult();
                }
            }

            return Ready(MachineMode.Fixed, new MachineModel("backend", [], MachineResidency.Loaded)) with
            {
                ObservedAt = DateTimeOffset.UtcNow
            };
        }), observations, TimeProvider.System, NullLogger<FleetObserver>.Instance);
        var cancellation = TestContext.Current.CancellationToken;
        await observer.StartAsync(cancellation);
        try
        {
            await Observe(() => observations.Snapshot.GetValueOrDefault(new DispatchPair("healthy", "model"))?.CanDispatch == true);
            await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            await Observe(() => observations.Snapshot.GetValueOrDefault(new DispatchPair("slow", "model"))?.ObservedAt is not null);
            observations.Snapshot[new DispatchPair("slow", "model")].CanDispatch.Should().BeFalse();

            allowRecovery.TrySetResult();
            await Observe(() => observations.Snapshot.GetValueOrDefault(new DispatchPair("slow", "model"))?.CanDispatch == true);
        }
        finally
        {
            await observer.StopAsync(cancellation);
        }
    }

    [Fact]
    public async Task Shutdown_cancels_an_in_flight_probe_without_publishing_an_outage()
    {
        var routing = Fleet("node");
        routing = routing with { Observation = routing.Observation with { ProbeTimeout = TimeSpan.FromMinutes(1) } };
        var observations = new DispatchObservations(new SynchronousScheduler(Guid.NewGuid()));
        observations.Publish(FleetObserver.InitialSnapshot(routing));
        var initial = observations.Snapshot;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldProbe = new TaskCompletionSource<MachineObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = new FleetObserver(routing, new ProbeClient((_, cancellation) =>
        {
            started.TrySetResult();
            return heldProbe.Task.WaitAsync(cancellation);
        }), observations, TimeProvider.System, NullLogger<FleetObserver>.Instance);

        var cancellation = TestContext.Current.CancellationToken;
        var deadline = TimeSpan.FromSeconds(5);
        await observer.StartAsync(cancellation);
        try
        {
            await started.Task.WaitAsync(deadline, cancellation);
        }
        finally
        {
            await observer.StopAsync(cancellation).WaitAsync(deadline, cancellation);
        }

        observer.ExecuteTask!.IsCanceled.Should().BeTrue();
        observations.Snapshot.Should().BeSameAs(initial);
    }

    [Fact]
    public async Task Probe_concurrency_is_bounded_even_when_more_nodes_are_due()
    {
        var routing = Fleet("one", "two", "three");
        var count = 0;
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observations = new DispatchObservations(new SynchronousScheduler(Guid.NewGuid()));
        using var observer = new FleetObserver(routing with
        {
            Observation = routing.Observation with { ProbeTimeout = TimeSpan.FromSeconds(10) }
        }, new ProbeClient(async (_, cancellation) =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                twoStarted.TrySetResult();
            }
            await release.Task.WaitAsync(cancellation);
            return Ready(MachineMode.Fixed, new MachineModel("backend", [], MachineResidency.Loaded));
        }), observations, TimeProvider.System, NullLogger<FleetObserver>.Instance);

        var cancellation = TestContext.Current.CancellationToken;
        await observer.StartAsync(cancellation);
        try
        {
            await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            Volatile.Read(ref count).Should().Be(2);
            release.TrySetResult();
            await Observe(() => observations.Snapshot.Values.Count(observation => observation.CanDispatch == true) == 3);
        }
        finally
        {
            release.TrySetResult();
            await observer.StopAsync(cancellation);
        }
    }

    [Fact]
    public async Task Node_aliases_share_one_probe_and_use_the_smallest_caps_and_largest_model_estimate()
    {
        var routing = Fleet("one", "alias") with
        {
            Nodes = new Dictionary<string, RoutingNode>
            {
                ["one"] = new(new Uri("http://machine.example/"), 3, 10),
                ["alias"] = new(new Uri("http://MACHINE.example:80"), 2, null)
            },
            Models = new Dictionary<string, RoutingModel>
            {
                ["model"] = new("first-alias", ["one"], [], 4, null, null, null),
                ["alias"] = new("second-alias", ["alias"], [], 6, null, null, null)
            },
            Observation = new ProbeSettings(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), 2)
        };
        var calls = 0;
        var observations = new DispatchObservations(new SynchronousScheduler(Guid.NewGuid()));
        using var observer = new FleetObserver(routing, new ProbeClient((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Ready(MachineMode.Router,
                new MachineModel("actual", ["first-alias", "second-alias"], MachineResidency.Loaded, 3, 1)));
        }), observations, TimeProvider.System, NullLogger<FleetObserver>.Instance);
        var cancellation = TestContext.Current.CancellationToken;
        await observer.StartAsync(cancellation);
        try
        {
            await Observe(() => observations.Snapshot.Values.Count(observation => observation.CanDispatch == true) == 2);
            Volatile.Read(ref calls).Should().Be(1);
            observations.Snapshot.Values.Should().OnlyContain(observation => observation.CanonicalModel == "actual" &&
                observation.AvailableSlots == 1 && observation.MemoryPressure == 0.6 && observation.Resources!.MaxSlots == 2);
        }
        finally
        {
            await observer.StopAsync(cancellation);
        }
    }

    private static async Task Observe(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static RoutingConfiguration Fleet(params string[] ids) =>
        new(ids.ToDictionary(id => id, id => new RoutingNode(new Uri($"http://{id}.example"), 1, null)),
            new Dictionary<string, RoutingModel> { ["model"] = new("backend", ids, [], null, null, null, null) },
            new Dictionary<string, ModelGroup>(),
            new ProbeSettings(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), 2));

    private static Dictionary<DispatchPair, DispatchObservation> Project(
        RoutingNode node, IReadOnlyList<KeyValuePair<string, RoutingModel>> models, MachineObservation machine,
        IReadOnlyDictionary<DispatchPair, DispatchObservation>? before = null) =>
        FleetObserver.Project("node", node, models, machine, Settings, before ?? new Dictionary<DispatchPair, DispatchObservation>())
            .ToDictionary(item => item.Key, item => item.Value);

    private static KeyValuePair<string, RoutingModel> Model(string id, string backend, int? memory = null, int? context = null) =>
        KeyValuePair.Create(id, new RoutingModel(backend, ["node"], [], memory, context, null, TimeSpan.FromSeconds(1)));

    private static MachineObservation Ready(MachineMode mode, params MachineModel[] models) =>
        new(Now, mode, MachineAvailability.Ready, 3, models);

    private sealed class ProbeClient(Func<Uri, CancellationToken, Task<MachineObservation>> observe) : IInferenceMachineClient
    {
        public Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken) => observe(baseUrl, cancellationToken);

        public Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The read-only observer must not load a model.");

        public Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The read-only observer must not unload a model.");
    }
}
