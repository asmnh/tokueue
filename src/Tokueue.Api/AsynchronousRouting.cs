using System.Text.Json;
using Tokueue.Core;
using Tokueue.InferenceClient;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed class AsynchronousRouting(RoutingConfiguration routing) : IAsynchronousRouting
{
    public IReadOnlyList<DispatchTarget> Resolve(string modelGroup, IReadOnlyList<Capability> capabilities, InferenceDemand demand) =>
        routing.EnumerateTargets(modelGroup, capabilities, demand);

    public (InferenceDemand Demand, InferenceResponse? Rejection) MeasureLegacy(string body)
    {
        try
        {
            using var request = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            _ = AdmissionInput.Parse(request.RootElement, new HeaderDictionary());
            AdmissionInput.ValidateForExecution(request.RootElement, asynchronous: true);
            return (RequestDemand.Measure(request.RootElement, body), null);
        }
        catch (AdmissionException error)
        {
            return (default, InferenceResponse.Error(error.StatusCode, error.Code, error.Message, error.Parameter));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            var invalid = AdmissionException.InvalidJson();
            return (default, InferenceResponse.Error(invalid.StatusCode, invalid.Code, invalid.Message));
        }
    }
}
