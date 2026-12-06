using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal sealed class FleetMeasurements(IDbContextFactory<TokueueDbContext> factory, ILogger<FleetMeasurements> logger) : BackgroundService
{
    private readonly Channel<StatusLoad> loads = Channel.CreateBounded<StatusLoad>(1024);
    private readonly Channel<StatusSlots> slots = Channel.CreateBounded<StatusSlots>(1024);
    private volatile bool stopping;

    public void ObserveLoad(StatusLoad item) => Enqueue(loads.Writer, item);
    public void ObserveSlots(StatusSlots item) => Enqueue(slots.Writer, item);

    private void Enqueue<T>(ChannelWriter<T> writer, T item)
    {
        if (!writer.TryWrite(item))
        {
            logger.LogWarning("A status measurement was dropped because the persistence backlog is full.");
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RecordAsync(loads.Reader, WriteLoadsAsync, stoppingToken), RecordAsync(slots.Reader, WriteSlotsAsync, stoppingToken));

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        loads.Writer.TryComplete();
        slots.Writer.TryComplete();
        return (ExecuteTask ?? Task.CompletedTask).WaitAsync(cancellationToken);
    }

    private async Task RecordAsync<T>(ChannelReader<T> reader,
        Func<TokueueDbContext, List<T>, CancellationToken, Task<int>> write, CancellationToken stoppingToken)
    {
        await foreach (var first in reader.ReadAllAsync(stoppingToken))
        {
            var batch = new List<T> { first };
            while (batch.Count < 100 && reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var database = await factory.CreateDbContextAsync(stoppingToken);
                    await write(database, batch, stoppingToken);
                    break;
                }
                catch (Exception error) when (DispatchStore.IsStorageFailure(error))
                {
                    logger.LogWarning("Status measurement storage is unavailable ({ErrorType}).", error.GetType().Name);
                    // During shutdown, avoid retrying an unavailable database indefinitely.
                    if (stopping)
                    {
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
        }
    }

    private static Task<int> WriteLoadsAsync(TokueueDbContext database, List<StatusLoad> loads, CancellationToken token) =>
        database.Database.ExecuteSqlAsync($"""
            INSERT INTO "StatusLoads" ("Id", "ObservedAt", "Rig", "Model", "DurationSeconds")
            SELECT * FROM unnest({loads.Select(item => item.Id).ToArray()}, {loads.Select(item => item.ObservedAt).ToArray()},
                {loads.Select(item => item.Rig).ToArray()}, {loads.Select(item => item.Model).ToArray()},
                {loads.Select(item => item.DurationSeconds).ToArray()})
            ON CONFLICT DO NOTHING
            """, token);

    private static Task<int> WriteSlotsAsync(TokueueDbContext database, List<StatusSlots> slots, CancellationToken token) =>
        database.Database.ExecuteSqlAsync($"""
            INSERT INTO "StatusSlotSamples" ("ObservedAt", "Rig", "Capacity", "Busy")
            SELECT * FROM unnest({slots.Select(item => item.ObservedAt).ToArray()}, {slots.Select(item => item.Rig).ToArray()},
                {slots.Select(item => item.Capacity).ToArray()}, {slots.Select(item => item.Busy).ToArray()})
            ON CONFLICT DO NOTHING
            """, token);
}
