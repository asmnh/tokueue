using Tokueue.Api.Status;
using Tokueue.Core;
using Tokueue.Scheduler;
using Xunit;

namespace Tokueue.Api.Tests;

public class QueueDiagnosticsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly SchedulerStatus Fresh = new(Now, [], false, new());

    [Fact]
    public void Missing_or_incomplete_scans_never_present_a_guess_as_the_blocker()
    {
        Assert.Empty(Reasons(null, 0, 0));
        Assert.Equal(["scheduler_stale"], Reasons(null, 1, 0));
        Assert.Equal(["scheduler_stale"], Reasons(Fresh with { ObservedAt = Now.AddSeconds(-5) }, 1, 0));
        Assert.Equal(["preparing"], Reasons(null, 1, 1));
        Assert.Equal(["awaiting_scan", "preparing"], Reasons(Fresh, 2, 1));
        Assert.Equal(["sample_limit"], Reasons(Fresh with { Truncated = true }, 1, 0));
    }

    [Fact]
    public void Visible_requests_share_reasons_without_hiding_preparation_or_partial_samples()
    {
        var request = new DispatchRequest(new(Guid.NewGuid(), Guid.Empty, Guid.Empty, Now,
            LatencyClass.Conversation, null, null, true), []);
        var retry = new ForecastWork(request, Now.AddSeconds(1));
        Assert.Equal(["preparing", "retry_pending"], Reasons(Fresh, 3, 1, retry, retry));
        Assert.Equal(["awaiting_scan", "retry_pending"], Reasons(Fresh, 2, 0, retry));
    }

    private static string[] Reasons(SchedulerStatus? status, long depth, long preparing, params ForecastWork[] work) =>
        PublicStatus.WaitReasons(Now, status, depth, preparing, work, new(), new Dictionary<DispatchPair, DispatchObservation>());
}
