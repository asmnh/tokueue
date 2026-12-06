using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using Tokueue.Core;
using Tokueue.Data.Postgres;
using Tokueue.InferenceClient;
using Xunit;

namespace Tokueue.IntegrationTests;

public sealed partial class CallbackDeliveryTests
{
    [Theory]
    [InlineData(false, false, "storage_unavailable")]
    [InlineData(true, false, "execution_interrupted")]
    [InlineData(false, true, null)]
    public async Task Result_storage_outage_delivers_the_durable_outcome_without_replaying_inference(
        bool restart, bool committed, string? errorCode)
    {
        const string result = """{"id":"completion","choices":[]}""";
        var received = new ConcurrentQueue<ReceivedCallback>();
        await using var receiver = await StartReceiverAsync(async context =>
        {
            received.Enqueue(await ReadCallbackAsync(context));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var destination = Destination(receiver, "/receive");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nodes = new Mock<IInferenceMachineClient>();
        nodes.Setup(client => client.ObserveAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MachineObservation(DateTimeOffset.UtcNow, MachineMode.Fixed, MachineAvailability.Ready, 1,
                [new MachineModel("local", [], MachineResidency.Loaded, TotalSlots: 1, BusySlots: 0, ContextTokens: 2048)]));
        var inference = new Mock<IInferenceClient>();
        inference.Setup(client => client.CompleteChatAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (InferenceRequest _, CancellationToken cancellationToken) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(Timeout, cancellationToken);
                return new InferenceResponse(200, result);
            });
        using var logs = new TraceLogs();
        await using var first = Start(committed ? new LoseOutcomeAcknowledgment(DisableDatabaseAsync) : null);
        using var client = first.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "callback-delivery-test-key");
        request.Headers.Add("X-Async", "true");
        request.Headers.Add("X-CallbackUrl", destination);
        request.Content = JsonContent.Create(new
        {
            model = "default",
            messages = new[] { new { role = "user", content = "Hello" } }
        });
        using var accepted = await client.SendAsync(request, TestCancellation);
        accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        var submission = (await accepted.Content.ReadFromJsonAsync<JsonElement>(TestCancellation)).GetProperty("submission_id").GetGuid();
        await started.Task.WaitAsync(Timeout, TestCancellation);
        Guid delivery;
        await using (var context = OpenDatabase())
        {
            delivery = await context.CallbackDeliveries.Where(row => row.SubmissionId == submission)
                .Select(row => row.Id).SingleAsync(TestCancellation);
        }
        try
        {
            if (!committed)
            {
                await DisableDatabaseAsync();
            }
            release.TrySetResult();
            using var timeout = new CancellationTokenSource(Timeout);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, TestCancellation);
            while (!logs.Entries.Any(entry => Equals(entry.GetValueOrDefault("SubmissionId"), submission) &&
                       Equals(entry.GetValueOrDefault("StorageOperation"), "confirm")))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token);
            }
            if (restart)
            {
                await first.DisposeAsync().AsTask().WaitAsync(Timeout, TestCancellation);
            }
        }
        finally
        {
            await postgres.EnableConnectionsAsync(connectionString, TestCancellation);
        }

        await using var second = restart ? Start(null) : null;
        using var secondClient = second?.CreateClient();
        await ObserveAsync(delivery, DeliveryStatus.Delivered);
        var outcome = await ReadOutcomeAsync(submission);
        using var json = JsonDocument.Parse(outcome!);
        if (errorCode is null)
        {
            json.RootElement.GetProperty("id").GetString().Should().Be("completion");
        }
        else
        {
            json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(errorCode);
        }
        received.Should().NotBeEmpty().And.OnlyContain(callback => callback.DeliveryId == delivery &&
            callback.SubmissionId == submission && callback.Body == outcome);
        inference.Verify(backend => backend.CompleteChatAsync(It.IsAny<InferenceRequest>(), It.IsAny<CancellationToken>()), Times.Once);

        Task DisableDatabaseAsync() => postgres.DisableConnectionsAsync(connectionString, TestCancellation);
        WebApplicationFactory<Program> Start(IInterceptor? interceptor) => CreateApi(("receiver", destination)).WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(nodes.Object);
                services.AddSingleton(inference.Object);
                if (interceptor is not null)
                {
                    services.ConfigureDbContext<TokueueDbContext>(options => options.AddInterceptors(interceptor));
                }
            });
        });
    }

    private sealed class LoseOutcomeAcknowledgment(Func<Task> disableDatabase) : DbTransactionInterceptor
    {
        private int activated;

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<DispatchAttempt>().Any(attempt => attempt.Entity.Status == DispatchStatus.Succeeded) &&
                Interlocked.Exchange(ref activated, 1) == 0)
            {
                await disableDatabase();
                throw new NpgsqlException("Lost the committed inference result acknowledgment.");
            }
        }
    }
}
