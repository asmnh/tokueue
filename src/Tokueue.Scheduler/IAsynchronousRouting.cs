using Tokueue.Core;
using Tokueue.InferenceClient;

namespace Tokueue.Scheduler;

public interface IAsynchronousRouting
{
    (InferenceDemand Demand, InferenceResponse? Rejection) MeasureLegacy(string body);
}
