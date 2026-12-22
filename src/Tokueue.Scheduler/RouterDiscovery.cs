using Tokueue.InferenceClient;
using System.Text.RegularExpressions;

namespace Tokueue.Scheduler;

public static partial class RouterDiscovery
{
    [GeneratedRegex(@"\A[a-z][a-z0-9]{0,15}(?:[._-][a-z0-9]{1,16})*\z")]
    private static partial Regex Identifier();

    public static string? DisplayName(string id)
    {
        if (id.Length is < 2 or > 48 || !Identifier().IsMatch(id) || id.EndsWith(".gguf") ||
            id.StartsWith("auto-") || id.StartsWith("hf_") || id.StartsWith("sk-") || id.StartsWith("sk_") ||
            id.StartsWith("ghp_") || id.StartsWith("gho_") || id.StartsWith("github_") ||
            id.Contains("token") || id.Contains("secret") || id.Contains("password") || id.Contains("key"))
            return null;
        return id;
    }

    // A durable submission can only be resolved by its original revision-qualified group.
    public static bool IsAutomaticId(string id) =>
        id.Length is > 26 and <= 80 && id.StartsWith("auto-", StringComparison.OrdinalIgnoreCase) &&
        id[^21] == '-' && id[^20..].All(char.IsAsciiHexDigit);

    public static bool Complete(MachineObservation scan)
    {
        if (scan is not { Mode: MachineMode.Router, Availability: MachineAvailability.Ready, CompleteInventory: true,
            MaxResidentModels: >= 0, UsesAutomaticMemoryEviction: false, Models.Count: <= 1024 })
            return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return scan.Models.All(m => m.Residency != MachineResidency.Unknown && names.Add(m.Id) &&
            m.Aliases.Count <= 32 && m.Aliases.All(names.Add));
    }

    public static int? Headroom(MachineObservation scan, TimeSpan maximumAge, DateTimeOffset now) =>
        !scan.Models.Any(m => m.Residency == MachineResidency.Loading) &&
        scan.Memory is { AvailableMiB: >= 0 } sample && sample.SampledAt <= now && now - sample.SampledAt < maximumAge
            ? sample.AvailableMiB : null;

    public static int? Estimate(MachineModel model, int? configured, bool discovery)
    {
        if (!discovery) return configured;
        var peak = Math.Max(configured ?? 0, model.Profile?.EstimatedMiB ?? 0);
        return peak > 0 ? Math.Max(peak, model.MeasuredMiB ?? 0) : null;
    }
}
