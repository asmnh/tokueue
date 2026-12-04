using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

internal sealed class SynchronousAbandonment(
    IDbContextFactory<TokueueDbContext> factory,
    Guid instanceId,
    ILogger<SynchronousAbandonment> logger) : BackgroundService
{
    private const int BatchSize = 256;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShutdownDrain = TimeSpan.FromSeconds(2);
    private readonly Channel<(Guid Id, DateTimeOffset AbandonedAt)> pending =
        Channel.CreateUnbounded<(Guid, DateTimeOffset)>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid submissionId) => pending.Writer.TryWrite((submissionId, DateTimeOffset.UtcNow));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await pending.Reader.WaitToReadAsync(stoppingToken))
        {
            var batch = new List<(Guid Id, DateTimeOffset AbandonedAt)>(BatchSize);
            while (batch.Count < BatchSize && pending.Reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            await ReconcileAsync(batch, stoppingToken);
        }
    }

    private async Task ReconcileAsync(
        List<(Guid Id, DateTimeOffset AbandonedAt)> batch, CancellationToken stoppingToken)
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
