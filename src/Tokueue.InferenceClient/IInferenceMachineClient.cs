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
    public bool UsesAutomaticMemoryEviction { get; init; }
}

public sealed record MachineModel(
    string Id,
    IReadOnlyList<string> Aliases,
    MachineResidency Residency,
    int? TotalSlots = null,
    int? BusySlots = null,
    int? ContextTokens = null,
    bool ColdStartAllowed = false);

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
    DownloadPolicyDenied
}
