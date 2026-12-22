using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Tokueue.Api.Status;

internal sealed partial class PublicStatus
{
    private const int HistorySourceLimit = 24;
    private sealed record Cohort(long Volume = 0, long Succeeded = 0, long Failed = 0, long Abandoned = 0, long StillOpen = 0)
    {
        public static Cohort Sum(IEnumerable<Cohort> cohorts) => cohorts.Aggregate(new Cohort(), (sum, next) => new(
            sum.Volume + next.Volume, sum.Succeeded + next.Succeeded, sum.Failed + next.Failed,
            sum.Abandoned + next.Abandoned, sum.StillOpen + next.StillOpen));
    }

    private sealed record HistoryRow(long Bucket, string Source, long Volume, long Succeeded, long Failed, long Abandoned)
    {
        public Cohort Outcomes => new(Volume, Succeeded, Failed, Abandoned, Volume - Succeeded - Failed - Abandoned);
    }

    public async Task<IResult> HistoryAsync(StatusPeriod period, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        await using var database = await DatabaseAsync(token);
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var collection = await database.StatusCoverage.Select(item => item.CollectionStartedAt).SingleAsync(token);
        var earliest = await database.StatusAdmissions
            .Where(a => access.Admin || a.ApiKeyId.HasValue && access.Keys.Contains(a.ApiKeyId.Value))
            .MinAsync(item => (DateTimeOffset?)item.AcceptedAt, token);
        var coverageStart = earliest < collection ? earliest.Value : collection;
        var buckets = StatusPeriods.Buckets(period, now, settings.Zone, coverageStart);
        var starts = buckets.Select(item => item.Start).ToArray();
        var ends = buckets.Select(item => item.End).ToArray();
        var first = starts[0];
        var rows = await database.Database.SqlQuery<HistoryRow>($"""
            WITH leaders AS (
                SELECT "Source" FROM "StatusAdmissions"
                WHERE ({access.Admin} OR "ApiKeyId" = ANY({access.Keys})) AND "AcceptedAt" >= {first} AND "AcceptedAt" < {now}
                GROUP BY "Source" ORDER BY count(*) DESC, "Source" LIMIT {HistorySourceLimit}
            ), counts AS (
                SELECT b.bucket, CASE WHEN leaders."Source" IS NULL THEN {OtherSources} ELSE a."Source" END AS source,
                    a."Outcome"
                FROM unnest({starts}::timestamptz[], {ends}::timestamptz[]) WITH ORDINALITY AS b(start_at, end_at, bucket)
                JOIN "StatusAdmissions" a ON a."AcceptedAt" >= b.start_at AND a."AcceptedAt" < b.end_at AND ({access.Admin} OR "ApiKeyId" = ANY({access.Keys}))
                LEFT JOIN leaders ON leaders."Source" = a."Source"
            )
            SELECT bucket AS "Bucket", source AS "Source", count(*) AS "Volume",
                count(*) FILTER (WHERE "Outcome" = 'Succeeded') AS "Succeeded",
                count(*) FILTER (WHERE "Outcome" = 'Failed') AS "Failed",
                count(*) FILTER (WHERE "Outcome" = 'Abandoned') AS "Abandoned"
            FROM counts GROUP BY bucket, source ORDER BY bucket, source
            """).ToListAsync(token);
        await snapshot.CommitAsync(token);
        var totals = Cohort.Sum(rows.Select(item => item.Outcomes));
        var byBucket = rows.ToLookup(item => item.Bucket);
        return Results.Ok(new
        {
            observedAt = now, timeZone = settings.Zone.Id, start = first, end = now, nextRefreshAt = buckets[^1].RefreshAt,
            coverage = new { earliestCoveredAt = coverageStart, completeSince = collection },
            totals, lifetimeTotal = period == StatusPeriod.AllTime ? totals.Volume : (long?)null,
            sources = rows.GroupBy(item => item.Source).Select(group =>
            {
                var outcomes = Cohort.Sum(group.Select(item => item.Outcomes));
                return new { source = group.Key, outcomes, share = (double)outcomes.Volume / totals.Volume };
            }).OrderByDescending(item => item.outcomes.Volume).ThenBy(item => item.source),
            buckets = buckets.Select((bucket, index) =>
            {
                var points = byBucket[index + 1].ToArray();
                var coverage = bucket.Start >= collection ? "complete" :
                    bucket.End > collection || points.Length > 0 || bucket.End > coverageStart ? "partial" : "missing";
                var count = coverage == "missing" ? null : Cohort.Sum(points.Select(item => item.Outcomes));
                return new
                {
                    bucket.Start, bucket.End, bucket.Partial, coverage, totals = count,
                    sources = points.Select(point => new
                    {
                        point.Source, outcomes = point.Outcomes, share = (double)point.Volume / count!.Volume
                    })
                };
            })
        });
    }
}
