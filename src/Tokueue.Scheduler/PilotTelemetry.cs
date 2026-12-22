using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

// Only fixed instruments and explicit scalar values leave the process.
public sealed class PilotTelemetry : IDisposable
{
    private const string Name = "tokueue";
    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly ConcurrentDictionary<Guid, ActivityContext> Parents = new();
    private static readonly Histogram<double> Caller = Meter.CreateHistogram<double>("tokueue_request_seconds");
    private static readonly Histogram<double> Queue = Meter.CreateHistogram<double>("tokueue_queue_seconds");
    private static readonly Histogram<double> Preparation = Meter.CreateHistogram<double>("tokueue_preparation_seconds");
    private static readonly Histogram<double> Execution = Meter.CreateHistogram<double>("tokueue_inference_seconds");
    private static readonly Histogram<double> First = Meter.CreateHistogram<double>("tokueue_first_token_seconds");
    private static readonly Histogram<double> Decode = Meter.CreateHistogram<double>("tokueue_decode_tokens_per_second");
    private static readonly Counter<long> Output = Meter.CreateCounter<long>("tokueue_output_tokens");
    private static readonly Counter<long> Errors = Meter.CreateCounter<long>("tokueue_backend_errors");
    private static readonly Counter<long> Cancellations = Meter.CreateCounter<long>("tokueue_inference_cancellations");

    private readonly TracerProvider traces;
    private readonly MeterProvider metrics;

    private PilotTelemetry(Uri endpoint, DispatchObservations observations, DispatchStatus status)
    {
        // The fixed model has exactly one route. Do not equate occupied slots with an offline backend.
        DispatchObservation? Latest() => observations.Snapshot.Values.FirstOrDefault();
        Meter.CreateObservableGauge("tokueue_heartbeat_timestamp_seconds", () => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Meter.CreateObservableGauge("tokueue_backend_available", () =>
            Latest() is { MachineReady: true } item && item.ValidUntil > DateTimeOffset.UtcNow ? 1 : 0);
        Meter.CreateObservableGauge("tokueue_scheduler_ready", () =>
            status.Latest is { } scan && DateTimeOffset.UtcNow - scan.ObservedAt <= TimeSpan.FromSeconds(4) ? 1 : 0);
        Meter.CreateObservableGauge("tokueue_model_resident", () => State(observation => observation.IsResident));
        Meter.CreateObservableGauge("tokueue_model_loading", () => State(observation => observation.IsLoading));
        Meter.CreateObservableGauge("tokueue_inflight", () => Parents.Count);
        Meter.CreateObservableGauge("tokueue_running", () => status.Active.Count(a => a.DispatchedAt.HasValue));
        IEnumerable<Measurement<int>> State(Func<DispatchObservation, bool?> select)
        {
            if (Latest() is { } item && item.ValidUntil > DateTimeOffset.UtcNow &&
                item.MachineReady && select(item) is bool value)
                yield return new Measurement<int>(value ? 1 : 0);
        }

        var resource = ResourceBuilder.CreateEmpty().AddService(Name).AddEnvironmentVariableDetector();
        void Configure(OtlpExporterOptions options, string signal)
        {
            options.Endpoint = new Uri(endpoint, signal);
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.TimeoutMilliseconds = 3000;
            options.HttpClientFactory = () => new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false
            });
        }
        traces = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource).AddSource(Name)
            .AddOtlpExporter(options => Configure(options, "v1/traces")).Build();
        metrics = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource).AddMeter(Name)
            .AddView("tokueue_*seconds", new ExplicitBucketHistogramConfiguration
            {
                Boundaries = [0.01, 0.1, 0.5, 1, 2, 5, 10, 20, 40, 90, 180]
            })
            .AddOtlpExporter((options, reader) =>
            {
                Configure(options, "v1/metrics");
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 10000;
            }).Build();
    }

    public static PilotTelemetry? Start(DispatchObservations observations, DispatchStatus status, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return new PilotTelemetry(BaseEndpoint(value), observations, status);
    }

    internal static Uri BaseEndpoint(string value)
    {
        var endpoint = new Uri(value, UriKind.Absolute);
        if (endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo != "" ||
            endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidOperationException("Telemetry requires an HTTP(S) base URL without credentials, query or fragment.");
        return new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static RequestScope? Request(Guid id)
    {
        if (!Source.HasListeners()) return null;
        // Never inherit caller-controlled trace IDs, sampling flags or trace state.
        var prior = Activity.Current;
        Activity.Current = null;
        var root = Source.StartActivity("tokueue.chat", ActivityKind.Server);
        if (root is null)
        {
            Activity.Current = prior;
            return null;
        }
        Parents[id] = root.Context;
        return new RequestScope(id, root, prior);
    }

    public sealed class RequestScope(Guid id, Activity root, Activity? prior) : IDisposable
    {
        public string TraceId => root.TraceId.ToHexString();
        public void Finish(int? code, bool disconnected)
        {
            if (code.HasValue) root.SetTag("http.response.status_code", code.Value);
            if (disconnected) root.SetTag("tokueue.disconnected", true);
            if (code >= 500) root.SetStatus(ActivityStatusCode.Error);
        }
        public void Dispose()
        {
            Parents.TryRemove(id, out _);
            root.Dispose();
            Activity.Current = prior;
            Caller.Record(root.Duration.TotalSeconds);
        }
    }

    public static Activity? Admit() => Source.StartActivity("admission");

    // Selection runs in a separate scheduler loop. Use the actual timestamps and the
    // server-generated request key, never execution-context flow from another waiter.
    public static void Dispatch(Guid id, DateTimeOffset accepted, DateTimeOffset selected,
        DateTimeOffset preparing, TimeSpan preparation)
    {
        if (!Parents.TryGetValue(id, out var parent)) return;
        Interval("queue", accepted, selected - accepted, Queue);
        Interval("preparation", preparing, preparation, Preparation);
        void Interval(string name, DateTimeOffset start, TimeSpan duration, Histogram<double> histogram)
        {
            if (duration < TimeSpan.Zero) return;
            histogram.Record(duration.TotalSeconds);
            using var span = Source.StartActivity(name, ActivityKind.Internal, parent, startTime: start);
            span?.SetEndTime((start + duration).UtcDateTime);
        }
    }

    public static Activity? Inference(Guid id) => Parents.TryGetValue(id, out var parent)
        ? Source.StartActivity("llama.cpp.chat", ActivityKind.Client, parent) : null;

    public static void Complete(Activity? span, InferenceResponse response, double seconds, double? first)
    {
        Execution.Record(seconds);
        if (first.HasValue) First.Record(first.Value);
        span?.SetTag("http.response.status_code", response.StatusCode);
        if (!response.IsSuccess)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            Errors.Add(1);
            return;
        }
        if (response.Usage?.CompletionTokens is long count && count >= 0) Output.Add(count);
        if (response.DecodeTokensPerSecond is double rate && rate > 0 && double.IsFinite(rate)) Decode.Record(rate);
    }

    public static void Cancel(Activity? span)
    {
        span?.SetTag("tokueue.cancelled", true);
        Cancellations.Add(1);
    }

    public void Dispose()
    {
        metrics.Dispose();
        traces.Dispose();
    }
}
