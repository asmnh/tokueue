using Tokueue.Core;
using Tokueue.Data.Postgres;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public class DispatchStatusTests
{
    [Fact]
    public void Recent_retains_last_fifty_starts_even_when_old_work_finishes_late()
    {
        var status = new DispatchStatus();
        var now = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 52).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            var row = new OutstandingSubmission(new(id, default, default, now, default, null, null, true),
                default, default, default, null, "group", [], null, 0);
            status.Assign(row, new("node", "model", new("http://localhost"), "model"), default, now);
            if (id != ids[^1]) status.Start(id, now);
        }
        status.FirstToken(ids[^2], 0.25);
        foreach (var id in ids.Reverse()) status.Finish(id);
        Assert.Empty(status.Active);
        Assert.Equal(ids[1..^1].Reverse(), status.Recent.Select(item => item.Id));
        Assert.Equal(0.25, status.Recent[0].FirstTokenSeconds);
    }
}
