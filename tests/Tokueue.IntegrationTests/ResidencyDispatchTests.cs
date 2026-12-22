using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed class ResidencyDispatchTests(AdmissionPostgres postgres) : IClassFixture<AdmissionPostgres>
{
    [Fact]
    public async Task The_idle_router_restores_the_model_with_the_most_recent_dispatches()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, allowIdleControls: true);
        await using var api = Start(connectionString, backend).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Residency:IdleCheckIntervalMs"] = "500"
            })));
        using var client = CreateClient(api);

        // These rows would make beta win if old, foreign-host, or unsent assignments counted.
        var factory = api.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>();
        await using (var database = await factory.CreateDbContextAsync(token))
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (rig, assignedAt, sent) in new[]
            {
                ("local", now.AddHours(-25), true), ("other", now.AddHours(-1), true), ("local", now.AddHours(-1), false)
            })
            {
                for (var index = 0; index < 3; index++)
                {
                    database.StatusExecutions.Add(new StatusExecution
                    {
                        Id = Guid.NewGuid(), Rig = rig, Model = "beta", ModelGroup = "second",
                        AssignedAt = assignedAt, DispatchedAt = sent ? assignedAt : null
                    });
                }
            }
            database.StatusExecutions.Add(new StatusExecution
            {
                Id = Guid.NewGuid(), Rig = "local", Model = "local", ModelGroup = "default",
                AssignedAt = now.AddHours(-25), DispatchedAt = now.AddHours(-23)
            });
            await database.SaveChangesAsync(token);
        }

        foreach (var group in new[] { "default", "second" })
        {
            using var completed = await Complete(client, group, token);
            completed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        while (!backend.Controls.Contains("unload:beta"))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        while (backend.Controls.Count(step => step == "load:alpha") < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        backend.Controls.Should().Equal("load:alpha", "infer:alpha", "defer-unload:alpha",
            "unload:alpha", "load:beta", "infer:beta", "unload:beta", "load:alpha");
    }

    [Fact]
    public async Task An_accepted_submission_restarts_safely_after_a_crash_during_model_preparation()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var crash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstBackend = new RouterBackend(connectionString) { ReleaseLoad = crash };
        Guid submissionId;
        Guid deliveryId;
        await using (var first = Start(connectionString, firstBackend))
        {
            using var client = CreateClient(first);
            client.DefaultRequestHeaders.Add("X-Async", "true");
            client.DefaultRequestHeaders.Add("X-CallbackUrl", "https://callbacks.example");
            using var accepted = await Complete(client, "default", token);
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
            submissionId = (await accepted.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("submission_id").GetGuid();
            try
            {
                await firstBackend.LoadStarted.Task.WaitAsync(token);
                var preparing = await ReadAsync(first);
                preparing.Status.Should().Be(ExecutionStatus.Queued);
                preparing.Callback!.Status.Should().Be(DeliveryStatus.WaitingForOutcome);
                deliveryId = preparing.Callback.Id;
                firstBackend.Controls.Should().Equal("load:alpha");
                await first.DisposeAsync().AsTask().WaitAsync(token);
            }
            finally
            {
                crash.TrySetResult();
            }
        }

        var secondBackend = new RouterBackend(connectionString);
        await using var restarted = Start(connectionString, secondBackend);
        using var restartedClient = CreateClient(restarted);
        var completed = await ReadAsync(restarted);
        while (completed.Status is ExecutionStatus.Queued or ExecutionStatus.Dispatching)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            completed = await ReadAsync(restarted);
        }
        completed.Status.Should().Be(ExecutionStatus.Succeeded);
        completed.Outcome.Should().Contain("fake-completion");
        completed.Callback!.Id.Should().Be(deliveryId);
        completed.Callback.Status.Should().Be(DeliveryStatus.Pending);
        firstBackend.Controls.Should().Equal("load:alpha");
        secondBackend.Controls.Should().Equal("load:alpha", "infer:alpha");

        async Task<Submission> ReadAsync(WebApplicationFactory<Program> host)
        {
            var factory = host.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>();
            await using var database = await factory.CreateDbContextAsync(token);
            return await database.Submissions.AsNoTracking().Include(row => row.Callback).SingleAsync(row => row.Id == submissionId, token);
        }
    }

    [Fact]
    public async Task Two_aliases_share_one_cold_load_and_run_in_two_slots_on_the_same_physical_node()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new RouterBackend(connectionString, slots: 2, residentLimit: 2)
        {
            ReleaseLoad = releaseLoad,
            ReleaseInference = releaseInference
        };
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, maxSlots: 2, shareAlias: true).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        var first = Complete(client, "default", token);
        var second = Complete(client, "alias", token);
        try
        {
            await backend.LoadStarted.Task.WaitAsync(token);
            while (logs.Entries.Count(entry => entry.ContainsKey("ScanRankingDuration")) != 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }
            (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, token))
                .Should().Be(2);
            backend.Controls.Should().Equal("load:alpha");
            releaseLoad.TrySetResult();
            await backend.ParallelInferenceStarted.Task.WaitAsync(token);
            (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Dispatching' """, token))
                .Should().Be(2);
        }
        finally
        {
            releaseLoad.TrySetResult();
            releaseInference.TrySetResult();
        }

        using var firstResponse = await first;
        using var secondResponse = await second;
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.Controls.Should().BeEquivalentTo(["load:alpha", "infer:alpha", "infer:alpha"]);
        (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Succeeded' """, token))
            .Should().Be(2L);
        var durations = logs.Entries.Where(entry => entry.ContainsKey("DispatchOutcome")).ToArray();
        durations.Should().HaveCount(2);
        durations.Should().OnlyContain(entry => entry["ModelPreparationDuration"] is TimeSpan);
        var load = logs.Entries.Single(entry => entry.ContainsKey("LoadDuration"));
        load["LoadDuration"].Should().BeOfType<TimeSpan>();
        var initiator = durations.Single(entry => Equals(entry["DispatchAttemptId"], load["DispatchAttemptId"]));
        load["RequestId"].Should().Be(initiator["RequestId"]);
        load["SubmissionId"].Should().Be(initiator["SubmissionId"]);
        load["RouterInstanceId"].Should().Be(initiator["RouterInstanceId"]);
    }

    [Fact]
    public async Task An_alias_that_moves_after_the_fleet_snapshot_is_deferred_and_dispatched_to_its_new_canonical_model()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, aliasMoved: true);
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, shareAlias: true, manualObservations: true).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        var publisher = api.Services.GetRequiredService<DispatchObservations>();
        var pair = new DispatchPair("alias", "alias");
        publisher.Publish(new Dictionary<DispatchPair, DispatchObservation> { [pair] = new(CanonicalModel: "alpha") });
        var request = Complete(client, "alias", token);
        while (!logs.Has("NextAttemptAt", "ModelId", "alias"))
        {
            backend.Controls.Should().BeEmpty();
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        backend.Controls.Should().BeEmpty();

        publisher.Publish(new Dictionary<DispatchPair, DispatchObservation> { [pair] = new(CanonicalModel: "beta") });
        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.Controls.Should().Equal("infer:beta");
        backend.LastInferenceModel.Should().Be("beta");
    }

    [Fact]
    public async Task Denied_cold_preparation_does_not_evict_the_warm_fallback_or_keep_its_reservation()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, residentLimit: 2, betaLoaded: true)
        {
            AlphaColdStartAllowed = false
        };
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, allowAlternative: true, manualObservations: true, memoryBudgetMiB: 10)
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        client.DefaultRequestHeaders.Add("X-SpecificModel", "local");
        var resources = new NodeCapacity(1, 10, 2,
            [new("alpha", null, null, 6, false, false), new("beta", 1, 0, 7, true, true)]);
        api.Services.GetRequiredService<DispatchObservations>().Publish(new Dictionary<DispatchPair, DispatchObservation>
        {
            [new("local", "local")] = new(IsResident: false, AvailableSlots: 1, Resources: resources, CanonicalModel: "alpha"),
            [new("local", "beta")] = new(IsResident: true, AvailableSlots: 1, Resources: resources, CanonicalModel: "beta")
        });

        using var response = await Complete(client, "default", token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.Controls.Should().Equal("infer:beta");
        AssertFallback(logs, response, deferredAttempts: 1);
    }

    [Fact]
    public async Task Distinct_cold_models_share_slots_but_cannot_reserve_the_same_last_memory()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new RouterBackend(connectionString, slots: 2, residentLimit: 2)
        {
            ReleaseLoad = releaseLoad,
            ReleaseInference = releaseInference
        };
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, maxSlots: 2).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        var alpha = Complete(client, "default", token);
        await backend.LoadStarted.Task.WaitAsync(token);
        var beta = Complete(client, "second", token);
        try
        {
            await ObserveSecondQueued();
            backend.Controls.Should().Equal("load:alpha");
            releaseLoad.TrySetResult();
            await backend.InferenceStarted.Task.WaitAsync(token);
            await ObserveSecondQueued();
            backend.Controls.Should().Equal("load:alpha", "infer:alpha");
            logs.Has("ScanRankingDuration", "ModelId", "beta").Should().BeFalse();
        }
        finally
        {
            releaseLoad.TrySetResult();
            releaseInference.TrySetResult();
        }
        using var first = await alpha;
        using var second = await beta;
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.Controls.Should().Equal("load:alpha", "infer:alpha", "defer-unload:alpha", "unload:alpha", "load:beta", "infer:beta");

        async Task ObserveSecondQueued()
        {
            while (await CountAsync(connectionString, """
                SELECT COUNT(*) FROM "Submissions" WHERE "ModelGroup" = 'second' AND "Status" = 'Queued'
                """, token) == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }
        }
    }

    [Fact]
    public async Task Cold_dispatch_stays_queued_during_controls_and_commits_before_inference()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString);
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);

        using var alpha = await Complete(client, "default", token);
        alpha.StatusCode.Should().Be(HttpStatusCode.OK, await alpha.Content.ReadAsStringAsync(token));
        using var beta = await Complete(client, "second", token);
        beta.StatusCode.Should().Be(HttpStatusCode.OK, await beta.Content.ReadAsStringAsync(token));

        backend.Controls.Should().Equal("load:alpha", "infer:alpha", "defer-unload:alpha",
            "unload:alpha", "load:beta", "infer:beta");
        var unload = logs.Entries.Single(entry => entry.ContainsKey("UnloadDuration"));
        var betaRequest = RequestId(beta);
        var betaDispatch = logs.Require("DispatchOutcome", "RequestId", betaRequest);
        unload["DispatchAttemptId"].Should().Be(betaDispatch["DispatchAttemptId"]);
        unload["UnloadDuration"].Should().BeOfType<TimeSpan>();
        var deferred = logs.Require("NextAttemptAt", "RequestId", betaRequest);
        deferred["DispatchAttemptId"].Should().NotBe(betaDispatch["DispatchAttemptId"]);
        deferred["ModelId"].Should().Be("beta");
        deferred["ModelPreparationDuration"].Should().BeOfType<TimeSpan>();
        deferred.Should().NotContainKey("InferenceDuration");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_perpetually_deferred_preference_yields_to_an_available_alternative(bool asynchronous)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, deferAlpha: true);
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, allowAlternative: true).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        client.DefaultRequestHeaders.Add("X-SpecificModel", "local");
        if (asynchronous)
        {
            client.DefaultRequestHeaders.Add("X-Async", "true");
            client.DefaultRequestHeaders.Add("X-CallbackUrl", "https://callbacks.example");
        }

        using var completed = await Complete(client, "default", token);

        completed.StatusCode.Should().Be(asynchronous ? HttpStatusCode.Created : HttpStatusCode.OK);
        if (asynchronous)
        {
            while (!logs.Has("DispatchOutcome", "RequestId", RequestId(completed)))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }
            (await CountAsync(connectionString, """
                SELECT COUNT(*) FROM "CallbackDeliveries" WHERE "Status" = 'Pending'
                """, token)).Should().Be(1L);
        }
        backend.Controls.Should().Equal("load:alpha", "infer:beta");
        AssertFallback(logs, completed, deferredAttempts: 1);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Download_policy_denial_uses_a_warm_alternative_without_eviction_or_duplicate_inference(
        bool inventoryChangesDuringPreparation, int deferredAttempts)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, deferAlpha: inventoryChangesDuringPreparation, betaLoaded: true)
        {
            AlphaColdStartAllowed = inventoryChangesDuringPreparation,
            DenyAlphaLoad = true
        };
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, allowAlternative: true).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = CreateClient(api);
        client.DefaultRequestHeaders.Add("X-SpecificModel", "local");

        using var completed = await Complete(client, "default", token);

        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync(token));
        backend.Controls.Should().Equal(inventoryChangesDuringPreparation
            ? ["deny-load:alpha", "infer:beta"] : ["infer:beta"]);
        AssertFallback(logs, completed, deferredAttempts);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.BadGateway, "model_preparation_failed")]
    [InlineData(false, HttpStatusCode.BadRequest, "context_length_exceeded")]
    public async Task A_failed_load_or_insufficient_verified_context_never_starts_inference(
        bool rejectLoad, HttpStatusCode status, string code)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var backend = new RouterBackend(connectionString, rejectAlpha: rejectLoad, readyContextTokens: 10);
        await using var api = Start(connectionString, backend);
        using var client = CreateClient(api);

        using var result = await Complete(client, "default", token, maxCompletionTokens: 20);

        result.StatusCode.Should().Be(status);
        using var body = JsonDocument.Parse(await result.Content.ReadAsStringAsync(token));
        body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
        backend.Controls.Should().Equal("load:alpha");
        (await CountAsync(connectionString, """
            SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Failed' AND "CompletedAt" IS NOT NULL
            """, token)).Should().Be(1L);
        if (rejectLoad)
        {
            using var next = await Complete(client, "second", token);
            next.StatusCode.Should().Be(HttpStatusCode.OK);
            backend.Controls.Should().Equal("load:alpha", "load:beta", "infer:beta");
        }
    }

    [Fact]
    public async Task Disconnect_during_preparation_abandons_the_submission_without_issuing_inference()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new RouterBackend(connectionString) { ReleaseLoad = release };
        await using var api = Start(connectionString, backend);
        using var client = CreateClient(api);
        var pending = Complete(client, "default", caller.Token);
        try
        {
            await backend.LoadStarted.Task.WaitAsync(token);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            while (await CountAsync(connectionString, """
                SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Abandoned' AND "CompletedAt" IS NOT NULL AND "Outcome" IS NULL
                """, token) == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }
        }
        finally
        {
            release.TrySetResult();
        }

        using var followup = await Complete(client, "default", token);
        followup.StatusCode.Should().Be(HttpStatusCode.OK);
        backend.Controls.Should().Equal("load:alpha", "infer:alpha");
    }

    [Fact]
    public async Task Highest_priority_dispatches_first_when_the_rig_recovers_after_cancellation()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connectionString = await postgres.CreateDatabaseAsync(token);
        var releaseInference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inferredPrompts = new ConcurrentQueue<string>();
        var pauseNextProbe = 0;
        var backend = new RouterBackend(connectionString)
        {
            ReleaseInference = releaseInference,
            OnInference = request =>
            {
                using var body = JsonDocument.Parse(request.Body);
                inferredPrompts.Enqueue(body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
            },
            BeforeObserve = async cancellationToken =>
            {
                if (Interlocked.Exchange(ref pauseNextProbe, 0) != 0)
                {
                    probeStarted.TrySetResult();
                    await releaseProbe.Task.WaitAsync(cancellationToken);
                }
            }
        };
        using var logs = new TraceLogs();
        await using var api = Start(connectionString, backend, manualObservations: true).WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new FixedClock(DateTimeOffset.UtcNow)));
        });
        using var client = CreateClient(api);
        using var urgentClient = CreateClient(api);
        urgentClient.DefaultRequestHeaders.Add("X-ExpectedLatency", "immediate");
        urgentClient.DefaultRequestHeaders.Add("X-Async", "true");
        urgentClient.DefaultRequestHeaders.Add("X-CallbackUrl", "https://callbacks.example");

        var publisher = api.Services.GetRequiredService<DispatchObservations>();
        var pair = new DispatchPair("local", "local");
        var available = new Dictionary<DispatchPair, DispatchObservation> { [pair] = new(CanonicalModel: "alpha") };
        publisher.Publish(available);
        var blocker = Complete(client, "default", caller.Token, prompt: "blocker");
        await backend.InferenceStarted.Task.WaitAsync(token);
        var conversation = Complete(client, "default", token, prompt: "conversation");
        using var immediate = await Complete(urgentClient, "default", token, prompt: "immediate");
        immediate.StatusCode.Should().Be(HttpStatusCode.Created);
        var urgentId = RequestId(immediate);
        while (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, token) < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }

        Interlocked.Exchange(ref pauseNextProbe, 1);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocker);
        await probeStarted.Task.WaitAsync(token);
        publisher.Publish(new Dictionary<DispatchPair, DispatchObservation> { [pair] = new(CanDispatch: false) });
        releaseInference.SetResult();
        releaseProbe.SetResult();
        while (!logs.Has("NextAttemptAt", "RequestId", urgentId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }

        publisher.Publish(available);
        while (inferredPrompts.Count < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        inferredPrompts.Take(2).Should().Equal("blocker", "immediate");

        using var completed = await conversation;
        completed.StatusCode.Should().Be(HttpStatusCode.OK);
        while (!logs.Has("DispatchOutcome", "RequestId", urgentId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }

        inferredPrompts.Should().Equal("blocker", "immediate", "conversation");
    }

    private static Guid RequestId(HttpResponseMessage response) => Guid.Parse(response.Headers.GetValues("X-Request-Id").Single());

    private static void AssertFallback(TraceLogs logs, HttpResponseMessage response, int deferredAttempts)
    {
        var requestId = RequestId(response);
        var resolved = logs.Require("DispatchOutcome", "RequestId", requestId);
        resolved["ModelId"].Should().Be("beta");
        resolved["ResponseStatusCode"].Should().Be(200);
        resolved["InferenceDuration"].Should().BeOfType<TimeSpan>();
        var deferred = logs.Entries.Where(entry => Equals(entry.GetValueOrDefault("RequestId"), requestId) &&
            entry.ContainsKey("NextAttemptAt")).ToArray();
        deferred.Should().HaveCount(deferredAttempts);
        foreach (var attempt in deferred)
        {
            attempt["ModelId"].Should().Be("local");
            attempt["SubmissionId"].Should().Be(resolved["SubmissionId"]);
            attempt["DispatchAttemptId"].Should().NotBe(resolved["DispatchAttemptId"]);
            attempt.Should().NotContainKey("InferenceDuration");
        }
    }

    private static WebApplicationFactory<Program> Start(
        string connectionString, RouterBackend backend, bool allowAlternative = false, int maxSlots = 1, bool shareAlias = false,
        bool manualObservations = false, int? memoryBudgetMiB = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Bootstrap:ApiKey", "residency-test-key");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var routing = new Dictionary<string, string?>
                {
                    ["Callbacks:Destinations:integration:Url"] = "https://callbacks.example",
                    ["Callbacks:Destinations:integration:Addresses"] = "127.0.0.1",
                    ["Routing:Observation:PollIntervalMs"] = "100",
                    ["Routing:Nodes:local:BaseUrl"] = "http://router.example",
                    ["Routing:Nodes:local:MaxSlots"] = maxSlots.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["Routing:Nodes:local:MemoryBudgetMiB"] =
                        (memoryBudgetMiB ?? (allowAlternative ? 20 : 10)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["Routing:Models:local:BackendModel"] = "alpha",
                    ["Routing:Models:local:EstimatedMemoryMiB"] = "6",
                    ["Routing:Models:beta:BackendModel"] = "beta",
                    ["Routing:Models:beta:EstimatedMemoryMiB"] = "7",
                    ["Routing:Models:beta:Nodes"] = "local",
                    ["Routing:Groups:default:Models"] = allowAlternative ? "local,beta" : "local",
                    ["Routing:Groups:second:Models"] = "beta"
                };
                if (shareAlias)
                {
                    routing["Routing:Nodes:alias:BaseUrl"] = "http://ROUTER.example:80/";
                    routing["Routing:Nodes:alias:MaxSlots"] = routing["Routing:Nodes:local:MaxSlots"];
                    routing["Routing:Models:alias:BackendModel"] = "alpha-alias";
                    routing["Routing:Models:alias:EstimatedMemoryMiB"] = "6";
                    routing["Routing:Models:alias:Nodes"] = "alias";
                    routing["Routing:Groups:alias:Models"] = "alias";
                }
                configuration.AddInMemoryCollection(routing);
            });
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IInferenceMachineClient>(backend);
                services.AddSingleton<IInferenceClient>(backend);
                services.Remove(services.Single(service => service.ImplementationType == typeof(Tokueue.Api.CallbackDeliveryWorker)));
                if (manualObservations)
                {
                    services.Remove(services.Single(service => service.ImplementationType == typeof(Tokueue.Api.FleetObserver)));
                }
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> api)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "residency-test-key");
        return client;
    }

    private static async Task<long> CountAsync(string connectionString, string query, CancellationToken token)
    {
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(query, database);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    private static Task<HttpResponseMessage> Complete(
        HttpClient client, string model, CancellationToken token, int? maxCompletionTokens = null, string prompt = "Hello.") =>
        client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model,
            messages = new[] { new { role = "user", content = prompt } },
            max_completion_tokens = maxCompletionTokens
        }, token);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RouterBackend(
        string connectionString, bool deferAlpha = false, bool rejectAlpha = false, int readyContextTokens = 1024,
        int slots = 1, int? residentLimit = null, bool aliasMoved = false, bool betaLoaded = false, bool allowIdleControls = false)
        : IInferenceMachineClient, IInferenceClient
    {
        private readonly ConcurrentDictionary<string, MachineResidency> states = new(StringComparer.Ordinal)
        {
            ["alpha"] = aliasMoved ? MachineResidency.Loaded : MachineResidency.Registered,
            ["beta"] = deferAlpha || aliasMoved || betaLoaded ? MachineResidency.Loaded : MachineResidency.Registered
        };
        private int rejectUnload = 1;
        private int runningInferences;

        public ConcurrentQueue<string> Controls { get; } = new();
        public TaskCompletionSource LoadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource InferenceStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ParallelInferenceStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? ReleaseLoad { get; init; }
        public TaskCompletionSource? ReleaseInference { get; init; }
        public string? LastInferenceModel { get; private set; }
        public bool AlphaColdStartAllowed { get; init; } = true;
        public bool DenyAlphaLoad { get; init; }

        public Func<CancellationToken, Task>? BeforeObserve { get; init; }
        public Action<InferenceRequest>? OnInference { get; init; }

        public async Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken)
        {
            if (BeforeObserve is { } beforeObserve)
            {
                await beforeObserve(cancellationToken);
            }
            return new MachineObservation(DateTimeOffset.UtcNow, MachineMode.Router, MachineAvailability.Ready,
                residentLimit ?? (deferAlpha ? 2 : 1), states.Select(entry =>
                {
                    string[] aliases = entry.Key == (aliasMoved ? "beta" : "alpha") ? ["alpha-alias"] : [];
                    return entry.Value == MachineResidency.Loaded
                        ? new MachineModel(entry.Key, aliases, entry.Value, slots, 0, readyContextTokens)
                        : new MachineModel(entry.Key, aliases, entry.Value,
                            ColdStartAllowed: entry.Key != "alpha" || AlphaColdStartAllowed);
                }).ToArray());
        }

        public async Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken token)
        {
            await VerifyQueuedDuringPreparationAsync(token);
            if (DenyAlphaLoad && model == "alpha")
            {
                Controls.Enqueue($"deny-load:{model}");
                return MachineOperationResult.DownloadPolicyDenied;
            }
            Controls.Enqueue($"load:{model}");
            LoadStarted.TrySetResult();
            if (ReleaseLoad is { } release)
            {
                await release.Task.WaitAsync(token);
            }
            if (deferAlpha && model == "alpha")
            {
                return MachineOperationResult.Unavailable;
            }
            if (rejectAlpha && model == "alpha")
            {
                return MachineOperationResult.Rejected;
            }
            states[model] = MachineResidency.Loaded;
            return MachineOperationResult.Accepted;
        }

        public async Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken token)
        {
            await VerifyQueuedDuringPreparationAsync(token);
            if (Interlocked.Exchange(ref rejectUnload, 0) != 0)
            {
                Controls.Enqueue($"defer-unload:{model}");
                return MachineOperationResult.Rejected;
            }
            Controls.Enqueue($"unload:{model}");
            states[model] = MachineResidency.Registered;
            return MachineOperationResult.Accepted;
        }

        public async Task<InferenceResponse> CompleteChatAsync(InferenceRequest request, CancellationToken token)
        {
            OnInference?.Invoke(request);
            (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Dispatching' """, token))
                .Should().BeGreaterThan(0);
            LastInferenceModel = request.Model;
            states[request.Model].Should().Be(MachineResidency.Loaded);
            Controls.Enqueue($"infer:{request.Model}");
            InferenceStarted.TrySetResult();
            if (ReleaseInference is { } release)
            {
                if (Interlocked.Increment(ref runningInferences) == 2)
                {
                    ParallelInferenceStarted.TrySetResult();
                }
                await release.Task.WaitAsync(token);
            }
            return new InferenceResponse(200, """
                {"id":"fake-completion","object":"chat.completion","created":42,"model":"resident",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}]}
                """);
        }

        private async Task VerifyQueuedDuringPreparationAsync(CancellationToken token)
        {
            if (allowIdleControls)
            {
                return;
            }
            (await CountAsync(connectionString, """SELECT COUNT(*) FROM "Submissions" WHERE "Status" = 'Queued' """, token))
                .Should().BeGreaterThan(0);
        }
    }
}
