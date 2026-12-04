namespace Tokueue.Scheduler;

public readonly record struct InferenceDemand(int InputBytes, int EstimatedPromptTokens, int? RequestedCompletionTokens)
{
    public bool FitsContext(int? contextTokens) =>
        contextTokens is null || RequestedCompletionTokens is null || RequestedCompletionTokens < contextTokens;

    public bool? EstimateFitsContext(int? contextTokens) =>
        contextTokens is int limit ? (long)EstimatedPromptTokens + (RequestedCompletionTokens ?? 0) <= limit : null;
}
