namespace Tokueue.Core;

public enum DeliveryStatus
{
    WaitingForOutcome,
    Pending,
    Delivering,
    Delivered,
    Exhausted
}

public sealed class CallbackDelivery
{
    public Guid Id { get; init; }
    public Guid SubmissionId { get; init; }
    public required string Destination { get; init; }
    public DeliveryStatus Status { get; set; }
    public byte[]? RejectionBody { get; set; }
    public string? RejectionContentType { get; set; }
    public int? RejectionStatus { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LastError { get; set; }
}
