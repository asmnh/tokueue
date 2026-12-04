using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed class CacheAffinity
{
    private readonly Dictionary<DispatchPair, (Guid ApiKeyId, string PromptCacheKey, long ResidencyGeneration, long ManagedGeneration)> lastUse = new();

    public bool Matches(QueuedSubmission submission, DispatchPair pair, long residencyGeneration = 0, long managedGeneration = 0) =>
        !submission.OneShot && submission.PromptCacheKey is not null &&
        lastUse.TryGetValue(pair, out var owner) &&
        owner.ApiKeyId == submission.ApiKeyId && owner.PromptCacheKey == submission.PromptCacheKey
        && owner.ResidencyGeneration == residencyGeneration && owner.ManagedGeneration == managedGeneration;

    public void Record(QueuedSubmission submission, DispatchPair pair, long residencyGeneration = 0, long managedGeneration = 0)
    {
        if (!submission.OneShot && submission.PromptCacheKey is not null)
        {
            lastUse[pair] = (submission.ApiKeyId, submission.PromptCacheKey, residencyGeneration, managedGeneration);
        }
    }

    public void Forget(DispatchPair pair) => lastUse.Remove(pair);
}
