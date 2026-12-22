using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed record DispatchContext(
    IDbContextFactory<TokueueDbContext> Database,
    ILogger<AdmissionEndpoint> Logger,
    CallbackDestinationPolicy Callbacks,
    SynchronousAbandonment Abandonment,
    SynchronousScheduler Scheduler,
    DispatchObservations Observations,
    TimeProvider Clock,
    IHostApplicationLifetime Lifetime)
{
    public Guid InstanceId => Scheduler.InstanceId;
}
