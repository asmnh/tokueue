using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tokueue.Api;

public enum CallbackSendOutcome
{
    DestinationDenied,
    Response,
    TimedOut,
    TransportFailure
}

public readonly record struct CallbackSendResult(CallbackSendOutcome Outcome, HttpStatusCode? StatusCode = null);

public sealed class CallbackTransport
{
    private readonly CallbackDestinationPolicy policy;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;

    public CallbackTransport(CallbackDestinationPolicy policy) : this(policy, Dns.GetHostAddressesAsync)
    {
    }

    internal CallbackTransport(CallbackDestinationPolicy policy, Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        this.policy = policy;
        this.resolve = resolve;
    }

    public async Task<CallbackSendResult> SendAsync(
        string destination, Guid submissionId, Guid deliveryId, string json, CancellationToken cancellationToken,
        byte[]? rejectionBody = null, string? rejectionContentType = null, int? rejectionStatus = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = policy.Find(destination);
        if (endpoint is null)
        {
            return new(CallbackSendOutcome.DestinationDenied);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(policy.Timeout);
        try
        {
            var candidates = endpoint.Literal is { } literal
                ? [literal]
                : await resolve(endpoint.Uri.IdnHost, deadline.Token);
            var approved = endpoint.Approve(candidates);
            deadline.Token.ThrowIfCancellationRequested();
            if (approved.Length == 0)
            {
                return new(CallbackSendOutcome.DestinationDenied);
            }

            // Preserve the URL hostname for HTTP and TLS, while connecting only to approved numeric addresses.
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ActivityHeadersPropagator = null,
                MaxResponseDrainSize = 0,
                ConnectCallback = (_, token) => ConnectAsync(endpoint.Uri.Port, approved, token)
            }) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Uri)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (rejectionBody is not null)
            {
                request.Content.Dispose();
                request.Content = new ByteArrayContent(rejectionBody);
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(rejectionContentType!);
                request.Headers.Add("X-Tokueue-Validator-Status", rejectionStatus.ToString());
            }
            request.Headers.Add("X-Tokueue-Submission-Id", submissionId.ToString());
            request.Headers.Add("X-Tokueue-Delivery-Id", deliveryId.ToString());

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return new(CallbackSendOutcome.Response, response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(CallbackSendOutcome.TimedOut);
        }
        catch (Exception error) when (error is HttpRequestException or SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(deadline.IsCancellationRequested ? CallbackSendOutcome.TimedOut : CallbackSendOutcome.TransportFailure);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(int port, IReadOnlyList<IPAddress> addresses, CancellationToken token)
    {
        foreach (var address in addresses)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(new IPEndPoint(address, port), token);
                var stream = new NetworkStream(socket, ownsSocket: true);
                socket = null;
                return stream;
            }
            catch (SocketException)
            {
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                socket?.Dispose();
            }
        }

        throw new HttpRequestException("No approved callback address accepted a connection.");
    }
}
