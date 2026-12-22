using Tokueue.Scheduler;

namespace Tokueue.Api;

internal readonly record struct ModelLimits(int? ContextLength, int? MaxInputTokens, int? MaxOutputTokens)
{
    public static ModelLimits ForGroup(RoutingConfiguration routing, string alias,
        IReadOnlyDictionary<DispatchPair, DispatchObservation> fleet, DateTimeOffset now)
    {
        ModelLimits? result = null;
        foreach (var target in routing.EnumerateTargets(alias, []))
        {
            var observation = fleet.GetValueOrDefault(target.Pair);
            if (observation is { FixedModelMismatch: true } && observation.IsFresh(now))
            {
                continue;
            }

            // Busy and cold targets still belong to the alias. Unknown limits cannot be
            // skipped when claiming a guarantee across all of its routes.
            var next = ForTarget(routing.Models[target.ModelId], observation, now);
            result = result is { } current
                ? new ModelLimits(Common(current.ContextLength, next.ContextLength),
                    Common(current.MaxInputTokens, next.MaxInputTokens),
                    Common(current.MaxOutputTokens, next.MaxOutputTokens))
                : next;
        }
        return result ?? default;
    }

    public static ModelLimits ForTarget(RoutingModel model, DispatchObservation? observation, DateTimeOffset now)
    {
        if (observation is not { MachineReady: true } || !observation.IsFresh(now))
        {
            // An automatic route's configured value came from the same expired inventory.
            return model.Revision is null ? new(model.ContextTokens, null, null) : default;
        }

        // FleetObserver already applies the operator cap to the worker's context.
        var context = observation.ContextTokens ?? model.ContextTokens;
        return new(context, Cap(observation.MaxInputTokens, context), Cap(observation.MaxOutputTokens, context));
    }

    private static int? Common(int? left, int? right) =>
        left is int a && right is int b ? Math.Min(a, b) : null;

    private static int? Cap(int? limit, int? context) => context.HasValue ? Common(limit, context) : limit;
}
