using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tokueue.Api;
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
builder.Services.AddSingleton(_ => activeRouting ?? throw new InvalidOperationException("Routing startup has not completed."));
builder.Services.AddSingleton(_ => activeCallbacks ?? throw new InvalidOperationException("Callback startup has not completed."));
builder.Services.AddSingleton<CallbackTransport>();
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
builder.Services.AddSingleton<DispatchContext>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<IInferenceClient, LlamaCppClient>(client => client.MaxResponseContentBufferSize = 32 * 1024 * 1024)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
// Limit each buffered catalog, properties, slot, or control reply before JSON parsing.
builder.Services.AddHttpClient<IInferenceMachineClient, LlamaCppMachineClient>(
    client => client.MaxResponseContentBufferSize = 32 * 1024 * 1024)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton(services =>
{
    var configuration = services.GetRequiredService<RoutingConfiguration>();
    var policies = configuration.Nodes.Select(node => new ResidencyNodePolicy(
        node.Value.BaseUrl, node.Value.MemoryBudgetMiB,
        configuration.Models.Values.Where(model => model.Nodes.Contains(node.Key, StringComparer.OrdinalIgnoreCase))
            .GroupBy(model => model.BackendModel, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(model => model.EstimatedMemoryMiB), StringComparer.Ordinal)))
        .ToArray();
    return new ModelResidency(services.GetRequiredService<IInferenceMachineClient>(), policies, configuration.Residency,
        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<ModelResidency>>(),
        services.GetRequiredService<DispatchCapacity>());
});
builder.Services.AddHostedService<FleetObserver>();
builder.Services.AddSingleton<IAsynchronousRouting, AsynchronousRouting>();
builder.Services.AddHostedService<FleetDispatch>();

var app = builder.Build();
(activeRouting, activeCallbacks) = await DatabaseStartup.InitializeAsync(
    app.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>(),
    builder.Configuration.GetSection("Routing"), builder.Configuration.GetSection("Callbacks"),
    bootstrapVerifier, instanceId, app.Logger, app.Lifetime.ApplicationStopping);
app.Services.GetRequiredService<DispatchObservations>().Publish(FleetObserver.InitialSnapshot(activeRouting));

app.Use((context, next) =>
{
    var requestId = Guid.NewGuid().ToString();
    context.TraceIdentifier = requestId;
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Request-Id"] = requestId;
        return Task.CompletedTask;
    });
    return next(context);
});

app.MapPost("/v1/chat/completions", AdmissionEndpoint.HandleAsync);

await app.RunAsync();

public partial class Program;
