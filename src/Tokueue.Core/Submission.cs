namespace Tokueue.Core;

public enum SubmissionMode
{
    Synchronous,
    Asynchronous
}

public enum ExecutionStatus
{
    Queued,
    Dispatching,
    Succeeded,
    Failed,
    Abandoned
}

public enum LatencyClass
{
    Immediate,
    Conversation,
    ReactiveJob,
    Background,
    Batch
}

public sealed class Submission
{
    public Guid Id { get; init; }
    public Guid RequestId { get; init; }
    public Guid AcceptingInstanceId { get; init; }
    public Guid ApiKeyId { get; init; }
    public SubmissionMode Mode { get; init; }
    public ExecutionStatus Status { get; set; }
    public required string ModelGroup { get; init; }
    public string? SpecificModel { get; init; }
    public LatencyClass ExpectedLatency { get; init; }
    public bool OneShot { get; init; }
    public string? PromptCacheKey { get; init; }
    public required Capability[] RequiredCapabilities { get; init; }
    public required string SourceSystem { get; init; }
    public required string RequestBody { get; init; }
    public int? InputBytes { get; set; }
    public int? EstimatedPromptTokens { get; set; }
    public int? RequestedCompletionTokens { get; set; }
    public DateTimeOffset AcceptedAt { get; init; }
    public int InterruptedRetries { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Outcome { get; set; }
    public CallbackDelivery? Callback { get; init; }
}
