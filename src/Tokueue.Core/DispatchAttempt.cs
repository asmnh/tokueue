namespace Tokueue.Core;

public enum DispatchStatus
{
    Started,
    Succeeded,
    Failed,
    Interrupted,
    Deferred
}

public sealed class DispatchAttempt
{
    public Guid Id { get; init; }
    public Guid SubmissionId { get; init; }
    public Guid ExecutingInstanceId { get; init; }
    public required string NodeId { get; init; }
    public required string ModelId { get; init; }
    public DispatchStatus Status { get; set; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; set; }
    public TimeSpan? InferenceDuration { get; set; }
    public int? ResponseStatusCode { get; set; }
    public string? Outcome { get; set; }
}
