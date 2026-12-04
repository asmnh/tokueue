using Tokueue.Core;

namespace Tokueue.Scheduler;

public sealed class CacheAffinity
{
    private readonly Dictionary<DispatchPair, (Guid ApiKeyId, string PromptCacheKey)> lastUse = new();

    public bool Matches(QueuedSubmission submission, DispatchPair pair) =>
        !submission.OneShot && submission.PromptCacheKey is not null &&
        lastUse.TryGetValue(pair, out var owner) &&
        owner.ApiKeyId == submission.ApiKeyId && owner.PromptCacheKey == submission.PromptCacheKey;

    public void Record(QueuedSubmission submission, DispatchPair pair)
    {
        if (!submission.OneShot && submission.PromptCacheKey is not null)
        {
            lastUse[pair] = (submission.ApiKeyId, submission.PromptCacheKey);
        }
    }

    public void Forget(DispatchPair pair) => lastUse.Remove(pair);
}
