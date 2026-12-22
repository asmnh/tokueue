namespace Tokueue.InferenceClient;

public interface IInferenceMachineClient
{
    Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken);

    Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken);

    Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken);
}

public sealed record MachineObservation(
    DateTimeOffset ObservedAt,
    MachineMode Mode,
    MachineAvailability Availability,
    int? MaxResidentModels,
    IReadOnlyList<MachineModel> Models)
{
    public bool CompleteInventory { get; init; }
    public MemorySample? Memory { get; init; }
    public bool UsesAutomaticMemoryEviction { get; init; }
}

public sealed record MachineModel(
    string Id,
    IReadOnlyList<string> Aliases,
    MachineResidency Residency,
    int? TotalSlots = null,
    int? BusySlots = null,
    int? ContextTokens = null,
    bool ColdStartAllowed = false)
{
    public int? MaxInputTokens { get; init; }
    public int? MaxOutputTokens { get; init; }
    public ChatProfile? Profile { get; init; }
    public int? MeasuredMiB { get; init; }
    public bool Pinned { get; init; }
    public string? Exclusion { get; init; }
}

public sealed record MemorySample(DateTimeOffset SampledAt, int AvailableMiB);
public sealed record ChatProfile(string Revision, string Quantization, int Context, int EstimatedMiB);

// Optional precondition on the adapter's existing final management read.
public interface IGuardedMachineClient : IInferenceMachineClient
{
    Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model,
        Func<MachineObservation, bool> allow, CancellationToken cancellationToken);
    Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model,
        Func<MachineObservation, bool> allow, CancellationToken cancellationToken);
}

public enum MachineMode
{
    Unknown,
    Fixed,
    Router
}

public enum MachineAvailability
{
    Unavailable,
    Unsupported,
    Ready
}

public enum MachineResidency
{
    Unknown,
    Registered,
    Loading,
    Loaded,
    Sleeping,
    Failed,
    Downloading,
    Incomplete,
    Downloaded
}

public enum MachineOperationResult
{
    Unavailable,
    Unsupported,
    Rejected,
    Accepted,
    DownloadPolicyDenied,
    PreconditionFailed
}
