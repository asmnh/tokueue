using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Tokueue.Api.Status;

internal sealed partial class PublicStatus
{
    private sealed record PerformanceRow(string? Rig, string? Model, long Attempts, long ExecutionSamples, long QueueSamples,
        long FirstTokenSamples, long DecodeSamples, long OutputSamples,
        double? QueueP50, double? QueueP95, double? FirstTokenP50, double? FirstTokenP95,
        double? ExecutionP50, double? ExecutionP95, double? DecodeMedian, double? OutputTokens, double? OutputWallSeconds);
    private sealed record LoadRow(string? Rig, string? Model, long Samples, double? P50, double? P95);
    private sealed record SlotRow(string Rig, long Samples, long Known, double? Utilization);
    private sealed record TrendRow(long Bucket, long Attempts, long ExecutionSamples, long QueueSamples, long DecodeSamples,
        double? QueueP50, double? QueueP95, double? ExecutionP50, double? ExecutionP95, double? DecodeMedian);
    private sealed record Earliest(DateTimeOffset? Assignment, DateTimeOffset? Queue, DateTimeOffset? Execution,
        DateTimeOffset? FirstToken, DateTimeOffset? Decode, DateTimeOffset? Output, DateTimeOffset? ColdLoad, DateTimeOffset? Slots);

    public async Task<IResult> ModelsAsync(StatusPeriod period, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        await using var database = await DatabaseAsync(token);
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var collection = await database.StatusCoverage.Select(item => item.CollectionStartedAt).SingleAsync(token);
        var buckets = StatusPeriods.Buckets(period, now, settings.Zone, collection);
        var start = buckets[0].Start;
        var coverage = await database.Database.SqlQuery<Earliest>($"""
            SELECT min("AssignedAt") AS "Assignment",
                min("DispatchedAt") FILTER (WHERE "QueueSeconds" IS NOT NULL) AS "Queue",
                min("DispatchedAt") FILTER (WHERE "ExecutionSeconds" IS NOT NULL) AS "Execution",
                min("DispatchedAt") FILTER (WHERE "FirstTokenSeconds" IS NOT NULL) AS "FirstToken",
                min("DispatchedAt") FILTER (WHERE "DecodeTokensPerSecond" IS NOT NULL) AS "Decode",
                min("DispatchedAt") FILTER (WHERE "OutputTokens" IS NOT NULL AND "FinishedAt" > "DispatchedAt") AS "Output",
                (SELECT min("ObservedAt") FROM "StatusLoads") AS "ColdLoad",
                (SELECT min("ObservedAt") FROM "StatusSlotSamples" WHERE "Busy" IS NOT NULL) AS "Slots"
            FROM "StatusExecutions" WHERE ({access.Admin} OR "ApiKeyId" = ANY({access.Keys}))
            """).SingleAsync(token);

        var execution = await database.Database.SqlQuery<PerformanceRow>($"""
            WITH summary AS (
                SELECT "Rig", "Model", count(*) AS "Attempts",
                    count("ExecutionSeconds") AS "ExecutionSamples", count("FirstTokenSeconds") AS "FirstTokenSamples",
                    count("QueueSeconds") AS "QueueSamples", count("DecodeTokensPerSecond") AS "DecodeSamples",
                    count(*) FILTER (WHERE "OutputTokens" IS NOT NULL AND "FinishedAt" > "DispatchedAt") AS "OutputSamples",
                    percentile_cont(0.5) WITHIN GROUP (ORDER BY "QueueSeconds") AS "QueueP50",
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY "QueueSeconds") AS "QueueP95",
                    percentile_cont(0.5) WITHIN GROUP (ORDER BY "FirstTokenSeconds") AS "FirstTokenP50",
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY "FirstTokenSeconds") AS "FirstTokenP95",
                    percentile_cont(0.5) WITHIN GROUP (ORDER BY "ExecutionSeconds") AS "ExecutionP50",
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY "ExecutionSeconds") AS "ExecutionP95",
                    percentile_cont(0.5) WITHIN GROUP (ORDER BY "DecodeTokensPerSecond") AS "DecodeMedian",
                    sum("OutputTokens") FILTER (WHERE "FinishedAt" > "DispatchedAt")::double precision AS "OutputTokens",
                    range_agg(tstzrange("DispatchedAt", "FinishedAt")) FILTER
                        (WHERE "OutputTokens" IS NOT NULL AND "FinishedAt" > "DispatchedAt") AS measured
                FROM "StatusExecutions" WHERE ({access.Admin} OR "ApiKeyId" = ANY({access.Keys})) AND "AssignedAt" >= {start} AND "AssignedAt" < {now}
                GROUP BY GROUPING SETS (("Rig", "Model"), ("Rig"), ("Model"))
            )
            SELECT summary.*, (SELECT sum(extract(epoch FROM upper(span) - lower(span)))::double precision
                FROM unnest(summary.measured) AS span) AS "OutputWallSeconds"
            FROM summary
            """).ToListAsync(token);

        var loads = await database.Database.SqlQuery<LoadRow>($"""
            SELECT "Rig", "Model", count(*) AS "Samples",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "DurationSeconds") AS "P50",
                percentile_cont(0.95) WITHIN GROUP (ORDER BY "DurationSeconds") AS "P95"
            FROM "StatusLoads" WHERE "ObservedAt" >= {start} AND "ObservedAt" < {now}
            GROUP BY GROUPING SETS (("Rig", "Model"), ("Rig"), ("Model"))
            """).ToListAsync(token);

        var slotSamples = await database.Database.SqlQuery<SlotRow>($"""
            SELECT "Rig", count(*) AS "Samples", count("Busy") AS "Known",
                sum("Busy")::double precision / NULLIF(sum("Capacity") FILTER (WHERE "Busy" IS NOT NULL), 0) AS "Utilization"
            FROM "StatusSlotSamples" WHERE "ObservedAt" >= {start} AND "ObservedAt" < {now}
            GROUP BY "Rig"
            """).ToListAsync(token);
        var spans = TrendSpans(period, buckets);
        var starts = spans.Select(span => span.Start).ToArray();
        var ends = spans.Select(span => span.End).ToArray();
        var trend = await database.Database.SqlQuery<TrendRow>($"""
            SELECT bucket AS "Bucket", count(*) AS "Attempts", count("ExecutionSeconds") AS "ExecutionSamples",
                count("QueueSeconds") AS "QueueSamples", count("DecodeTokensPerSecond") AS "DecodeSamples",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "QueueSeconds") AS "QueueP50",
                percentile_cont(0.95) WITHIN GROUP (ORDER BY "QueueSeconds") AS "QueueP95",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "ExecutionSeconds") AS "ExecutionP50",
                percentile_cont(0.95) WITHIN GROUP (ORDER BY "ExecutionSeconds") AS "ExecutionP95",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "DecodeTokensPerSecond") AS "DecodeMedian"
            FROM unnest({starts}::timestamptz[], {ends}::timestamptz[]) WITH ORDINALITY AS b(start_at, end_at, bucket)
            JOIN "StatusExecutions" e ON e."AssignedAt" >= b.start_at AND e."AssignedAt" < b.end_at AND ({access.Admin} OR "ApiKeyId" = ANY({access.Keys}))
            GROUP BY bucket
            """).ToDictionaryAsync(item => item.Bucket, token);
        await snapshot.CommitAsync(token);

        var performanceByKey = execution.ToDictionary(item => (item.Rig, item.Model));
        var loadByKey = loads.ToDictionary(item => (item.Rig, item.Model));
        var slotByRig = slotSamples.ToDictionary(item => item.Rig);
        var configured = routing.Models.SelectMany(model => model.Value.Nodes.Select(node => ((string?)RigLabel(node), (string?)ModelLabel(model.Key))))
            .Concat(routing.Nodes.Keys.Select(rig => ((string?)RigLabel(rig), (string?)null)))
            .Concat(routing.Models.Keys.Select(model => ((string?)null, (string?)ModelLabel(model))));
        var keys = performanceByKey.Keys.Union(loadByKey.Keys).Union(configured)
            .Union(slotByRig.Keys.Select(rig => ((string?)rig, (string?)null)));
        return Results.Ok(new
        {
            observedAt = now, timeZone = settings.Zone.Id, start, end = now, nextRefreshAt = buckets[^1].RefreshAt,
            collectionStartedAt = collection, earliestCoveredAt = coverage,
            trend = spans.Select((span, index) =>
            {
                var value = trend.GetValueOrDefault(index + 1);
                var attempts = value?.Attempts ?? 0;
                return new
                {
                    span.Start, span.End, span.Partial, attempts,
                    queueWait = Distribution(value?.QueueP50, value?.QueueP95, value?.QueueSamples ?? 0, attempts),
                    execution = Distribution(value?.ExecutionP50, value?.ExecutionP95, value?.ExecutionSamples ?? 0, attempts),
                    decode = new
                    {
                        medianTokensPerSecond = value?.DecodeMedian, samples = value?.DecodeSamples ?? 0,
                        coverage = Share(value?.DecodeSamples ?? 0, attempts)
                    }
                };
            }),
            rows = keys.OrderBy(key => key.Item1).ThenBy(key => key.Item2).Select(key =>
            {
                var measured = performanceByKey.GetValueOrDefault(key);
                var load = loadByKey.GetValueOrDefault(key);
                var slot = key.Item1 is { } rig && key.Item2 is null ? slotByRig.GetValueOrDefault(rig) : null;
                var attempts = measured?.Attempts ?? 0;
                var slotSampleMinutes = Math.Max(0, Math.Ceiling((now - (start > collection ? start : collection)).TotalMinutes));
                return new
                {
                    rig = key.Item1, model = key.Item2, attempts,
                    queueWait = Distribution(measured?.QueueP50, measured?.QueueP95, measured?.QueueSamples ?? 0, attempts),
                    firstToken = Distribution(measured?.FirstTokenP50, measured?.FirstTokenP95, measured?.FirstTokenSamples ?? 0, attempts),
                    execution = Distribution(measured?.ExecutionP50, measured?.ExecutionP95, measured?.ExecutionSamples ?? 0, attempts),
                    decode = new
                    {
                        medianTokensPerSecond = measured?.DecodeMedian, samples = measured?.DecodeSamples ?? 0,
                        coverage = Share(measured?.DecodeSamples ?? 0, attempts)
                    },
                    aggregate = new
                    {
                        outputTokens = measured?.OutputTokens, wallSeconds = measured?.OutputWallSeconds,
                        tokensPerSecond = measured?.OutputWallSeconds > 0 ? measured.OutputTokens / measured.OutputWallSeconds : null,
                        samples = measured?.OutputSamples ?? 0, coverage = Share(measured?.OutputSamples ?? 0, attempts)
                    },
                    coldLoad = new { count = load?.Samples ?? 0, p50Seconds = load?.P50, p95Seconds = load?.P95 },
                    slots = key.Item1 is not null && key.Item2 is null ? new
                    {
                        sampleCount = slot?.Samples ?? 0, knownSamples = slot?.Known ?? 0, expectedSampleMinutes = slotSampleMinutes,
                        coverage = slotSampleMinutes > 0 ? Math.Min(1, (slot?.Known ?? 0) / slotSampleMinutes) : (double?)null,
                        utilization = slot?.Utilization
                    } : null
                };
            })
        });
    }

    private StatusBucket[] TrendSpans(StatusPeriod period, StatusBucket[] buckets)
    {
        IEnumerable<IEnumerable<StatusBucket>> groups = period switch
        {
            StatusPeriod.Last24Hours => buckets.Chunk(12),
            StatusPeriod.Today => buckets.GroupBy(bucket =>
            {
                var local = TimeZoneInfo.ConvertTime(bucket.Start, settings.Zone);
                return (local.Hour, local.Offset);
            }),
            StatusPeriod.Week => buckets.GroupBy(bucket => TimeZoneInfo.ConvertTime(bucket.Start, settings.Zone).Date),
            _ => buckets.Chunk(1)
        };
        return groups.Select(group =>
        {
            var last = group.Last();
            return new StatusBucket(group.First().Start, last.End, last.Partial, last.RefreshAt);
        }).ToArray();
    }

    private static double? Share(long samples, long total) => total > 0 ? (double)samples / total : null;

    private static object Distribution(double? median, double? p95, long samples, long attempts) =>
        new { p50Seconds = median, p95Seconds = p95, samples, coverage = Share(samples, attempts) };
}
