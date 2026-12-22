using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tokueue.Api;
using Tokueue.Api.Status;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.LlamaCppInference;
using Tokueue.Scheduler;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres");
var bootstrapVerifier = BootstrapCredential.ReadVerifier(builder.Configuration);
var instanceId = Guid.NewGuid();
RoutingConfiguration? activeRouting = null;
CallbackDestinationPolicy? activeCallbacks = null;
CallbackDeliveryOptions? activeDelivery = null;
RetentionOptions? activeRetention = null;
StatusSettings? activeStatus = null;
builder.Services.AddSingleton(_ => activeRouting ?? throw new InvalidOperationException("Routing startup has not completed."));
builder.Services.AddSingleton(_ => activeCallbacks ?? throw new InvalidOperationException("Callback startup has not completed."));
builder.Services.AddSingleton(_ => activeDelivery ?? throw new InvalidOperationException("Callback startup has not completed."));
builder.Services.AddSingleton(_ => activeRetention ?? throw new InvalidOperationException("Retention startup has not completed."));
builder.Services.AddSingleton<CallbackTransport>();
builder.Services.AddSingleton<ICallbackDeliveryStore, CallbackStore>();
builder.Services.AddSingleton(services =>
    new ModelDownloadOptions(services.GetRequiredService<RoutingConfiguration>().AllowModelDownloads));
// Admission logs storage failures without exception details, which may contain the stored payload.
builder.Services.AddDbContextFactory<TokueueDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(warnings => warnings.Ignore(
        RelationalEventId.CommandError, CoreEventId.QueryIterationFailed, CoreEventId.SaveChangesFailed)));
builder.Services.AddSingleton(services => new SynchronousAbandonment(
    services.GetRequiredService<IDbContextFactory<TokueueDbContext>>(),
    instanceId,
    services.GetRequiredService<ILogger<SynchronousAbandonment>>()));
builder.Services.AddHostedService(services => services.GetRequiredService<SynchronousAbandonment>());
builder.Services.AddSingleton(new SynchronousScheduler(instanceId));
builder.Services.AddSingleton<DispatchObservations>();
builder.Services.AddSingleton<DispatchCapacity>();
builder.Services.AddSingleton(services => new DispatchStatus(services.GetRequiredService<StatusSettings>().RequestHistorySize));
builder.Services.AddSingleton(_ => activeStatus ?? throw new InvalidOperationException("Status startup has not completed."));
DashboardAuth.Register(builder);
builder.Services.AddSingleton<KeySecrets>();
builder.Services.AddScoped<PublicStatus>();
builder.Services.AddSingleton<FleetMeasurements>();
builder.Services.AddHostedService(services => services.GetRequiredService<FleetMeasurements>());
builder.Services.AddSingleton<Action<StatusSlots>>(services => services.GetRequiredService<FleetMeasurements>().ObserveSlots);
builder.Services.AddSingleton<DispatchContext>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddTransient<InferenceRequestTelemetry>();
builder.Services.AddTransient<BackendAuthentication>();
builder.Services.AddHttpClient<IInferenceClient, LlamaCppClient>(client => client.MaxResponseContentBufferSize = 32 * 1024 * 1024)
    .AddHttpMessageHandler<BackendAuthentication>()
    .RemoveAllLoggers()
    .AddHttpMessageHandler<InferenceRequestTelemetry>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
// Limit each buffered catalog, properties, slot, or control reply before JSON parsing.
builder.Services.AddHttpClient<IInferenceMachineClient, LlamaCppMachineClient>(
    client => client.MaxResponseContentBufferSize = 32 * 1024 * 1024)
    .AddHttpMessageHandler<BackendAuthentication>()
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton(services =>
{
    var configuration = services.GetRequiredService<RoutingConfiguration>();
    var observations = services.GetRequiredService<DispatchObservations>();
    var policies = configuration.Nodes.Select(node => new ResidencyNodePolicy(
        node.Value.BaseUrl, node.Value.MemoryBudgetMiB,
        configuration.Models.Values.Where(model => model.Nodes.Contains(node.Key, StringComparer.OrdinalIgnoreCase))
            .GroupBy(model => model.BackendModel, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(model => model.EstimatedMemoryMiB), StringComparer.Ordinal))
        {
            MemoryMaxAge = node.Value.DiscoverModels ? configuration.Observation.MemoryMaxAge : null,
            Published = model => observations.Current.Routes is RoutingConfiguration current && current.Models.Values.Any(route =>
                route.Revision != null && route.Revision == model.Profile?.Revision && route.BackendModel == model.Id &&
                route.Nodes.Contains(node.Key, StringComparer.OrdinalIgnoreCase))
        }).ToArray();
    return new ModelResidency(services.GetRequiredService<IInferenceMachineClient>(), policies, configuration.Residency,
        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<ModelResidency>>(),
        services.GetRequiredService<DispatchCapacity>(), services.GetRequiredService<FleetMeasurements>().ObserveLoad);
});
builder.Services.AddSingleton<IdleModelReconciliation>();
builder.Services.AddHostedService<FleetObserver>();
builder.Services.AddSingleton<IAsynchronousRouting, AsynchronousRouting>();
builder.Services.AddHttpClient<CallValidator>(client =>
    client.Timeout = TimeSpan.FromMilliseconds(builder.Configuration.GetValue<int>("ApiKeys:ValidatorTimeoutMs")))
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        RequestHeaderEncodingSelector = (name, _) => name == "X-Tokueue-Model" ? System.Text.Encoding.UTF8 : null
    });
builder.Services.AddHostedService<FleetDispatch>();
builder.Services.AddSingleton<Func<DueCallback, CancellationToken, Task<CallbackSendResult>>>(services =>
{
    var transport = services.GetRequiredService<CallbackTransport>();
    return (callback, cancellationToken) => transport.SendAsync(
        callback.Destination, callback.SubmissionId, callback.Id, callback.Body, cancellationToken,
        callback.RejectionBody, callback.RejectionContentType, callback.RejectionStatus);
});
builder.Services.AddHostedService<CallbackDeliveryWorker>();
builder.Services.AddSingleton<RetentionStore>();
builder.Services.AddSingleton<PurgeRetentionBatch>(services => services.GetRequiredService<RetentionStore>().PurgeBatchAsync);
builder.Services.AddHostedService<RetentionWorker>();

var app = builder.Build();
(activeRouting, activeCallbacks, activeDelivery, activeRetention, activeStatus) = await DatabaseStartup.InitializeAsync(
    app.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>(),
    builder.Configuration.GetSection("Routing"), builder.Configuration.GetSection("Callbacks"),
    builder.Configuration.GetSection("Retention"), builder.Configuration.GetSection("Status"), bootstrapVerifier, instanceId, app.Logger, app.Lifetime.ApplicationStopping);
app.Services.GetRequiredService<DispatchObservations>().Publish(
    new FleetCatalog(activeRouting, app.Services.GetRequiredService<TimeProvider>().GetUtcNow()).Current);

var clock = app.Services.GetRequiredService<TimeProvider>();
var httpLogger = app.Services.GetRequiredService<ILogger<HttpTelemetry>>();
app.Use((context, next) => HttpTelemetry.TrackAsync(context, next, instanceId, clock, httpLogger));

app.MapPost("/v1/chat/completions", AdmissionEndpoint.HandleAsync);
app.MapGet("/v1/models", ModelsEndpoint.ListAsync);
app.MapDashboard();

using var telemetry = PilotTelemetry.Start(
    app.Services.GetRequiredService<DispatchObservations>(), app.Services.GetRequiredService<DispatchStatus>(),
    app.Configuration["Telemetry:Endpoint"]);
await app.RunAsync();

public partial class Program;
