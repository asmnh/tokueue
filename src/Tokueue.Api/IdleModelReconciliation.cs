using Microsoft.EntityFrameworkCore;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public sealed class IdleModelReconciliation(
    ModelResidency residency, IDbContextFactory<TokueueDbContext> factory, TimeProvider clock)
{
    public Task CheckAsync(Uri address, MachineObservation observation, IReadOnlyList<DispatchTarget> targets,
        CancellationToken stoppingToken) =>
        residency.ReconcileIdleAsync(address, observation, token => ReadUsageAsync(targets, token), stoppingToken);

    private async Task<ModelUsage[]> ReadUsageAsync(IReadOnlyList<DispatchTarget> targets, CancellationToken token)
    {
        var byLabel = targets.ToDictionary(target =>
            (Rig: StatusLabel.Routing(target.NodeId, "rig"), Model: StatusLabel.Routing(target.ModelId, "model")));
        var rigs = byLabel.Keys.Select(key => key.Rig).Distinct().ToArray();
        var now = clock.GetUtcNow();
        var start = now - TimeSpan.FromDays(1);
        await using var database = await factory.CreateDbContextAsync(token);
        var usage = await database.StatusExecutions
            .Where(item => item.AssignedAt >= start && item.AssignedAt <= now &&
                item.DispatchedAt != null && rigs.Contains(item.Rig))
            .GroupBy(item => new { item.Rig, item.Model })
            .Select(group => new
            {
                group.Key.Rig, group.Key.Model, Executions = group.LongCount(),
                LastDispatchedAt = group.Max(item => item.DispatchedAt!.Value)
            }).ToArrayAsync(token);

        return usage.Where(row => byLabel.ContainsKey((row.Rig, row.Model)))
            .Select(row => new ModelUsage(byLabel[(row.Rig, row.Model)], row.Executions, row.LastDispatchedAt)).ToArray();
    }
}
