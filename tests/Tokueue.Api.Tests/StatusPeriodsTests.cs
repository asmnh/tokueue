using Tokueue.Api.Status;
using Xunit;

namespace Tokueue.Api.Tests;

public class StatusPeriodsTests
{
    private static readonly TimeZoneInfo Warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    [Fact]
    public void Rolling_has_288_consecutive_buckets_including_the_current_partial_bucket()
    {
        var now = DateTimeOffset.Parse("2026-03-29T12:03:00Z");
        var buckets = StatusPeriods.Buckets(StatusPeriod.Last24Hours, now, Warsaw, null);

        Assert.Equal(288, buckets.Length);
        Assert.Equal(now, buckets[^1].End);
        Assert.True(buckets[^1].Partial);
        Assert.All(buckets[..^1], bucket => Assert.Equal(TimeSpan.FromMinutes(5), bucket.End - bucket.Start));
        Assert.All(buckets.Zip(buckets.Skip(1)), pair => Assert.Equal(pair.First.End, pair.Second.Start));
        Assert.Equal(DateTimeOffset.Parse("2026-03-29T12:05:00Z"), buckets[^1].RefreshAt);
    }

    [Theory]
    [InlineData("2026-03-29T21:59:00Z", 92)]
    [InlineData("2026-10-25T22:59:00Z", 100)]
    public void Today_respects_a_short_or_long_local_day(string instant, int count)
    {
        var buckets = StatusPeriods.Buckets(StatusPeriod.Today, DateTimeOffset.Parse(instant), Warsaw, null);
        Assert.Equal(count, buckets.Length);
        Assert.Equal(TimeSpan.Zero, TimeZoneInfo.ConvertTime(buckets[0].Start, Warsaw).TimeOfDay);
    }

    [Fact]
    public void Calendar_boundaries_use_local_dates_and_months()
    {
        var now = DateTimeOffset.Parse("2026-04-03T11:45:00Z");
        var earliest = DateTimeOffset.Parse("2026-02-14T01:00:00Z");
        var week = StatusPeriods.Buckets(StatusPeriod.Week, now, Warsaw, null);
        Assert.Equal(DateTimeOffset.Parse("2026-03-29T22:00:00Z"), week[0].Start);

        var month = StatusPeriods.Buckets(StatusPeriod.Month, now, Warsaw, null);
        Assert.Equal(3, month.Length);
        Assert.Equal(DateTimeOffset.Parse("2026-03-31T22:00:00Z"), month[0].Start);

        var lifetime = StatusPeriods.Buckets(StatusPeriod.AllTime, now, Warsaw, earliest);
        Assert.Equal(3, lifetime.Length);
        Assert.Equal(DateTimeOffset.Parse("2026-01-31T23:00:00Z"), lifetime[0].Start);
    }
}
