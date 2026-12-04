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
builder.Services.AddSingleton(_ => activeRouting ?? throw new InvalidOperationException("Routing startup has not completed."));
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
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<IInferenceClient, LlamaCppClient>(client => client.MaxResponseContentBufferSize = 32 * 1024 * 1024)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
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
builder.Services.AddHostedService<SynchronousDispatch>();

var app = builder.Build();
var routing = await DatabaseStartup.InitializeAsync(
    app.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>(),
    builder.Configuration.GetSection("Routing"), bootstrapVerifier, instanceId, app.Logger, app.Lifetime.ApplicationStopping);
activeRouting = routing;
app.Services.GetRequiredService<DispatchObservations>().Publish(FleetObserver.InitialSnapshot(routing));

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

app.MapPost("/v1/chat/completions",
    (HttpContext context, IDbContextFactory<TokueueDbContext> database, ILogger<AdmissionEndpoint> logger,
        SynchronousAbandonment abandonment, SynchronousScheduler scheduler, DispatchObservations observations, TimeProvider clock) =>
        AdmissionEndpoint.HandleAsync(context, database, logger, instanceId, routing, abandonment, scheduler, observations, clock,
            app.Lifetime.ApplicationStopping));

await app.RunAsync();

public partial class Program;
