using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tokueue.Api;
using Tokueue.Data.Postgres;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres");
var bootstrapVerifier = BootstrapCredential.ReadVerifier(builder.Configuration);
var instanceId = Guid.NewGuid();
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

var app = builder.Build();
var routing = await DatabaseStartup.InitializeAsync(
    app.Services.GetRequiredService<IDbContextFactory<TokueueDbContext>>(),
    builder.Configuration.GetSection("Routing"), bootstrapVerifier, instanceId, app.Logger, app.Lifetime.ApplicationStopping);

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
        SynchronousAbandonment abandonment) =>
        AdmissionEndpoint.HandleAsync(context, database, logger, instanceId, routing, abandonment, app.Lifetime.ApplicationStopping));

await app.RunAsync();

public partial class Program;
