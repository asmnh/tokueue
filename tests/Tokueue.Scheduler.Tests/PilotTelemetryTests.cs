using System.Diagnostics;
using System.Diagnostics.Metrics;
using Xunit;

namespace Tokueue.Scheduler.Tests;

[CollectionDefinition("Telemetry", DisableParallelization = true)]
public sealed class TelemetryCollection;

[Collection("Telemetry")]
public sealed class PilotTelemetryTests
{
    [Fact]
    public void Export_is_opt_in_and_requires_an_http_base_url()
    {
        var observations = new DispatchObservations(new(Guid.NewGuid()));
        var status = new DispatchStatus();
        Assert.Null(PilotTelemetry.Start(observations, status, null));
        Assert.Null(PilotTelemetry.Start(observations, status, ""));
        foreach (var url in new[] { "ftp://example.org", "https://user@example.org", "http://host/?x", "https://host/#x" })
            Assert.Throws<InvalidOperationException>(() => PilotTelemetry.Start(observations, status, url));
        Assert.Equal("https://collector.example/path/v1/traces",
            new Uri(PilotTelemetry.BaseEndpoint("https://collector.example/path"), "v1/traces").AbsoluteUri);
        Assert.Equal("http://collector:4318/v1/metrics",
            new Uri(PilotTelemetry.BaseEndpoint("http://collector:4318/"), "v1/metrics").AbsoluteUri);
        Assert.Throws<UriFormatException>(() => PilotTelemetry.Start(observations, status, "invalid"));
    }

    [Fact]
    public void Fleet_gauges_and_discovery_counters_have_no_user_controlled_dimensions()
    {
        var observations = new DispatchObservations(new(Guid.NewGuid()));
        var now = DateTimeOffset.UtcNow;
        var excluded = new InventoryEntry(null, "untrusted", "excluded", "unloaded", "unsafe_id", null, null, null, null, null, null);
        observations.Publish(new FleetSnapshot(new Dictionary<DispatchPair, DispatchObservation>(), null,
            [new("west", now, now.AddMinutes(1), true, 2, 1, now, "current", [excluded]),
             new("east", now, now.AddMinutes(1), true, 1, 0, now, "current", [])]));
        using var telemetry = PilotTelemetry.Start(observations, new(), "http://127.0.0.1:0");
        var values = new Dictionary<string, long>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "tokueue") listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<int>((i,v,t,_) => { Assert.True(t.IsEmpty); values[i.Name] = v; });
        meter.SetMeasurementEventCallback<long>((i,v,t,_) => { Assert.True(t.IsEmpty); values[i.Name] = v; });
        meter.Start();
        PilotTelemetry.Reconciled(true, true);
        PilotTelemetry.Reconciled(false, false);
        meter.RecordObservableInstruments();
        Assert.Equal(1, values["tokueue_backend_available"]);
        Assert.Equal(3, values["tokueue_model_resident"]);
        Assert.Equal(1, values["tokueue_model_loading"]);
        Assert.Equal(1, values["tokueue_discovery_excluded"]);
        Assert.Equal(1, values["tokueue_discovery_failures"]);
        Assert.Equal(1, values["tokueue_discovery_changes"]);
    }

    [Fact]
    public void Chat_ignores_external_context_and_releases_correlation_after_cancellation()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var prior = new Activity("external").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "tokueue",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using (var request = PilotTelemetry.Request(id))
        {
            Assert.NotNull(request);
            var root = Activity.Current!;
            Assert.NotEqual(prior.TraceId, root.TraceId);
            Assert.Equal(root.TraceId.ToHexString(), request.TraceId);
            using (var admission = PilotTelemetry.Admit()) Assert.Equal(root.SpanId, admission!.ParentSpanId);
            PilotTelemetry.Dispatch(id, now, now.AddSeconds(-1), now, TimeSpan.Zero);
            using var backend = PilotTelemetry.Inference(id);
            Assert.Equal(root.SpanId, backend!.ParentSpanId);
            PilotTelemetry.Cancel(backend);
            Assert.Equal(true, backend.GetTagItem("tokueue.cancelled"));
            request.Finish(null, true);
            Assert.Equal(true, root.GetTagItem("tokueue.disconnected"));
            request.Finish(503, false);
            Assert.Equal(ActivityStatusCode.Error, root.Status);
        }
        Assert.Same(prior, Activity.Current);
        Assert.Null(PilotTelemetry.Inference(id));
    }

    [Fact]
    public void Only_valid_completion_measurements_are_recorded()
    {
        var samples = new List<(string, double)>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "tokueue") listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((i, v, _, _) => samples.Add((i.Name, v)));
        meter.SetMeasurementEventCallback<double>((i, v, _, _) => samples.Add((i.Name, v)));
        meter.Start();
        var now = DateTimeOffset.UtcNow;
        PilotTelemetry.Dispatch(Guid.NewGuid(), now, now.AddSeconds(4), now, TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { 4d }, Values("queue_seconds"));
        Assert.Equal(new[] { 2d }, Values("preparation_seconds"));
        PilotTelemetry.Complete(null, new(200, "") { Usage = new(0, -1, 0), DecodeTokensPerSecond = double.PositiveInfinity }, 1, null);
        PilotTelemetry.Complete(null, new(200, "") { Usage = new(0, 3, 3), DecodeTokensPerSecond = 2 }, 2, 0.1);
        using var failure = new Activity("backend").Start();
        PilotTelemetry.Complete(failure, new(503, ""), 3, null);
        PilotTelemetry.Cancel(null);
        Assert.Equal(ActivityStatusCode.Error, failure.Status);
        Assert.Equal(503, failure.GetTagItem("http.response.status_code"));
        Assert.Equal(new[] { 1d, 2d, 3d }, Values("inference_seconds"));
        Assert.Equal(new[] { 0.1 }, Values("first_token_seconds"));
        Assert.Equal(new[] { 3d }, Values("output_tokens"));
        Assert.Equal(new[] { 2d }, Values("decode_tokens_per_second"));
        Assert.Equal(new[] { 1d }, Values("backend_errors"));
        Assert.Equal(new[] { 1d }, Values("inference_cancellations"));

        double[] Values(string name) => samples.Where(s => s.Item1 == "tokueue_" + name).Select(s => s.Item2).ToArray();
    }

    [Fact]
    public void Unsampled_requests_preserve_the_callers_activity()
    {
        using var prior = new Activity("external").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "tokueue",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None
        };
        ActivitySource.AddActivityListener(listener);
        Assert.Null(PilotTelemetry.Request(Guid.NewGuid()));
        Assert.Same(prior, Activity.Current);
    }
}
