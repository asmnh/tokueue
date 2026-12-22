using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Tokueue.Api.Status;

internal sealed partial class PublicStatus
{
    private const int HistorySourceLimit = 24;
    private sealed record HistoryRow(long Bucket, string Source, long Volume, long Succeeded, long Failed, long Abandoned,
        double? Bytes, long Inputs, double? Total, long Totals, double? Queue, long Queued,
        double? Processing, long Processed, double? FirstToken, long Tokens);

    private sealed record Cohort(long Volume, long Succeeded, long Failed, long Abandoned, object? Drops)
    {
        public long StillOpen => Volume - Succeeded - Failed - Abandoned;

        public static Cohort Sum(IEnumerable<HistoryRow> rows)
        {
            var points = rows.ToArray();
            double? Mean(Func<HistoryRow, double?> sum, Func<HistoryRow, long> samples)
            {
                var count = points.Sum(samples);
                return count > 0 ? points.Sum(sum) / count : null;
            }

            var abandoned = points.Sum(p => p.Abandoned);
            return new(points.Sum(p => p.Volume), points.Sum(p => p.Succeeded), points.Sum(p => p.Failed), abandoned,
                abandoned == 0 ? null : new
                {
                    inputBytes = Mean(p => p.Bytes, p => p.Inputs),
                    totalSeconds = Mean(p => p.Total, p => p.Totals),
                    queueSeconds = Mean(p => p.Queue, p => p.Queued),
                    executionSeconds = Mean(p => p.Processing, p => p.Processed),
                    firstTokenSeconds = Mean(p => p.FirstToken, p => p.Tokens),
                    processingSamples = points.Sum(p => p.Processed), firstTokenSamples = points.Sum(p => p.Tokens)
                });
        }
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
                    a."Outcome", d.*
                FROM unnest({starts}::timestamptz[], {ends}::timestamptz[]) WITH ORDINALITY AS b(start_at, end_at, bucket)
                JOIN "StatusAdmissions" a ON a."AcceptedAt" >= b.start_at AND a."AcceptedAt" < b.end_at AND ({access.Admin} OR "ApiKeyId" = ANY({access.Keys}))
                LEFT JOIN LATERAL (
                    SELECT a."InputBytes"::float8 AS bytes,
                        extract(epoch FROM a."CompletedAt" - a."AcceptedAt")::float8 AS total,
                        extract(epoch FROM (CASE WHEN a."DroppedInQueue" THEN a."CompletedAt" ELSE a."DispatchedAt" END)
                            - a."AcceptedAt")::float8 AS queue,
                        extract(epoch FROM a."CompletedAt" - a."DispatchedAt")::float8 AS processing,
                        a."FirstTokenSeconds" AS first_token
                    WHERE a."Outcome" = 'Abandoned'
                ) d ON true
                LEFT JOIN leaders ON leaders."Source" = a."Source"
            )
            SELECT bucket AS "Bucket", source AS "Source", count(*) AS "Volume",
                count(*) FILTER (WHERE "Outcome" = 'Succeeded') AS "Succeeded",
                count(*) FILTER (WHERE "Outcome" = 'Failed') AS "Failed",
                count(*) FILTER (WHERE "Outcome" = 'Abandoned') AS "Abandoned",
                sum(bytes) AS "Bytes", count(bytes) AS "Inputs",
                sum(total) AS "Total", count(total) AS "Totals",
                sum(queue) AS "Queue", count(queue) AS "Queued",
                sum(processing) AS "Processing", count(processing) AS "Processed",
                sum(first_token) AS "FirstToken", count(first_token) AS "Tokens"
            FROM counts GROUP BY bucket, source ORDER BY bucket, source
            """).ToListAsync(token);
        await snapshot.CommitAsync(token);
        var totals = Cohort.Sum(rows);
        var byBucket = rows.ToLookup(item => item.Bucket);
        return Results.Ok(new
        {
            observedAt = now, timeZone = settings.Zone.Id, start = first, end = now, nextRefreshAt = buckets[^1].RefreshAt,
            coverage = new { earliestCoveredAt = coverageStart, completeSince = collection },
            totals, lifetimeTotal = period == StatusPeriod.AllTime ? totals.Volume : (long?)null,
            sources = rows.GroupBy(item => item.Source).Select(group =>
            {
                var outcomes = Cohort.Sum(group);
                return new { source = group.Key, outcomes, share = (double)outcomes.Volume / totals.Volume };
            }).OrderByDescending(item => item.outcomes.Volume).ThenBy(item => item.source),
            buckets = buckets.Select((bucket, index) =>
            {
                var points = byBucket[index + 1].ToArray();
                var coverage = bucket.Start >= collection ? "complete" :
                    bucket.End > collection || points.Length > 0 || bucket.End > coverageStart ? "partial" : "missing";
                var count = coverage == "missing" ? null : Cohort.Sum(points);
                return new
                {
                    bucket.Start, bucket.End, bucket.Partial, coverage, totals = count,
                    sources = points.Select(point => new
                    {
                        point.Source, outcomes = Cohort.Sum([point]), share = (double)point.Volume / count!.Volume
                    })
                };
            })
        });
    }
}
