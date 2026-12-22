using System.Text.Json;
using System.Text.RegularExpressions;
using Tokueue.InferenceClient;

namespace Tokueue.LlamaCppInference;

public sealed partial class LlamaCppMachineClient
{
    private static MemorySample? ReadMemory(JsonElement metadata)
    {
        var stamp = Property(metadata, "sampled_at");
        return stamp.ValueKind == JsonValueKind.String && stamp.TryGetDateTimeOffset(out var at) &&
            NonnegativeInt(Property(metadata, "available_mib")) is int free ? new(at, free) : null;
    }

    private static MachineModel Describe(JsonElement item, JsonElement status, MachineModel model)
    {
        var metadata = Property(item, "tokueue");
        var pinned = Property(metadata, "pinned").ValueKind;
        var measured = Property(metadata, "measured_mib");
        model = model with
        {
            Pinned = pinned is not (JsonValueKind.Undefined or JsonValueKind.False),
            MeasuredMiB = PositiveInt(measured)
        };
        if (metadata.ValueKind != JsonValueKind.Object || Property(status, "args").ValueKind != JsonValueKind.Array ||
            ReadString(Property(status, "preset")) == null || Property(metadata, "kind").ValueKind != JsonValueKind.String ||
            Property(metadata, "local").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            Property(metadata, "complete").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return model with { Exclusion = "missing_metadata" };
        if (Property(metadata, "local").ValueKind != JsonValueKind.True ||
            Property(metadata, "complete").ValueKind != JsonValueKind.True)
            return model with { Exclusion = "not_local_complete" };
        if (ReadString(Property(metadata, "kind")) != "chat" || !UsesOfflineWorker(status, model.Id) ||
            UnsafeOptions(status))
            return model with { Exclusion = "unsupported_worker" };
        if (PositiveInt(Property(metadata, "estimated_mib")) is not int estimate ||
            measured.ValueKind != JsonValueKind.Undefined && model.MeasuredMiB is null)
            return model with { Exclusion = "invalid_memory" };
        if (PositiveInt(Property(metadata, "context")) is not int context ||
            ReadString(Property(metadata, "revision")) is not { Length: 64 } revision || !revision.All(char.IsAsciiHexDigit) ||
            ReadString(Property(metadata, "quantization"))?.ToLowerInvariant() is not { Length: <= 16 } quant ||
            !Quantization().IsMatch(quant))
            return model with { Exclusion = "invalid_metadata" };
        return model with { Profile = new(revision.ToLowerInvariant(), quant, context, estimate) };
    }

    [GeneratedRegex(@"\A(?:i?q[1-8](?:_[0-9a-z]{1,4}){0,3}|mxfp4|bf16|f16|f32|fp8|tq[12]_0)\z")]
    private static partial Regex Quantization();

    private static bool UnsafeOptions(JsonElement status)
    {
        static bool Unsafe(string value)
        {
            var key = value.Split('=', 2)[0].Trim().TrimStart('-').Replace('_', '-').ToLowerInvariant();
            return key.StartsWith("hf-") || key.StartsWith("spec-") || key.Contains("draft") ||
                key.Contains("mmproj") || key.Contains("repo") || key.Contains("url") ||
                key is "hf" or "hff" or "hfv" or "dr" or "md" or "mu" or "embedding" or "embeddings" or
                    "reranking" or "rerank" or "no-offline" or "no-chat-template" or "speculative" ||
                value.Contains("://") || value.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
        }
        return Property(status, "args").EnumerateArray().Any(arg => Unsafe(ReadString(arg) ?? "")) ||
            ReadString(Property(status, "preset"))!.Split('\n').Skip(1).Any(Unsafe);
    }
}
