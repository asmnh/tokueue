using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed class CacheAffinity
{
    private readonly Dictionary<DispatchPair, (Guid ApiKeyId, string PromptCacheKey, long ResidencyGeneration)> lastUse = new();

    public bool Matches(QueuedSubmission submission, DispatchPair pair, long residencyGeneration = 0) =>
        !submission.OneShot && submission.PromptCacheKey is not null &&
        lastUse.TryGetValue(pair, out var owner) &&
        owner.ApiKeyId == submission.ApiKeyId && owner.PromptCacheKey == submission.PromptCacheKey
        && owner.ResidencyGeneration == residencyGeneration;

    public void Record(QueuedSubmission submission, DispatchPair pair, long residencyGeneration = 0)
    {
        if (!submission.OneShot && submission.PromptCacheKey is not null)
        {
            lastUse[pair] = (submission.ApiKeyId, submission.PromptCacheKey, residencyGeneration);
        }
    }

    public void Forget(DispatchPair pair) => lastUse.Remove(pair);
}
