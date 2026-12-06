namespace Tokueue.Api.Status;

internal enum StatusPeriod { Last24Hours, Today, Week, Month, AllTime }

internal sealed record StatusBucket(DateTimeOffset Start, DateTimeOffset End, bool Partial, DateTimeOffset RefreshAt);

internal static class StatusPeriods
{
    public static StatusBucket[] Buckets(StatusPeriod period, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? earliest)
    {
        if (period == StatusPeriod.Last24Hours)
        {
            var step = TimeSpan.FromMinutes(5);
            var prior = new DateTimeOffset(now.UtcTicks - now.UtcTicks % step.Ticks, TimeSpan.Zero);
            var next = prior + step;
            var first = now == prior ? prior.AddTicks(-288 * step.Ticks) : next.AddTicks(-288 * step.Ticks);
            return Enumerable.Range(0, 288).Select(index =>
            {
                var start = first.AddTicks(index * step.Ticks);
                var end = start + step;
                return new StatusBucket(start, end > now ? now : end, end > now, next);
            }).ToArray();
        }

        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var localFirst = period switch
        {
            StatusPeriod.Today => today,
            StatusPeriod.Week => today.AddDays(-((int)today.DayOfWeek + 6) % 7),
            StatusPeriod.Month => MonthStart(today),
            _ => MonthStart(TimeZoneInfo.ConvertTime(earliest ?? now, zone).Date)
        };
        var localEnd = period switch
        {
            StatusPeriod.Today => today.AddDays(1),
            StatusPeriod.Week => localFirst.AddDays(7),
            _ => MonthStart(today).AddMonths(1)
        };
        var boundaries = new SortedSet<DateTimeOffset>();
        for (var candidate = localFirst; candidate <= localEnd; candidate = Next(candidate, period))
        {
            if (period is StatusPeriod.Today or StatusPeriod.Week)
            {
                if (zone.IsInvalidTime(candidate))
                {
                    if (candidate == localFirst || candidate == localEnd)
                    {
                        boundaries.Add(DayBoundary(candidate, zone));
                    }
                    continue;
                }
                var offsets = zone.IsAmbiguousTime(candidate) ? zone.GetAmbiguousTimeOffsets(candidate) : [zone.GetUtcOffset(candidate)];
                foreach (var offset in offsets)
                {
                    boundaries.Add(new DateTimeOffset(candidate, offset).ToUniversalTime());
                }
            }
            else
            {
                boundaries.Add(DayBoundary(candidate, zone));
            }
        }

        // At midnight the new period has a zero-width current bucket until the next clock tick.
        var refresh = boundaries.First(value => value > now);
        var starts = boundaries.TakeWhile(value => value < now).ToArray();
        if (starts.Length == 0)
        {
            return [new(now, now, true, refresh)];
        }
        return starts.Select((start, index) => index + 1 < starts.Length
            ? new StatusBucket(start, starts[index + 1], false, refresh)
            : new StatusBucket(start, now, !boundaries.Contains(now), refresh)).ToArray();
    }

    private static DateTime MonthStart(DateTime date) => new(date.Year, date.Month, 1);

    private static DateTime Next(DateTime value, StatusPeriod period) => period switch
    {
        StatusPeriod.Today => value.AddMinutes(15),
        StatusPeriod.Week => value.AddHours(1),
        StatusPeriod.Month => value.AddDays(1),
        _ => value.AddMonths(1)
    };

    private static DateTimeOffset DayBoundary(DateTime candidate, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(candidate))
        {
            candidate = candidate.AddMinutes(1);
        }
        var offset = zone.IsAmbiguousTime(candidate) ? zone.GetAmbiguousTimeOffsets(candidate).Max() : zone.GetUtcOffset(candidate);
        return new DateTimeOffset(candidate, offset).ToUniversalTime();
    }
}
