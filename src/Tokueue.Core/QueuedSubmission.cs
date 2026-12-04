namespace Tokueue.Core;

public sealed record QueuedSubmission(
    Guid Id,
    Guid RequestId,
    Guid ApiKeyId,
    DateTimeOffset AcceptedAt,
    LatencyClass ExpectedLatency,
    string? SpecificModel,
    string? PromptCacheKey,
    bool OneShot);
