using Tokueue.Core;

namespace Tokueue.Data.Postgres;

public sealed class StatusAdmission
{
    public Guid? ApiKeyId { get; init; }
    public Guid SubmissionId { get; init; }
    public DateTimeOffset AcceptedAt { get; init; }
    public required string Source { get; init; }
    public ExecutionStatus Outcome { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public int? InputBytes { get; init; }
    public DateTimeOffset? DispatchedAt { get; init; }
    public double? FirstTokenSeconds { get; init; }
    public bool? DroppedInQueue { get; init; }
}

public sealed class StatusExecution
{
    public Guid? ApiKeyId { get; init; }
    public Guid Id { get; init; }
    public DateTimeOffset AssignedAt { get; init; }
    public required string Rig { get; init; }
    public required string Model { get; init; }
    public required string ModelGroup { get; init; }
    public SubmissionMode Mode { get; init; }
    public LatencyClass LatencyClass { get; init; }
    public DateTimeOffset? DispatchedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double? QueueSeconds { get; init; }
    public double? ExecutionSeconds { get; init; }
    public double? FirstTokenSeconds { get; init; }
    public long? OutputTokens { get; init; }
    public double? DecodeTokensPerSecond { get; init; }
}

public sealed record StatusExecutionResult(
    Guid Id, DateTimeOffset DispatchedAt, DateTimeOffset FinishedAt, double QueueSeconds, double ExecutionSeconds,
    double? FirstTokenSeconds, long? OutputTokens, double? DecodeTokensPerSecond);

public sealed record StatusLoad(Guid Id, DateTimeOffset ObservedAt, string Rig, string Model, double DurationSeconds);

public sealed record StatusSlots(DateTimeOffset ObservedAt, string Rig, int Capacity, int? Busy);

public sealed record StatusCoverage(int Id, DateTimeOffset CollectionStartedAt);
