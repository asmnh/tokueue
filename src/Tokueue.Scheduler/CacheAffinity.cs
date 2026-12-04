using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed class CacheAffinity
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Node, string Model), Entry> lastUse;
    private long version;

    public CacheAffinity() : this(new(), 0) { }

    private CacheAffinity(Dictionary<(string Node, string Model), Entry> lastUse, long version)
    {
        this.lastUse = lastUse;
        this.version = version;
    }

    internal CacheAffinity Snapshot()
    {
        lock (gate)
        {
            return new CacheAffinity(new(lastUse), version);
        }
    }

    public bool Matches(
        QueuedSubmission submission, (string Node, string Model) model, long residencyGeneration = 0, long managedGeneration = 0)
    {
        lock (gate)
        {
            return !submission.OneShot && submission.PromptCacheKey is not null &&
                lastUse.TryGetValue(model, out var entry) &&
                entry.ApiKeyId == submission.ApiKeyId && entry.PromptCacheKey == submission.PromptCacheKey &&
                entry.ResidencyGeneration == residencyGeneration && entry.ManagedGeneration == managedGeneration;
        }
    }

    public long Begin((string Node, string Model) model)
    {
        lock (gate)
        {
            lastUse[model] = new Entry(++version, null, null, 0, 0);
            return version;
        }
    }

    public void Record(
        QueuedSubmission submission, (string Node, string Model) model, long residencyGeneration = 0, long managedGeneration = 0,
        long? dispatchVersion = null)
    {
        lock (gate)
        {
            if (!submission.OneShot && submission.PromptCacheKey is not null &&
                (dispatchVersion is null || lastUse.GetValueOrDefault(model)?.Version == dispatchVersion))
            {
                lastUse[model] = new Entry(dispatchVersion ?? ++version, submission.ApiKeyId, submission.PromptCacheKey,
                    residencyGeneration, managedGeneration);
            }
        }
    }

    private sealed record Entry(long Version, Guid? ApiKeyId, string? PromptCacheKey, long ResidencyGeneration, long ManagedGeneration);
}
