using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Tokueue.Core;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class ModelResidencyTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Idle_checks_are_per_physical_host_and_keep_recently_used_models_until_due()
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]), ("other", 1, [Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1)),
            Policy("other", null, ("beta", 1))], clock: clock);
        var node = Target("beta");
        var alias = Target("beta", "alias", "http://NODE:80/");
        var other = Target("beta", "other", "http://other");
        var scans = 0;
        Task Check(DispatchTarget target) => CheckIdle(manager, fake, target, _ =>
        {
            scans++;
            return Task.FromResult<ModelUsage[]>([new(target, 2, DateTimeOffset.UnixEpoch)]);
        });

        (await Acquire(manager, Target("alpha"))).Lease!.Dispose();
        await Check(node);
        clock.Advance(TimeSpan.FromMinutes(14));
        await Check(alias);
        await Check(other);
        scans.Should().Be(0);
        fake.Controls.Should().BeEmpty();

        clock.Advance(TimeSpan.FromMinutes(1));
        await Check(alias);
        await Check(node);
        await Check(other);
        scans.Should().Be(1);
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");

        clock.Advance(TimeSpan.FromMinutes(14));
        await Check(other);
        scans.Should().Be(2);
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta", "other:load:beta");
    }

    [Fact]
    public async Task Activity_between_probes_restarts_the_idle_window()
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var beta = Target("beta");
        Task Check() => CheckIdle(manager, fake, beta, _ =>
            Task.FromResult<ModelUsage[]>([new(beta, 1, DateTimeOffset.UnixEpoch)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(14));
        (await Acquire(manager, Target("alpha"))).Lease!.Dispose();
        clock.Advance(TimeSpan.FromMinutes(1));
        await Check();
        fake.Controls.Should().BeEmpty();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Idle_preload_combines_model_alias_usage_and_respects_both_budgets()
    {
        var fake = new Machine(("node", 2, [Warm("old"), Cold("most") with { Aliases = ["first", "second"] },
            Cold("large"), Cold("small"), Cold("uncounted")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", 10, ("old", 4), ("first", 6), ("second", 7),
            ("large", 5), ("small", 3), ("uncounted", 2))], clock: clock);
        var node = Target("old");
        fake.OnLoad = (address, model, _) =>
        {
            fake.Set(address, model == "most" ? Warm(model) with { Aliases = ["first", "second"] } : Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var now = DateTimeOffset.UnixEpoch;
        Task Check() => CheckIdle(manager, fake, node, _ => Task.FromResult<ModelUsage[]>(
            [new(Target("large"), 4, now), new(Target("first"), 3, now), new(Target("second"), 2, now),
             new(Target("small"), 1, now)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();

        fake.Controls.Should().Equal("node:unload:old", "node:load:most", "node:load:small");
    }

    [Fact]
    public async Task Idle_preload_preserves_models_that_are_already_in_the_desired_set()
    {
        var fake = new Machine(("node", 2, [Warm("popular"), Warm("unused"), Cold("favorite")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", 10, ("popular", 6), ("unused", 2), ("favorite", 4))], clock: clock);
        var node = Target("favorite");
        var now = DateTimeOffset.UnixEpoch;
        Task Check() => CheckIdle(manager, fake, node, _ => Task.FromResult<ModelUsage[]>(
            [new(node, 3, now), new(Target("popular"), 2, now)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();

        fake.Controls.Should().Equal("node:unload:unused", "node:load:favorite");
    }

    [Fact]
    public async Task Traffic_that_finishes_during_the_telemetry_read_invalidates_the_idle_pass()
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var beta = Target("beta");
        var reading = Signal();
        var usage = new TaskCompletionSource<ModelUsage[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Check() => CheckIdle(manager, fake, beta, _ =>
        {
            reading.TrySetResult();
            return usage.Task;
        });

        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        var check = Check();
        await reading.Task.WaitAsync(Cancellation);
        (await Acquire(manager, Target("alpha"))).Lease!.Dispose();
        usage.SetResult([new(beta, 1, DateTimeOffset.UnixEpoch)]);
        await check;

        fake.Controls.Should().BeEmpty();
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Theory]
    [InlineData(MachineResidency.Loaded)]
    [InlineData(MachineResidency.Loading)]
    public async Task External_activity_seen_during_the_telemetry_read_restarts_the_idle_window(MachineResidency residency)
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var beta = Target("beta");
        var reading = Signal();
        var usage = new TaskCompletionSource<ModelUsage[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Check() => CheckIdle(manager, fake, beta, _ =>
        {
            reading.TrySetResult();
            return usage.Task;
        });
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        var check = Check();
        await reading.Task.WaitAsync(Cancellation);

        fake.Set(beta.BaseUrl, Warm("alpha") with { Residency = residency, BusySlots = 1 });
        var busyProbe = Check();
        fake.Set(beta.BaseUrl, Warm("alpha"));
        var quietProbe = Check();
        usage.SetResult([new(beta, 1, DateTimeOffset.UnixEpoch)]);
        await Task.WhenAll(check, busyProbe, quietProbe).WaitAsync(Cancellation);

        fake.Controls.Should().BeEmpty();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Probing_the_idle_checks_own_load_allows_it_to_prepare_the_next_model()
    {
        var fake = new Machine(("node", 2, [Cold("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var alpha = Target("alpha");
        var loading = Signal();
        var release = Signal();
        fake.OnLoad = async (address, model, token) =>
        {
            if (model == "alpha")
            {
                fake.Set(address, Cold(model) with { Residency = MachineResidency.Loading });
                loading.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            fake.Set(address, Warm(model));
            return MachineOperationResult.Accepted;
        };
        Task Check() => CheckIdle(manager, fake, alpha, _ => Task.FromResult<ModelUsage[]>(
            [new(alpha, 2, DateTimeOffset.UnixEpoch), new(Target("beta"), 1, DateTimeOffset.UnixEpoch)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        var check = Check();
        await loading.Task.WaitAsync(Cancellation);
        var loadingProbe = Check();
        release.SetResult();
        await Task.WhenAll(check, loadingProbe).WaitAsync(Cancellation);

        fake.Controls.Should().Equal("node:load:alpha", "node:load:beta");
    }

    [Theory]
    [InlineData(2, MachineOperationResult.Accepted, true)]
    [InlineData(1, MachineOperationResult.Accepted, true)]
    [InlineData(2, MachineOperationResult.Unavailable, false)]
    public async Task Idle_preload_continues_after_a_verified_failure_and_stops_after_an_uncertain_load(
        int slots, MachineOperationResult result, bool tryFallback)
    {
        var fake = new Machine(("node", slots, [Cold("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var alpha = Target("alpha");
        fake.OnLoad = (address, model, _) =>
        {
            if (model == "alpha")
            {
                if (result == MachineOperationResult.Accepted)
                {
                    fake.Set(address, Cold(model) with { Residency = MachineResidency.Failed });
                }
                return Task.FromResult(result);
            }
            fake.Set(address, Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        Task Check() => CheckIdle(manager, fake, alpha, _ => Task.FromResult<ModelUsage[]>(
            [new(alpha, 2, DateTimeOffset.UnixEpoch), new(Target("beta"), 1, DateTimeOffset.UnixEpoch)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();

        fake.Controls.Should().Equal(tryFallback ? ["node:load:alpha", "node:load:beta"] : ["node:load:alpha"]);
    }

    [Fact]
    public async Task Foreground_work_can_acquire_a_warm_model_while_a_preload_is_still_being_verified()
    {
        var fake = new Machine(("node", 2, [Warm("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var beta = Target("beta");
        var loading = Signal();
        fake.OnLoad = (address, model, _) =>
        {
            fake.Set(address, Cold(model) with { Residency = MachineResidency.Loading });
            loading.TrySetResult();
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        Task Check() => CheckIdle(manager, fake, beta, _ => Task.FromResult<ModelUsage[]>(
            [new(beta, 1, DateTimeOffset.UnixEpoch)]));
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        var check = Check();
        await loading.Task.WaitAsync(Cancellation);

        try
        {
            var ready = await Acquire(manager, Target("alpha")).WaitAsync(TimeSpan.FromSeconds(1), Cancellation);
            using var lease = ready.Lease;
            ready.Status.Should().Be(ResidencyStatus.Ready);
        }
        finally
        {
            fake.Set(beta.BaseUrl, Warm("beta"));
            await check.WaitAsync(Cancellation);
        }
    }

    [Theory]
    [InlineData("observe", false)]
    [InlineData("load", false)]
    [InlineData("unload", true)]
    public async Task Foreground_activity_cancels_stalled_idle_io_and_quarantines_unverified_controls(
        string operation, bool reserveFirst)
    {
        var fake = new Machine(("node", operation == "unload" ? 2 : 3,
            [Warm("alpha"), Warm("victim"), Cold("beta"), Cold("gamma")]));
        var clock = new TestClock();
        var capacity = new DispatchCapacity();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("victim", 1), ("beta", 1), ("gamma", 1))],
            timeout: TimeSpan.FromMinutes(1), clock: clock, capacity: capacity);
        var alpha = Target("alpha");
        var beta = Target("beta");
        var started = Signal();
        var interrupted = Signal();
        var release = Signal();
        async Task HoldAsync(CancellationToken token)
        {
            started.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                interrupted.TrySetResult();
                throw;
            }
        }
        async Task<MachineOperationResult> Control(Uri _, string model, CancellationToken token)
        {
            await HoldAsync(token);
            return MachineOperationResult.Unavailable;
        }
        if (operation == "load")
        {
            fake.OnLoad = Control;
        }
        if (operation == "unload")
        {
            fake.OnUnload = Control;
        }
        Task Check() => CheckIdle(manager, fake, beta, _ =>
        {
            if (operation == "observe")
            {
                fake.BeforeObserve = (_, token) =>
                {
                    fake.BeforeObserve = null;
                    return HoldAsync(token);
                };
            }
            return Task.FromResult<ModelUsage[]>(
                [new(beta, 2, DateTimeOffset.UnixEpoch), new(alpha, 1, DateTimeOffset.UnixEpoch)]);
        });
        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        var check = Check();
        await started.Task.WaitAsync(Cancellation);

        try
        {
            if (reserveFirst)
            {
                var candidate = new RankedDispatch(
                    new QueuedSubmission(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch,
                        LatencyClass.Immediate, null, null, false),
                    alpha, new DispatchScore(0, 0, false, false, null, 0, null, null, null));
                using var reservation = capacity.Allocate([candidate], new Dictionary<DispatchPair, DispatchObservation>()).Single().Lease;
                await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(1), Cancellation);
            }

            var ready = await Acquire(manager, alpha).WaitAsync(TimeSpan.FromSeconds(1), Cancellation);
            using var pin = ready.Lease;
            ready.Status.Should().Be(ResidencyStatus.Ready);
            interrupted.Task.IsCompletedSuccessfully.Should().BeTrue();
            if (operation != "observe")
            {
                (await Acquire(manager, Target("gamma"))).Status.Should().Be(ResidencyStatus.Deferred);
            }
            fake.Controls.Should().Equal(operation switch
            {
                "load" => ["node:load:beta"],
                "unload" => ["node:unload:victim"],
                _ => []
            });
        }
        finally
        {
            release.TrySetResult();
            await check.WaitAsync(Cancellation);
        }
    }

    [Fact]
    public async Task Missing_telemetry_and_a_storage_failure_keep_resident_models()
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var beta = Target("beta");
        var attempts = 0;
        Task CheckFailure() => CheckIdle(manager, fake, beta, _ =>
        {
            attempts++;
            return Task.FromException<ModelUsage[]>(new TimeoutException());
        });
        await CheckFailure();
        clock.Advance(TimeSpan.FromMinutes(15));
        await CheckFailure();
        clock.Advance(TimeSpan.FromMinutes(15));
        await CheckIdle(manager, fake, beta, _ => Task.FromResult(Array.Empty<ModelUsage>()));

        attempts.Should().Be(1);
        fake.Controls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MachineMode.Fixed, MachineAvailability.Ready, 1, false, 0)]
    [InlineData(MachineMode.Router, MachineAvailability.Unavailable, 1, false, 0)]
    [InlineData(MachineMode.Router, MachineAvailability.Ready, null, false, 0)]
    [InlineData(MachineMode.Router, MachineAvailability.Ready, 0, false, 0)]
    [InlineData(MachineMode.Router, MachineAvailability.Ready, 1, true, 0)]
    [InlineData(MachineMode.Router, MachineAvailability.Ready, 1, false, 1)]
    [InlineData(MachineMode.Router, MachineAvailability.Ready, 1, false, null)]
    public async Task Idle_reconciliation_requires_a_supported_router_with_proven_idle_slots(
        MachineMode mode, MachineAvailability availability, int? limit, bool autoEviction, int? busySlots)
    {
        var fake = new Machine(("node", 1, [Cold("beta")]));
        var clock = new TestClock();
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);
        var target = Target("beta");
        var observation = new MachineObservation(DateTimeOffset.UnixEpoch, mode, availability, limit,
            [Warm("alpha") with { BusySlots = busySlots }, Cold("beta")]) { UsesAutomaticMemoryEviction = autoEviction };
        var scans = 0;
        Task Check() => manager.ReconcileIdleAsync(target.BaseUrl, observation, _ =>
        {
            scans++;
            return Task.FromResult<ModelUsage[]>([new(target, 1, DateTimeOffset.UnixEpoch)]);
        }, Cancellation);

        await Check();
        clock.Advance(TimeSpan.FromMinutes(15));
        await Check();

        scans.Should().Be(0);
        fake.Controls.Should().BeEmpty();
    }

    private static async Task CheckIdle(ModelResidency manager, Machine machine, DispatchTarget target,
        Func<CancellationToken, Task<ModelUsage[]>> readUsage) =>
        await manager.ReconcileIdleAsync(target.BaseUrl, await machine.ObserveAsync(target.BaseUrl, Cancellation),
            readUsage, Cancellation);

    [Fact]
    public async Task Concurrent_waiters_share_a_load_and_one_cancellation_does_not_cancel_it()
    {
        var fake = new Machine(("node", 2, [Cold("alpha")]));
        var started = Signal();
        var finish = Signal();
        fake.OnLoad = async (target, model, token) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
            fake.Set(target, Warm(model));
            return MachineOperationResult.Accepted;
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);
        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

        var first = manager.AcquireAsync(Target("alpha"), abandoned.Token, Cancellation);
        await started.Task.WaitAsync(Cancellation);
        var second = manager.AcquireAsync(Target("alpha", baseUrl: "http://node/?ignore=1"), Cancellation, Cancellation);
        await abandoned.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        finish.TrySetResult();
        var ready = await second;
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
        lease.Should().NotBeNull();
        ready.ContextTokens.Should().Be(1024);
        ready.TotalSlots.Should().Be(2);
        ready.BusySlots.Should().Be(0);
        fake.Controls.Should().Equal("node:load:alpha");
        manager.RecentLoadTime(Target("alpha")).Should().NotBeNull();
    }

    [Fact]
    public async Task Shutdown_can_drain_a_preparation_after_its_only_waiter_disconnects()
    {
        var fake = new Machine(("node", 2, [Cold("alpha")]));
        var started = Signal();
        var released = Signal();
        fake.OnLoad = async (_, _, _) =>
        {
            started.TrySetResult();
            await released.Task.WaitAsync(Cancellation);
            return MachineOperationResult.Unavailable;
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var shuttingDown = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

        var waiter = manager.AcquireAsync(Target("alpha"), caller.Token, shuttingDown.Token);
        await started.Task.WaitAsync(Cancellation);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        await shuttingDown.CancelAsync();
        var drain = manager.DrainAsync();
        try
        {
            drain.IsCompleted.Should().BeFalse();
        }
        finally
        {
            released.TrySetResult();
        }
        await drain.WaitAsync(Cancellation);
    }

    [Fact]
    public async Task A_follower_whose_alias_moves_during_a_shared_load_does_not_get_the_old_model_lease()
    {
        var fake = new Machine(("node", 2, [Cold("alpha") with { Aliases = ["first", "second"] }, Warm("beta")]));
        var started = Signal();
        var release = Signal();
        fake.OnLoad = async (target, model, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            fake.Set(target, Warm(model) with { Aliases = ["first"] });
            fake.Set(target, Warm("beta") with { Aliases = ["second"] });
            return MachineOperationResult.Accepted;
        };
        var manager = Create(fake, [Policy("node", null, ("first", 1), ("second", 1))]);

        var first = manager.AcquireAsync(Target("first"), Cancellation, Cancellation, expectedModel: "alpha");
        await started.Task.WaitAsync(Cancellation);
        var second = manager.AcquireAsync(Target("second"), Cancellation, Cancellation, expectedModel: "alpha");
        release.TrySetResult();

        var ready = await first;
        using var lease = ready.Lease;
        ready.CanonicalModel.Should().Be("alpha");
        var moved = await second;
        moved.Status.Should().Be(ResidencyStatus.Deferred);
        moved.Lease.Should().BeNull();
        fake.Controls.Should().Equal("node:load:alpha");
    }

    [Fact]
    public async Task Eviction_waits_for_the_last_lease_even_for_a_different_logical_node_id_and_alias()
    {
        var fake = new Machine(("node", 1, [Warm("alpha") with { Aliases = ["a"] }, Cold("beta")]));
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))]);

        var first = await Acquire(manager, Target("alpha"));
        var second = await Acquire(manager, Target("a", "friendly", "http://node/?alias=1"));
        first.Lease!.Dispose();
        first.Lease.Dispose();
        var blocked = await Acquire(manager, Target("beta"));

        blocked.Status.Should().Be(ResidencyStatus.Deferred);
        fake.Controls.Should().BeEmpty();

        second.Lease!.Dispose();
        var ready = await Acquire(manager, Target("beta"));
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(null, false)]
    [InlineData(0, true)]
    public async Task Memory_pressure_only_evicts_models_with_known_idle_slots(int? busySlots, bool canLoad)
    {
        var fake = new Machine(("node", 3, [Warm("alpha") with { BusySlots = busySlots }, Cold("beta")]));
        var manager = Create(fake, [Policy("node", 10, ("alpha", 6), ("beta", 7))]);

        var result = await Acquire(manager, Target("beta"));
        using var lease = result.Lease;

        result.Status.Should().Be(canLoad ? ResidencyStatus.Ready : ResidencyStatus.Deferred);
        fake.Controls.Should().Equal(canLoad ? ["node:unload:alpha", "node:load:beta"] : []);
    }

    [Theory]
    [InlineData("missing occupant", ResidencyStatus.Deferred)]
    [InlineData("missing target", ResidencyStatus.Failed)]
    [InlineData("larger than budget", ResidencyStatus.Failed)]
    public async Task Missing_or_impossible_memory_capacity_never_makes_speculative_evictions(
        string scenario, ResidencyStatus expected)
    {
        var fake = new Machine(("node", 2, [Warm("alpha"), Cold("beta")]));
        var policy = scenario switch
        {
            "missing occupant" => Policy("node", 10, ("beta", 7)),
            "missing target" => Policy("node", 10, ("alpha", 5)),
            _ => Policy("node", 10, ("alpha", 5), ("beta", 11))
        };
        var manager = Create(fake, [policy]);

        var result = await Acquire(manager, Target("beta"));

        result.Status.Should().Be(expected);
        fake.Controls.Should().BeEmpty();
    }

    [Fact]
    public async Task Counts_in_progress_backend_loads_and_preserves_known_pins_when_capacity_is_insufficient()
    {
        var fake = new Machine(("node", 3, [Warm("alpha"), Cold("beta") with { Residency = MachineResidency.Loading }, Cold("gamma")]));
        var manager = Create(fake, [Policy("node", 10, ("alpha", 2), ("beta", 6), ("gamma", 7))]);
        using var pinned = (await Acquire(manager, Target("alpha"))).Lease;

        var result = await Acquire(manager, Target("gamma"));

        result.Status.Should().Be(ResidencyStatus.Deferred);
        fake.Controls.Should().BeEmpty();
    }

    [Fact]
    public async Task Waits_for_verified_unload_and_load_readiness_in_the_same_node_lifecycle()
    {
        var fake = new Machine(("node", 1, [Warm("alpha"), Cold("beta")]));
        var unloadRequested = Signal();
        var loadRequested = Signal();
        fake.OnUnload = (_, _, _) =>
        {
            unloadRequested.TrySetResult();
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        fake.OnLoad = (node, model, _) =>
        {
            fake.Set(node, Cold(model) with { Residency = MachineResidency.Loading });
            loadRequested.TrySetResult();
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))]);

        var acquire = Acquire(manager, Target("beta"));
        await unloadRequested.Task.WaitAsync(Cancellation);
        acquire.IsCompleted.Should().BeFalse();
        fake.Controls.Should().Equal("node:unload:alpha");
        fake.Set(new Uri("http://node"), Cold("alpha"));
        await loadRequested.Task.WaitAsync(Cancellation);
        acquire.IsCompleted.Should().BeFalse();
        fake.Set(new Uri("http://node"), Warm("beta"));
        var result = await acquire;
        using var lease = result.Lease;

        result.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rechecks_fresh_inventory_after_eviction_before_sending_a_load(bool targetAlreadyLoaded)
    {
        var fake = new Machine(("node", 2, [Warm("alpha"), Cold("beta"), Cold("gamma")]));
        fake.OnUnload = (node, model, _) =>
        {
            fake.Set(node, Cold(model));
            fake.Set(node, targetAlreadyLoaded ? Warm("beta") : Cold("gamma") with { Residency = MachineResidency.Loading });
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var manager = Create(fake, [Policy("node", 10, ("alpha", 6), ("beta", 7), ("gamma", 6))]);

        var outcome = await Acquire(manager, Target("beta"));
        using var lease = outcome.Lease;

        outcome.Status.Should().Be(targetAlreadyLoaded ? ResidencyStatus.Ready : ResidencyStatus.Deferred);
        fake.Controls.Should().Equal("node:unload:alpha");
    }

    [Fact]
    public async Task Lost_load_acknowledgement_holds_capacity_until_fresh_state_resolves_it()
    {
        var fake = new Machine(("node", 1, [Cold("alpha"), Cold("beta")]));
        fake.OnLoad = (node, model, _) =>
        {
            if (model == "alpha")
            {
                return Task.FromResult(MachineOperationResult.Unavailable);
            }
            fake.Set(node, Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var manager = Create(fake, [Policy("node", 10, ("alpha", 6), ("beta", 6), ("gamma", 1))]);

        (await Acquire(manager, Target("alpha"))).Status.Should().Be(ResidencyStatus.Deferred);
        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        fake.Controls.Should().Equal("node:load:alpha");

        fake.Set(new Uri("http://node"), Cold("alpha") with { Residency = MachineResidency.Loading });
        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        fake.Set(new Uri("http://node"), Cold("alpha") with { Residency = MachineResidency.Failed });
        var recover = await Acquire(manager, Target("beta"));
        using var lease = recover.Lease;

        recover.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:load:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Ambiguous_unload_fences_the_model_and_cold_loads_until_it_is_observed_cold()
    {
        var fake = new Machine(("node", 2, [Warm("alpha"), Cold("beta"), Warm("gamma")]));
        fake.OnUnload = (_, _, _) => Task.FromResult(MachineOperationResult.Unavailable);
        var manager = Create(fake, [Policy("node", 12, ("alpha", 6), ("beta", 7), ("gamma", 1))]);
        var unaffected = await Acquire(manager, Target("gamma"));
        using var unaffectedLease = unaffected.Lease;

        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        (await Acquire(manager, Target("alpha"))).Status.Should().Be(ResidencyStatus.Deferred);
        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        fake.Controls.Should().Equal("node:unload:alpha");

        fake.Set(new Uri("http://node"), Cold("alpha"));
        var ready = await Acquire(manager, Target("beta"));
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:unload:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Recovery_from_an_ambiguous_retry_does_not_treat_the_old_failed_state_as_new_evidence()
    {
        var fake = new Machine(("node", 1, [Cold("alpha") with { Residency = MachineResidency.Failed }, Cold("beta")]));
        var clock = new TestClock();
        fake.OnLoad = (node, model, _) =>
        {
            if (model == "alpha")
            {
                return Task.FromResult(MachineOperationResult.Unavailable);
            }
            fake.Set(node, Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))], clock: clock);

        (await Acquire(manager, Target("alpha"))).Status.Should().Be(ResidencyStatus.Deferred);
        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        clock.Advance(TimeSpan.FromSeconds(6));
        var ready = await Acquire(manager, Target("beta"));
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:load:alpha", "node:load:beta");
        manager.RecentLoadTime(Target("beta")).Should().NotBeNull();
        clock.Advance(TimeSpan.FromMinutes(16));
        manager.RecentLoadTime(Target("beta")).Should().BeNull();
    }

    [Fact]
    public async Task A_load_timeout_releases_its_pin_and_does_not_block_another_machine()
    {
        var fake = new Machine(("node", 1, [Cold("alpha"), Cold("beta")]), ("other", 1, [Warm("gamma")]));
        var started = Signal();
        fake.OnLoad = async (node, model, token) =>
        {
            if (model == "alpha")
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            fake.Set(node, Warm(model));
            return MachineOperationResult.Accepted;
        };
        var manager = Create(fake,
            [Policy("node", null, ("alpha", 1), ("beta", 1)), Policy("other", null, ("gamma", 1))],
            timeout: TimeSpan.FromMilliseconds(150));

        var timingOut = Acquire(manager, Target("alpha"));
        await started.Task.WaitAsync(Cancellation);
        var unrelated = await Acquire(manager, Target("gamma", "other", "http://other"));
        using var unrelatedLease = unrelated.Lease;

        unrelated.Status.Should().Be(ResidencyStatus.Ready);
        (await timingOut).Status.Should().Be(ResidencyStatus.Failed);
        (await Acquire(manager, Target("beta"))).Status.Should().Be(ResidencyStatus.Deferred);
        fake.Set(new Uri("http://node"), Cold("alpha") with { Residency = MachineResidency.Failed });
        var recovered = await Acquire(manager, Target("beta"));
        using var recoveredLease = recovered.Lease;

        recovered.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:load:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Explicit_load_failure_releases_capacity_and_a_later_request_can_load()
    {
        var fake = new Machine(("node", 1, [Cold("alpha"), Cold("beta")]));
        fake.OnLoad = (node, model, _) =>
        {
            if (model == "alpha")
            {
                fake.Set(node, Cold(model) with { Residency = MachineResidency.Failed });
                return Task.FromResult(MachineOperationResult.Accepted);
            }
            fake.Set(node, Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))]);

        var failed = await Acquire(manager, Target("alpha"));
        var second = await Acquire(manager, Target("beta"));
        using var lease = second.Lease;

        failed.Status.Should().Be(ResidencyStatus.Failed);
        second.Status.Should().Be(ResidencyStatus.Ready);
        manager.RecentLoadTime(Target("alpha")).Should().BeNull();
        fake.Controls.Should().Equal("node:load:alpha", "node:load:beta");
    }

    [Fact]
    public async Task Denied_cold_start_leaves_an_unrelated_idle_model_resident_and_usable()
    {
        var fake = new Machine(("node", 1, [Cold("remote") with { ColdStartAllowed = false }, Warm("local")]));
        var manager = Create(fake, [Policy("node", null, ("remote", 1), ("local", 1))]);

        var denied = await Acquire(manager, Target("remote"));
        var ready = await Acquire(manager, Target("local"));
        using var lease = ready.Lease;

        denied.Status.Should().Be(ResidencyStatus.Deferred);
        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().BeEmpty();
    }

    [Fact]
    public async Task Policy_denial_during_load_clears_the_pending_change_for_another_cold_model()
    {
        var fake = new Machine(("node", 1, [Cold("remote"), Cold("local")]));
        var manager = Create(fake, [Policy("node", null, ("remote", 1), ("local", 1))]);
        fake.OnLoad = (address, model, _) =>
        {
            fake.Set(address, Cold(model) with { ColdStartAllowed = false });
            return Task.FromResult(MachineOperationResult.DownloadPolicyDenied);
        };

        var denied = await Acquire(manager, Target("remote"));
        fake.OnLoad = null;
        var ready = await Acquire(manager, Target("local"));
        using var lease = ready.Lease;

        denied.Status.Should().Be(ResidencyStatus.Deferred);
        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().Equal("node:load:remote", "node:load:local");
    }

    [Theory]
    [InlineData("competing load", ResidencyStatus.Deferred)]
    [InlineData("already loaded", ResidencyStatus.Ready)]
    [InlineData("already loading", ResidencyStatus.Ready)]
    [InlineData("disappeared", ResidencyStatus.Deferred)]
    [InlineData("downloading", ResidencyStatus.Deferred)]
    [InlineData("download policy changed", ResidencyStatus.Deferred)]
    [InlineData("unsupported", ResidencyStatus.Failed)]
    [InlineData("still eligible", ResidencyStatus.Failed)]
    public async Task A_rejected_load_is_classified_using_fresh_backend_state(string state, ResidencyStatus expected)
    {
        var fake = new Machine(("node", 1, [Cold("alpha"), Cold("beta")]));
        fake.OnLoad = (address, model, _) =>
        {
            if (state == "competing load")
            {
                fake.Set(address, Cold("beta") with { Residency = MachineResidency.Loading });
            }
            if (state == "already loaded")
            {
                fake.Set(address, Warm(model));
            }
            if (state == "already loading")
            {
                fake.Set(address, Cold(model) with { Residency = MachineResidency.Loading });
                var observed = 0;
                fake.BeforeObserve = (_, _) =>
                {
                    if (Interlocked.Increment(ref observed) == 2)
                    {
                        fake.Set(address, Warm(model));
                    }
                    return Task.CompletedTask;
                };
            }
            if (state == "disappeared")
            {
                fake.Remove(address, model);
            }
            if (state == "downloading")
            {
                fake.Set(address, Cold(model) with { Residency = MachineResidency.Downloading });
            }
            if (state == "download policy changed")
            {
                fake.Set(address, Cold(model) with { ColdStartAllowed = false });
            }
            return Task.FromResult(state == "unsupported" ? MachineOperationResult.Unsupported : MachineOperationResult.Rejected);
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))]);

        var result = await Acquire(manager, Target("alpha"));
        using var lease = result.Lease;

        result.Status.Should().Be(expected);
        fake.Controls.Should().Equal("node:load:alpha");
        manager.RecentLoadTime(Target("alpha")).Should().BeNull();
    }

    [Fact]
    public async Task Fixed_model_is_leased_without_router_controls()
    {
        var fake = new Machine(("node", 1, [Warm("alpha")])) { Mode = MachineMode.Fixed };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);

        var result = await Acquire(manager, Target("alpha"));
        using var lease = result.Lease;

        result.Status.Should().Be(ResidencyStatus.Ready);
        result.ContextTokens.Should().Be(1024);
        fake.Controls.Should().BeEmpty();
        manager.RecentLoadTime(Target("alpha")).Should().BeNull();
    }

    [Fact]
    public async Task Fresh_full_slots_defer_a_lease_even_if_the_model_is_resident()
    {
        var fake = new Machine(("node", 1, [Warm("alpha") with { BusySlots = 2 }]));
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);

        var result = await Acquire(manager, Target("alpha"));

        result.Status.Should().Be(ResidencyStatus.Deferred);
        result.Lease.Should().BeNull();
        fake.Controls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, MachineMode.Router)]
    [InlineData(0, MachineMode.Router)]
    [InlineData(1, MachineMode.Fixed)]
    public async Task A_cold_model_requires_managed_mode_and_a_known_capacity_bound(int? maximum, MachineMode mode)
    {
        var fake = new Machine(("node", maximum, [Cold("alpha")])) { Mode = mode };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);

        (await Acquire(manager, Target("alpha"))).Status.Should().Be(ResidencyStatus.Deferred);
        fake.Controls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_loading_child_can_finish_without_another_control_request()
    {
        var fake = new Machine(("node", 1, [Cold("alpha") with { Residency = MachineResidency.Loading }]));
        var observed = 0;
        fake.BeforeObserve = (address, _) =>
        {
            if (Interlocked.Increment(ref observed) == 2)
            {
                fake.Set(address, Warm("alpha"));
            }
            return Task.CompletedTask;
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);

        var result = await Acquire(manager, Target("alpha"));
        using var lease = result.Lease;

        result.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().BeEmpty();
        manager.RecentLoadTime(Target("alpha")).Should().BeNull();
    }

    [Fact]
    public async Task An_unconfigured_node_and_an_adapter_exception_fail_safely()
    {
        var fake = new Machine(("node", 1, [Warm("alpha")]));
        fake.BeforeObserve = (_, _) => throw new InvalidOperationException("backend observer failed");
        var manager = Create(fake, [Policy("node", null, ("alpha", 1))]);
        var unconfigured = Target("alpha", baseUrl: "http://unknown.example");

        (await Acquire(manager, unconfigured)).Status.Should().Be(ResidencyStatus.Failed);
        manager.Generation(unconfigured).Should().Be(0);
        manager.RecentLoadTime(unconfigured).Should().BeNull();
        (await Acquire(manager, Target("alpha"))).Status.Should().Be(ResidencyStatus.Failed);
        fake.BeforeObserve = null;
        var ready = await Acquire(manager, Target("alpha"));
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
    }

    [Fact]
    public async Task Cancelling_the_only_waiter_during_observation_prevents_control()
    {
        var fake = new Machine(("node", 1, [Cold("alpha"), Warm("beta")]));
        var entered = Signal();
        var release = Signal();
        fake.BeforeObserve = (_, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var manager = Create(fake, [Policy("node", null, ("alpha", 1), ("beta", 1))]);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var pending = manager.AcquireAsync(Target("alpha"), caller.Token, Cancellation);
        await entered.Task.WaitAsync(Cancellation);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        release.TrySetResult();
        var ready = await Acquire(manager, Target("beta"));
        using var lease = ready.Lease;

        ready.Status.Should().Be(ResidencyStatus.Ready);
        fake.Controls.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_requires_a_new_sample_after_load_and_defers_while_any_load_is_unsettled()
    {
        var fake = new Machine(("node", 2, [Cold("a"), Cold("b")]));
        var policy = Policy("node", 100, ("a", 30), ("b", 30)) with { MemoryMaxAge = TimeSpan.FromMinutes(1) };
        var manager = Create(fake, [policy]);
        fake.Sample = new(DateTimeOffset.UtcNow, 50);
        var replaced = Target("a") with { Revision = new string('a',64) };
        Assert.Equal(ResidencyStatus.Deferred, (await Acquire(manager, replaced)).Status);
        Assert.Empty(fake.Controls);
        using var first = (await Acquire(manager, Target("a"))).Lease;
        Assert.NotNull(first);
        Assert.Equal(ResidencyStatus.Deferred, (await Acquire(manager, Target("b"))).Status);
        fake.Set(Target("a").BaseUrl, Cold("a") with { Residency = MachineResidency.Loading });
        fake.Sample = new(DateTimeOffset.UtcNow, 50);
        Assert.Equal(ResidencyStatus.Deferred, (await Acquire(manager, Target("b"))).Status);
        fake.Set(Target("a").BaseUrl, Warm("a"));
        fake.Sample = new(DateTimeOffset.UtcNow, 50);
        using var next = (await Acquire(manager, Target("b"))).Lease;
        Assert.NotNull(next);
    }

    private static ModelResidency Create(
        Machine fake, IReadOnlyList<ResidencyNodePolicy> policies, TimeSpan? timeout = null, TimeProvider? clock = null,
        DispatchCapacity? capacity = null) =>
        new(fake, policies, new ResidencyOptions(
            timeout ?? TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), TimeSpan.FromMinutes(15)),
            clock ?? TimeProvider.System, NullLogger<ModelResidency>.Instance, capacity);

    private static Task<ResidencyResult> Acquire(ModelResidency manager, DispatchTarget target) =>
        manager.AcquireAsync(target, Cancellation, Cancellation);

    private static DispatchTarget Target(string model, string node = "node", string baseUrl = "http://node") =>
        new(node, model, new Uri(baseUrl), model);

    private static ResidencyNodePolicy Policy(string host, int? budget, params (string Model, int MiB)[] estimates) =>
        new(new Uri($"http://{host}"), budget, estimates.ToDictionary(estimate => estimate.Model, estimate => (int?)estimate.MiB));

    private static MachineModel Cold(string id) => new(id, [], MachineResidency.Registered, ColdStartAllowed: true);

    private static MachineModel Warm(string id) => new(id, [], MachineResidency.Loaded, 2, 0, 1024);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TestClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }

    private sealed class Machine : IInferenceMachineClient
    {
        private readonly Dictionary<string, (int? Limit, ConcurrentDictionary<string, MachineModel> Models)> nodes;

        public Machine(params (string Host, int? Limit, MachineModel[] Models)[] snapshots)
        {
            nodes = snapshots.ToDictionary(snapshot => snapshot.Host, snapshot =>
                (snapshot.Limit, new ConcurrentDictionary<string, MachineModel>(snapshot.Models.ToDictionary(model => model.Id))));
        }

        public MemorySample? Sample { get; set; }
        public MachineMode Mode { get; init; } = MachineMode.Router;
        public ConcurrentQueue<string> Controls { get; } = new();
        public Func<Uri, string, CancellationToken, Task<MachineOperationResult>>? OnLoad { get; set; }
        public Func<Uri, string, CancellationToken, Task<MachineOperationResult>>? OnUnload { get; set; }
        public Func<Uri, CancellationToken, Task>? BeforeObserve { get; set; }

        public void Set(Uri url, MachineModel model) => nodes[url.Host].Models[model.Id] = model;
        public void Remove(Uri url, string id) => nodes[url.Host].Models.TryRemove(id, out _);

        public async Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BeforeObserve is { } before)
            {
                await before(baseUrl, cancellationToken);
            }
            var node = nodes[baseUrl.Host];
            return new MachineObservation(
                DateTimeOffset.UtcNow, Mode, MachineAvailability.Ready, node.Limit,
                node.Models.Values.ToArray()) { Memory = Sample, CompleteInventory = Sample != null };
        }

        public Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken)
        {
            Controls.Enqueue($"{baseUrl.Host}:load:{model}");
            if (OnLoad is { } load)
            {
                return load(baseUrl, model, cancellationToken);
            }
            Set(baseUrl, Warm(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        }

        public Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken)
        {
            Controls.Enqueue($"{baseUrl.Host}:unload:{model}");
            if (OnUnload is { } unload)
            {
                return unload(baseUrl, model, cancellationToken);
            }
            Set(baseUrl, Cold(model));
            return Task.FromResult(MachineOperationResult.Accepted);
        }
    }
}
