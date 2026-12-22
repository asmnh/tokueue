using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.LlamaCppInference.Tests;

public sealed class LlamaCppMachineClientTests
{
    private static readonly Uri BaseUrl = new("http://machine.example/proxy/?reload=1");
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private const string FixedProps = """
        {"model_alias":"alpha","is_sleeping":false,"endpoint_slots":true,"total_slots":2,
         "default_generation_settings":{"n_ctx":1024}}
        """;
    private const string FixedInventory = """{"data":[{"id":"alpha","aliases":["alpha","a"]}]}""";
    private const string RouterProps = """{"role":"router","max_instances":2,"models_autoload":false}""";
    private const string ChildProps = """{"is_sleeping":false,"endpoint_slots":true,"total_slots":1}""";
    private const string IdleSlots = """[{"id":0,"is_processing":false,"n_ctx":768}]""";
    private const string BusySlots = """[{"id":0,"is_processing":true,"n_ctx":768}]""";
    private const string MixedSlots = """
        [{"id":0,"is_processing":true,"n_ctx":1024},{"id":1,"is_processing":false,"n_ctx":512}]
        """;

    [Theory]
    [InlineData("262144", 512)]
    [InlineData("256", 256)]
    [InlineData("0", 512)]
    [InlineData("-1", 512)]
    [InlineData("2147483648", 512)]
    [InlineData("\"128\"", 512)]
    public async Task Inventory_and_parallel_slots_use_the_smallest_positive_per_slot_limit(string value, int expected)
    {
        var catalog = $$$"""{"data":[{"id":"alpha","context_length":{{{value}}},"status":{"value":"loaded"}}]}""";
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", catalog),
            Get("/slots?model=alpha&autoload=0", MixedSlots));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observation.Models.Single().ContextTokens.Should().Be(expected);
        wire.Verify();
    }

    [Fact]
    public async Task Partial_slot_context_without_a_fallback_stays_unknown()
    {
        const string slots = """[{"id":0,"is_processing":false},{"id":1,"n_ctx":256,"is_processing":true}]""";
        using var wire = new Wire(Get("/props", FixedProps.Replace("1024", "0")), Get("/models", FixedInventory), Get("/slots", slots));
        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        observation.Models.Single().ContextTokens.Should().BeNull();
        wire.Verify();
    }

    [Fact]
    public async Task A_missing_slot_size_does_not_erase_a_smaller_observed_limit()
    {
        const string slots = """[{"id":0,"is_processing":false},{"id":1,"n_ctx":256,"is_processing":true}]""";
        using var wire = new Wire(Get("/props", FixedProps), Get("/models", FixedInventory), Get("/slots", slots));
        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        observation.Models.Single().ContextTokens.Should().Be(256);
        wire.Verify();
    }

    [Fact]
    public async Task Fixed_inventory_bounds_worker_properties_even_with_slots_disabled()
    {
        const string catalog = """{"data":[{"id":"alpha","context_length":384}]}""";
        using var wire = new Wire(Get("/props", FixedProps.Replace("true", "false")), Get("/models", catalog));
        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        observation.Models.Single().ContextTokens.Should().Be(384);
        wire.Verify();
    }

    [Fact]
    public async Task Observes_one_fixed_model_with_aliases_busy_count_and_conservative_context()
    {
        var clock = new TestClock();
        using var wire = new Wire(clock, Get("/props", FixedProps), Get("/models", FixedInventory), Get("/slots", MixedSlots));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observed.ObservedAt.Should().Be(clock.GetUtcNow());
        observed.Mode.Should().Be(MachineMode.Fixed);
        observed.Availability.Should().Be(MachineAvailability.Ready);
        observed.MaxResidentModels.Should().Be(1);
        var model = observed.Models.Should().ContainSingle().Subject;
        model.Id.Should().Be("alpha");
        model.Aliases.Should().Equal("a");
        model.Residency.Should().Be(MachineResidency.Loaded);
        model.TotalSlots.Should().Be(2);
        model.BusySlots.Should().Be(1);
        model.ContextTokens.Should().Be(512);
        wire.Verify();
    }

    [Fact]
    public async Task Replaces_previous_observation_when_the_server_becomes_unavailable()
    {
        var clock = new TestClock();
        using var wire = new Wire(clock, Get("/props", FixedProps), Get("/models", FixedInventory),
            Get("/slots", MixedSlots), Get("/props", "", 503));

        var first = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        clock.Advance();
        var next = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        next.ObservedAt.Should().BeAfter(first.ObservedAt);
        next.Availability.Should().Be(MachineAvailability.Unavailable);
        next.Mode.Should().Be(MachineMode.Unknown);
        next.MaxResidentModels.Should().BeNull();
        next.Models.Should().BeEmpty();
        wire.Verify();
    }

    [Theory]
    [InlineData(404, "", MachineAvailability.Unsupported)]
    [InlineData(501, "", MachineAvailability.Unsupported)]
    [InlineData(200, "<html/>", MachineAvailability.Unsupported)]
    [InlineData(200, """{"role":"unrecognized","model_alias":"alpha"}""", MachineAvailability.Unsupported)]
    [InlineData(401, "", MachineAvailability.Unavailable)]
    public async Task Distinguishes_missing_or_unknown_protocol_from_unavailability(
        int status, string body, MachineAvailability availability)
    {
        using var wire = new Wire(Get("/props", body, status));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observation.Availability.Should().Be(availability);
        observation.Models.Should().BeEmpty();
        wire.Verify();
    }

    [Fact]
    public async Task Sleeping_fixed_model_is_kept_distinct_and_slot_probe_does_not_wake_it()
    {
        using var wire = new Wire(Get("/props", FixedProps.Replace("false", "true")), Get("/models", FixedInventory));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        var model = observation.Models.Should().ContainSingle().Subject;
        model.Residency.Should().Be(MachineResidency.Sleeping);
        model.TotalSlots.Should().Be(2);
        model.BusySlots.Should().BeNull();
        model.ContextTokens.Should().Be(1024);
        wire.Verify();
    }

    [Theory]
    [InlineData("""{"role":"instance","model_alias":"alpha","is_sleeping":true}""", MachineResidency.Sleeping)]
    [InlineData("""{"role":"instance","model_alias":"alpha"}""", MachineResidency.Unknown)]
    public async Task An_explicit_instance_role_identifies_a_fixed_machine(string props, MachineResidency expected)
    {
        using var wire = new Wire(Get("/props", props), Get("/models", FixedInventory));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observed.Mode.Should().Be(MachineMode.Fixed);
        observed.Models.Should().ContainSingle().Subject.Residency.Should().Be(expected);
        wire.Verify();
    }

    [Theory]
    [InlineData("", 501)]
    [InlineData("[]", 200)]
    [InlineData("""[{"id":0,"is_processing":false},{"id":0,"is_processing":false}]""", 200)]
    [InlineData("""[{"id":0,"is_processing":false}]""", 200)]
    [InlineData("""[{"id":0,"is_processing":false},{"id":1}]""", 200)]
    public async Task Unreliable_slot_data_keeps_busy_count_unknown(string slots, int status)
    {
        using var wire = new Wire(Get("/props", FixedProps), Get("/models", FixedInventory), Get("/slots", slots, status));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        var model = observation.Models.Should().ContainSingle().Subject;
        model.TotalSlots.Should().Be(2);
        model.BusySlots.Should().BeNull();
        model.ContextTokens.Should().Be(1024);
        wire.Verify();
    }

    [Fact]
    public async Task Fixed_properties_can_disable_the_slot_request_while_retaining_known_limits()
    {
        var properties = FixedProps.Replace("\"endpoint_slots\":true", "\"endpoint_slots\":false");
        using var wire = new Wire(Get("/props", properties), Get("/models", FixedInventory));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        var model = observed.Models.Should().ContainSingle().Subject;
        model.TotalSlots.Should().Be(2);
        model.ContextTokens.Should().Be(1024);
        model.BusySlots.Should().BeNull();
        wire.Verify();
    }

    [Fact]
    public async Task Observes_router_inventory_and_checks_only_loaded_children_without_autoload()
    {
        const string catalog = """
            {"data":[{"id":"group/model:Q4&x","aliases":["friendly"],"status":{"value":"loaded"}},
                     {"id":"cold","status":{"value":"unloaded"},"context_length":128000},
                     {"id":"loading","status":{"value":"loading"}},
                     {"id":"sleeping","status":{"value":"sleeping"}},
                     {"id":"failed","status":{"value":"unloaded","failed":true,"exit_code":1}},
                     {"id":"later","status":{"value":"mystery"}},
                     {"id":"download","status":{"value":"downloading"}}]}
            """;
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", catalog),
            Get("/slots?model=group%2Fmodel%3AQ4%26x&autoload=0", IdleSlots),
            Get("/props?model=sleeping&autoload=0", """{"is_sleeping":true}"""));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observation.Mode.Should().Be(MachineMode.Router);
        observation.Availability.Should().Be(MachineAvailability.Ready);
        observation.MaxResidentModels.Should().Be(2);
        observation.Models.Select(model => model.Residency).Should().Equal(
            MachineResidency.Loaded, MachineResidency.Registered, MachineResidency.Loading, MachineResidency.Sleeping,
            MachineResidency.Failed, MachineResidency.Unknown, MachineResidency.Downloading);
        var loaded = observation.Models[0];
        loaded.Aliases.Should().Equal("friendly");
        loaded.TotalSlots.Should().Be(1);
        loaded.BusySlots.Should().Be(0);
        loaded.ContextTokens.Should().Be(768);
        observation.Models[1].ContextTokens.Should().Be(128000);
        observation.Models.Skip(2).Should().OnlyContain(model =>
            model.TotalSlots == null && model.BusySlots == null && model.ContextTokens == null);
        wire.Verify();
    }

    [Theory]
    [InlineData("", 404, MachineAvailability.Unsupported)]
    [InlineData("", 503, MachineAvailability.Unavailable)]
    [InlineData("""{"data":[{"id":"alpha","status":{"value":"loaded"}},{"id":"alpha"}]}""", 200, MachineAvailability.Unsupported)]
    [InlineData("""{"data":[{"id":"alpha","aliases":["beta"]},{"id":"beta"}]}""", 200, MachineAvailability.Unsupported)]
    [InlineData("""{"data":[{"id":"alpha","aliases":"beta"}]}""", 200, MachineAvailability.Unsupported)]
    [InlineData("""{"data":[{"id":"alpha","aliases":[3]}]}""", 200, MachineAvailability.Unsupported)]
    [InlineData("""{"data":[{"id":"\ud800"}]}""", 200, MachineAvailability.Unsupported)]
    public async Task A_router_with_unreliable_inventory_exposes_no_models(string catalog, int status, MachineAvailability availability)
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", catalog, status));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        observation.Mode.Should().Be(MachineMode.Router);
        observation.Availability.Should().Be(availability);
        observation.Models.Should().BeEmpty();
        wire.Verify();
    }

    [Fact]
    public async Task Router_uses_child_properties_when_slot_measurement_is_disabled()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/slots?model=alpha&autoload=0", "", 501),
            Get("/props?model=alpha&autoload=0", FixedProps));

        var observation = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        var model = observation.Models.Should().ContainSingle().Subject;
        model.TotalSlots.Should().Be(2);
        model.BusySlots.Should().BeNull();
        model.ContextTokens.Should().Be(1024);
        wire.Verify();
    }

    [Fact]
    public async Task Accepted_load_is_not_readiness_until_the_router_reports_loaded()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("unloaded")),
            Post("/models/load", """{"success":true}""", "alpha"),
            Get("/props", RouterProps), Get("/models", Catalog("loading")),
            Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/slots?model=alpha&autoload=0", IdleSlots));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "a", Cancellation);
        var loading = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        var loaded = await wire.Client.ObserveAsync(BaseUrl, Cancellation);

        result.Should().Be(MachineOperationResult.Accepted);
        loading.Models[0].Residency.Should().Be(MachineResidency.Loading);
        loaded.Models[0].Residency.Should().Be(MachineResidency.Loaded);
        wire.Verify();
    }

    [Theory]
    [InlineData(null, "[\"llama-server\",\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\n", null)]
    [InlineData("[alpha]\noffline = 0\n", "[\"llama-server\",\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\n", "[\"llama-server\"]")]
    [InlineData("[beta]\noffline = 1\n", "[\"llama-server\",\"--offline\"]")]
    [InlineData("[alpha]\nprompt = text\roffline = 1\rlog-colors = off\n", "[\"llama-server\",\"--prompt\",\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\ndocker-repo =  \n", "[\"llama-server\",\"--offline\",\"--docker-repo\",\" \"]")]
    [InlineData("[alpha]\nprompt = text\\\noffline = 1\n", "[\"llama-server\",\"--prompt\",\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\n", "[\"llama-server\",42,\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\ndocker-repo = image\n", "[\"llama-server\",\"--offline\",\"--docker-repo\",\"image\"]")]
    [InlineData("[alpha]\noffline = 1\ndocker-repo = image\n", "[\"llama-server\",\"--offline\"]")]
    [InlineData("[alpha]\noffline = 1\nmodel = /models/path\\\ndocker-repo = image\n", "[\"llama-server\",\"--offline\",\"--model\",\"/models/path\\\\\",\"--docker-repo\",\"image\"]")]
    [InlineData("[alpha]\noffline = 1\noffline = 0\n", "[\"llama-server\",\"--offline\"]")]
    public async Task Default_policy_denies_cold_start_without_verified_offline_settings(string? preset, string? args)
    {
        var catalog = DownloadPolicyCatalog("unloaded", preset, args);
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", catalog),
            Get("/props", RouterProps), Get("/models", catalog));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        var result = await wire.Client.LoadModelAsync(BaseUrl, "a", Cancellation);

        observed.Models[0].ColdStartAllowed.Should().BeFalse();
        result.Should().Be(MachineOperationResult.DownloadPolicyDenied);
        wire.Verify();
    }

    [Theory]
    [InlineData(false, "unloaded", MachineResidency.Registered)]
    [InlineData(true, "unloaded", MachineResidency.Registered)]
    [InlineData(false, "downloading", MachineResidency.Downloading)]
    [InlineData(true, "downloading", MachineResidency.Downloading)]
    public async Task Opt_in_permits_started_loads_and_leaves_existing_downloads_read_only(
        bool enabled, string status, MachineResidency residency)
    {
        var catalog = DownloadPolicyCatalog(status, null, null);
        var steps = new List<Step>
        {
            Get("/props", RouterProps), Get("/models", catalog),
            Get("/props", RouterProps), Get("/models", catalog)
        };
        var allowed = enabled && residency == MachineResidency.Registered;
        if (allowed)
        {
            steps.Add(Post("/models/load", """{"success":true}""", "alpha"));
        }
        using var wire = new Wire(new TestClock(), new ModelDownloadOptions(enabled), steps.ToArray());

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        var result = await wire.Client.LoadModelAsync(BaseUrl, "a", Cancellation);

        observed.Models[0].Residency.Should().Be(residency);
        observed.Models[0].ColdStartAllowed.Should().Be(allowed);
        var expected = residency == MachineResidency.Downloading ? MachineOperationResult.Rejected :
            enabled ? MachineOperationResult.Accepted : MachineOperationResult.DownloadPolicyDenied;
        result.Should().Be(expected);
        wire.Verify();
    }

    [Fact]
    public async Task Machine_replies_that_exceed_the_HTTP_buffer_are_reported_unavailable()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(RouterProps, Encoding.UTF8, "application/json")
        }))) { MaxResponseContentBufferSize = 10 };
        var client = new LlamaCppMachineClient(http);

        var observed = await client.ObserveAsync(BaseUrl, Cancellation);

        observed.Availability.Should().Be(MachineAvailability.Unavailable);
    }

    [Theory]
    [InlineData("loaded")]
    [InlineData("loading")]
    [InlineData("sleeping")]
    [InlineData("unknown")]
    public async Task Load_does_not_allow_llama_to_evict_models_when_its_instance_budget_is_full(string resident)
    {
        var catalog = $$$"""{"data":[{"id":"alpha","status":{"value":"unloaded","args":["llama-server","--offline"],"preset":"[alpha]\noffline = 1\n\n"}},{"id":"beta","status":{"value":"{{{resident}}}"}}]}""";
        using var wire = new Wire(Get("/props", """{"role":"router","max_instances":1}"""), Get("/models", catalog));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Theory]
    [InlineData("incomplete", MachineResidency.Incomplete)]
    [InlineData("downloaded", MachineResidency.Downloaded)]
    public async Task An_inactive_download_does_not_occupy_a_router_instance(string status, MachineResidency residency)
    {
        var catalog = $$$"""
            {"data":[{"id":"download","status":{"value":"{{{status}}}"}},{"id":"alpha","status":{"value":"unloaded","args":["llama-server","--offline"],"preset":"[alpha]\noffline = 1\n\n"}}]}
            """;
        const string props = """{"role":"router","max_instances":1}""";
        using var wire = new Wire(Get("/props", props), Get("/models", catalog),
            Get("/props", props), Get("/models", catalog), Post("/models/load", """{"success":true}""", "alpha"));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        var loaded = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);

        observed.Models[0].Residency.Should().Be(residency);
        loaded.Should().Be(MachineOperationResult.Accepted);
        wire.Verify();
    }

    [Theory]
    [InlineData("""{"role":"router"}""", """{"data":[{"id":"alpha","status":{"value":"unloaded","args":["llama-server","--offline"],"preset":"[alpha]\noffline = 1\n\n"}}]}""")]
    [InlineData(RouterProps, """{"data":[{"id":"alpha","status":{"value":"unloaded","args":["llama-server","--offline"],"preset":"[alpha]\noffline = 1\n\n"},"memory":{"status":"unmeasured"}}]}""")]
    public async Task Load_rejects_an_unknown_limit_or_a_router_with_automatic_memory_eviction(string props, string models)
    {
        using var wire = new Wire(Get("/props", props), Get("/models", models));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Theory]
    [InlineData(200, """{"success":true}""", MachineOperationResult.Accepted)]
    [InlineData(200, """{"success":false}""", MachineOperationResult.Rejected)]
    [InlineData(200, """{}""", MachineOperationResult.Rejected)]
    [InlineData(404, """{}""", MachineOperationResult.Rejected)]
    [InlineData(405, """{}""", MachineOperationResult.Unsupported)]
    [InlineData(501, """{}""", MachineOperationResult.Unsupported)]
    [InlineData(503, """{}""", MachineOperationResult.Unavailable)]
    public async Task Control_reports_the_server_acknowledgment_without_predicting_final_state(
        int status, string reply, MachineOperationResult expected)
    {
        using var wire = new Wire(Get("/props", """{"role":"router","max_instances":0}"""),
            Get("/models", Catalog("unloaded")), Post("/models/load", reply, "alpha", status));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(expected);
        wire.Verify();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Management_is_unsupported_on_a_fixed_server(bool load)
    {
        using var wire = new Wire(Get("/props", FixedProps));

        var result = await (load
            ? wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation)
            : wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation));

        result.Should().Be(MachineOperationResult.Unsupported);
        wire.Verify();
    }

    [Fact]
    public async Task Load_reports_unavailability_when_the_router_cannot_be_observed()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", "", 503));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Unavailable);
        wire.Verify();
    }

    [Fact]
    public async Task Load_rejects_an_unregistered_model_without_posting_a_control_request()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("unloaded")));

        var result = await wire.Client.LoadModelAsync(BaseUrl, "never-registered", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Theory]
    [InlineData(BusySlots, 200)]
    [InlineData("[]", 200)]
    [InlineData("""[{"id":0}]""", 200)]
    [InlineData("""[{"id":2,"is_processing":false}]""", 200)]
    [InlineData("{}", 501)]
    public async Task Unload_rejects_busy_or_unknown_slots(string slots, int status)
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/props?model=alpha&autoload=0", ChildProps),
            Get("/slots?model=alpha&autoload=0", slots, status));

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "a", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Theory]
    [InlineData("unloaded", MachineOperationResult.Accepted)]
    [InlineData("loading", MachineOperationResult.Rejected)]
    [InlineData("downloading", MachineOperationResult.Rejected)]
    public async Task Unload_of_a_cold_or_transitional_model_never_posts_a_control_request(
        string status, MachineOperationResult expected)
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog(status)));

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(expected);
        wire.Verify();
    }

    [Fact]
    public async Task Unload_rejects_an_idle_reply_that_omits_a_configured_slot()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/props?model=alpha&autoload=0", FixedProps),
            Get("/slots?model=alpha&autoload=0", IdleSlots));

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Theory]
    [InlineData("""{"is_sleeping":true,"total_slots":1}""")]
    [InlineData("""{"is_sleeping":false,"total_slots":0}""")]
    [InlineData("""{"is_sleeping":false,"total_slots":1,"endpoint_slots":false}""")]
    [InlineData("""{}""")]
    public async Task Unload_skips_slot_queries_when_the_child_provides_no_safe_total(string props)
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/props?model=alpha&autoload=0", props));

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Fact]
    public async Task Unload_rechecks_the_current_slot_measurement_and_accepts_only_known_idle()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/slots?model=alpha&autoload=0", BusySlots),
            Get("/props", RouterProps), Get("/models", Catalog("loaded")),
            Get("/props?model=alpha&autoload=0", ChildProps),
            Get("/slots?model=alpha&autoload=0", IdleSlots),
            Post("/models/unload", """{"success":true}""", "alpha"));

        (await wire.Client.ObserveAsync(BaseUrl, Cancellation)).Models[0].BusySlots.Should().Be(1);

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Accepted);
        wire.Verify();
    }

    [Fact]
    public async Task Sleeping_router_model_can_accept_a_chat_wake_and_be_unloaded_without_waking_slots()
    {
        const string sleeping = """{"is_sleeping":true,"total_slots":2,"default_generation_settings":{"n_ctx":1024}}""";
        using var wire = new Wire(
            Get("/props", RouterProps), Get("/models", Catalog("sleeping")),
            Get("/props?model=alpha&autoload=0", sleeping),
            Get("/props", RouterProps), Get("/models", Catalog("sleeping")),
            Get("/props", RouterProps), Get("/models", Catalog("sleeping")),
            Get("/props?model=alpha&autoload=0", sleeping),
            Post("/models/unload", """{"success":true}""", "alpha"));

        var observed = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        var ensured = await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation);
        var unloaded = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        observed.Models[0].Residency.Should().Be(MachineResidency.Sleeping);
        observed.Models[0].TotalSlots.Should().Be(2);
        observed.Models[0].ContextTokens.Should().Be(1024);
        observed.Models[0].BusySlots.Should().BeNull();
        ensured.Should().Be(MachineOperationResult.Accepted);
        unloaded.Should().Be(MachineOperationResult.Accepted);
        wire.Verify();
    }

    [Fact]
    public async Task Unload_refuses_a_sleeping_model_whose_child_no_longer_reports_sleep()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("sleeping")),
            Get("/props?model=alpha&autoload=0", ChildProps));

        var result = await wire.Client.UnloadModelAsync(BaseUrl, "alpha", Cancellation);

        result.Should().Be(MachineOperationResult.Rejected);
        wire.Verify();
    }

    [Fact]
    public async Task Transport_failure_marks_the_observation_unavailable()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new HttpRequestException("offline")));
        var client = new LlamaCppMachineClient(http, new TestClock());

        var result = await client.ObserveAsync(BaseUrl, Cancellation);

        result.Availability.Should().Be(MachineAvailability.Unavailable);
        result.Models.Should().BeEmpty();
    }

    [Fact]
    public async Task Http_timeout_marks_the_observation_unavailable()
    {
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected timeout");
        })) { Timeout = TimeSpan.FromMilliseconds(50) };
        var client = new LlamaCppMachineClient(http, new TestClock());

        var result = await client.ObserveAsync(BaseUrl, Cancellation);

        result.Availability.Should().Be(MachineAvailability.Unavailable);
    }

    [Fact]
    public async Task Caller_cancellation_stops_the_probe()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            await caller.CancelAsync();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Expected cancellation");
        }));
        var client = new LlamaCppMachineClient(http, new TestClock());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ObserveAsync(BaseUrl, caller.Token));
    }

    [Theory]
    [InlineData("chat", "--offline", true)]
    [InlineData("chat", "--hf-repo", false)]
    [InlineData("chat", "--model-draft", false)]
    [InlineData("chat", "--mmproj", false)]
    [InlineData("chat", "--model-url=https://example.test", false)]
    [InlineData("projector", "--offline", false)]
    [InlineData("draft", "--offline", false)]
    [InlineData("remote", "--offline", false)]
    public async Task Discovery_requires_offline_local_chat_worker_and_complete_inventory(string kind, string option, bool eligible)
    {
        var data = JsonSerializer.Serialize(new
        {
            tokueue = new { complete = true, revision_guard = true, count = 1, sampled_at = new TestClock().GetUtcNow(), available_mib = 80 },
            data = new[] { new {
                id = "alpha", status = new { value = "unloaded", preset = "[alpha]\noffline = 1\n", args = new[]{"--offline",option} },
                tokueue = new { kind, local = true, complete = true, revision = new string('a', 64),
                    context = 8192, estimated_mib = 40, quantization = "q4_k_m" }
            }}
        });
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", data),
            Get("/props", RouterProps), Get("/models", data.Replace("\"count\":1", "\"count\":2")));
        var scan = await wire.Client.ObserveAsync(BaseUrl, Cancellation);
        Assert.True(scan.CompleteInventory);
        Assert.Equal(80, scan.Memory?.AvailableMiB);
        Assert.Equal(eligible, Assert.Single(scan.Models).Profile != null);
        Assert.False((await wire.Client.ObserveAsync(BaseUrl, Cancellation)).CompleteInventory);
        wire.Verify();
    }

    [Fact]
    public async Task Revision_conflict_does_not_report_a_load_or_an_uncertain_transport_failure()
    {
        var data = JsonSerializer.Serialize(new
        {
            tokueue = new { complete = true, count = 1, revision_guard = true },
            data = new[]{new {
                id = "alpha", status = new { value = "unloaded", preset = "[alpha]\noffline = 1\n", args = new[]{"--offline"} },
                tokueue = new { kind = "chat", local = true, complete = true, revision = new string('a',64),
                    context = 8192, estimated_mib = 40, quantization = "q4_k_m" }
            }}
        });
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", data), Post("/models/load", "{}", "alpha", 412));
        Assert.Equal(MachineOperationResult.PreconditionFailed, await wire.Client.LoadModelAsync(BaseUrl, "alpha", Cancellation));
        wire.Verify();
    }

    [Fact]
    public async Task Guard_rechecks_the_existing_control_read_before_any_management_post()
    {
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", Catalog("unloaded")),
            Get("/props", RouterProps), Get("/models", Catalog("loaded")));
        var client = Assert.IsAssignableFrom<IGuardedMachineClient>(wire.Client);
        Assert.Equal(MachineOperationResult.PreconditionFailed,
            await client.LoadModelAsync(BaseUrl, "alpha", _ => false, Cancellation));
        Assert.Equal(MachineOperationResult.PreconditionFailed,
            await client.UnloadModelAsync(BaseUrl, "alpha", _ => false, Cancellation));
        wire.Verify();
    }

    [Theory]
    [InlineData("local", "false", "not_local_complete")]
    [InlineData("complete", "false", "not_local_complete")]
    [InlineData("context", "0", "invalid_metadata")]
    [InlineData("quantization", "\"/path/private\"", "invalid_metadata")]
    [InlineData("revision", "\"bad\"", "invalid_metadata")]
    [InlineData("estimated_mib", "-1", "invalid_memory")]
    [InlineData("measured_mib", "2147483648", "invalid_memory")]
    [InlineData("args", "null", "missing_metadata")]
    [InlineData("preset", "null", "missing_metadata")]
    public async Task Invalid_profile_fields_produce_only_bounded_reasons(string field, string json, string expected)
    {
        var fields = new Dictionary<string, object> { ["local"] = true, ["complete"] = true, ["kind"] = "chat",
            ["context"] = 1024, ["quantization"] = "q4_0", ["revision"] = new string('a',64), ["estimated_mib"] = 1 };
        var status = new Dictionary<string, object> { ["value"] = "unloaded", ["args"] = new[]{"--offline"},
            ["preset"] = "[alpha]\noffline = 1\n" };
        (status.ContainsKey(field) ? status : fields)[field] = JsonSerializer.Deserialize<JsonElement>(json);
        var body = JsonSerializer.Serialize(new { data = new[]{new { id = "alpha", status, tokueue = fields }} });
        using var wire = new Wire(Get("/props", RouterProps), Get("/models", body));
        var model = Assert.Single((await wire.Client.ObserveAsync(BaseUrl, Cancellation)).Models);
        Assert.Null(model.Profile);
        Assert.Equal(expected, model.Exclusion);
        wire.Verify();
    }

    private static string Catalog(string residency) =>
        DownloadPolicyCatalog(residency, "[alpha]\noffline = 1\n\n", """["llama-server","--offline"]""");

    private static string DownloadPolicyCatalog(string residency, string? preset, string? args) =>
        $$$"""{"data":[{"id":"alpha","aliases":["a"],"status":{"value":"{{{residency}}}","preset":{{{JsonSerializer.Serialize(preset)}}},"args":{{{args ?? "null"}}}}}]}""";

    private static Step Get(string path, string body, int status = 200) =>
        new(HttpMethod.Get, path, body, status, null);

    private static Step Post(string path, string body, string model, int status = 200) =>
        new(HttpMethod.Post, path, body, status, model);

    private sealed record Step(HttpMethod Method, string Path, string Body, int Status, string? Model);

    private sealed class Wire : IDisposable
    {
        private readonly HttpClient http;
        private readonly Queue<Step> requests;

        public Wire(params Step[] steps) : this(new TestClock(), steps)
        {
        }

        public Wire(TestClock clock, params Step[] steps) : this(clock, null, steps)
        {
        }

        public Wire(TestClock clock, ModelDownloadOptions? downloads, params Step[] steps)
        {
            requests = new Queue<Step>(steps);
            http = new HttpClient(new Handler(SendAsync));
            Client = new LlamaCppMachineClient(http, clock, downloads);
        }

        public IInferenceMachineClient Client { get; }

        public void Verify() => requests.Should().BeEmpty();

        public void Dispose() => http.Dispose();

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests.TryDequeue(out var next).Should().BeTrue($"unexpected {request.Method} {request.RequestUri}");
            request.Method.Should().Be(next!.Method);
            request.RequestUri!.PathAndQuery.Should().Be($"/proxy{next.Path}");
            request.Headers.Authorization.Should().BeNull();
            if (next.Model is not null)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                body.RootElement.GetProperty("model").GetString().Should().Be(next.Model);
            }

            return new HttpResponseMessage((HttpStatusCode)next.Status)
            {
                Content = new StringContent(next.Body, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance() => now = now.AddSeconds(1);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
