using Tokueue.Core;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public interface IAsynchronousRouting
{
    IReadOnlyList<DispatchTarget> Resolve(string modelGroup, IReadOnlyList<Capability> capabilities, InferenceDemand demand);
    (InferenceDemand Demand, InferenceResponse? Rejection) MeasureLegacy(string body);
}
