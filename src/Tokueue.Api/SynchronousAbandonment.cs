using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Data.Postgres;
using Tokueue.Scheduler;

namespace Tokueue.Api;

internal sealed class SynchronousAbandonment(
    IDbContextFactory<TokueueDbContext> factory,
    Guid instanceId,
    ILogger<SynchronousAbandonment> logger) : BackgroundService
{
    private const int BatchSize = 256;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShutdownDrain = TimeSpan.FromSeconds(2);
    private readonly Channel<Disconnect> pending =
        Channel.CreateUnbounded<Disconnect>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid submissionId, DateTimeOffset droppedAt, DispatchTiming? timing) =>
        pending.Writer.TryWrite(new(submissionId, droppedAt, timing?.Started, timing?.FirstTokenSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await pending.Reader.WaitToReadAsync(stoppingToken))
        {
            var batch = new List<Disconnect>(BatchSize);
            while (batch.Count < BatchSize && pending.Reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            await ReconcileAsync(batch, stoppingToken);
        }
    }

    private async Task ReconcileAsync(
        List<Disconnect> batch, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await using var database = await factory.CreateDbContextAsync(stoppingToken);
                await SubmissionStore.AbandonDisconnectedAsync(database, instanceId, batch, stoppingToken);
                return;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                logger.LogWarning("Unable to abandon {SubmissionCount} disconnected submissions on {RouterInstanceId} ({ErrorType}). Retrying.",
                    batch.Count, instanceId, error.GetType().Name);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        pending.Writer.TryComplete();
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(ShutdownDrain);
        try
        {
            await (ExecuteTask ?? Task.CompletedTask).WaitAsync(drain.Token);
        }
        catch (OperationCanceledException)
        {
            if (drain.IsCancellationRequested)
            {
                logger.LogWarning("The shutdown window for abandoning disconnected submissions closed on {RouterInstanceId}. Startup will recover outstanding work.",
                    instanceId);
            }
        }
        finally
        {
            await base.StopAsync(drain.Token);
        }
    }
}
