using AwesomeAssertions;
using Xunit;

namespace Tokueue.Scheduler.Tests;

public sealed class DispatchDeferralsTests
{
    private static readonly DispatchTarget First = new("alpha", "local", new Uri("https://alpha.example"), "first");
    private static readonly DispatchTarget Second = new("beta", "local", new Uri("https://beta.example"), "first");
    private static readonly DispatchTarget Third = new("alpha", "other", new Uri("https://alpha.example"), "third");
    private static readonly DispatchTarget[] Targets = [First, Second, Third];

    [Fact]
    public void Deferrals_apply_to_one_submission_and_one_case_insensitive_node_model_pair_each()
    {
        var deferrals = new DispatchDeferrals();
        var firstSubmission = Guid.NewGuid();
        var secondSubmission = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        var retryAt = now.AddSeconds(1);

        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(Targets);
        deferrals.Add(firstSubmission, new DispatchPair("ALPHA", "LOCAL"), retryAt);
        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(Second, Third);
        deferrals.AvailableTargets(secondSubmission, Targets).Should().Equal(Targets);

        deferrals.Add(firstSubmission, Second.Pair, retryAt.AddSeconds(1));
        deferrals.Prune(now, [firstSubmission, secondSubmission]);
        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(Third);
        deferrals.Prune(retryAt, [firstSubmission, secondSubmission]);
        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(First, Third);
        deferrals.Prune(retryAt.AddSeconds(1), [firstSubmission, secondSubmission]);
        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(Targets);
    }

    [Fact]
    public void Deferrals_are_removed_when_no_live_work_remains_for_the_submission()
    {
        var deferrals = new DispatchDeferrals();
        var firstSubmission = Guid.NewGuid();
        var secondSubmission = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;

        deferrals.Prune(now, []);
        deferrals.Add(firstSubmission, First.Pair, now.AddSeconds(1));
        deferrals.Add(secondSubmission, Second.Pair, now.AddSeconds(1));
        deferrals.Prune(now, [secondSubmission]);

        deferrals.AvailableTargets(firstSubmission, Targets).Should().Equal(Targets);
        deferrals.AvailableTargets(secondSubmission, Targets).Should().Equal(First, Third);
    }
}
