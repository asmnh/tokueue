using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Tokueue.Api;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class CallbackTransportTests
{
    private static readonly Guid Submission = Guid.Parse("ea7822e9-d261-49e1-ac69-701ce3660b0e");
    private static readonly Guid Delivery = Guid.Parse("b66ba6fd-de21-4739-8c14-927bf95cf68d");
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;
    private const string Json = """{"choices":[]}""";

    [Fact]
    public async Task Pins_the_socket_without_resolving_the_hostname_and_posts_only_callback_headers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = $"http://unresolvable.invalid:{port}/receive?token=private";
        var networkLookups = 0;
        var transport = Transport(endpoint, "::1/128,127.0.0.0/8", resolve: (host, _) =>
        {
            host.Should().Be("unresolvable.invalid");
            Interlocked.Increment(ref networkLookups);
            return Task.FromResult(new[] { IPAddress.IPv6Loopback, IPAddress.Parse("::ffff:127.0.0.1") });
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var telemetry = new HttpEvents();
        using var trace = new Activity("incoming").SetIdFormat(ActivityIdFormat.W3C)
            .AddBaggage("untrusted", "do-not-propagate").Start();
        var pendingSend = transport.SendAsync(endpoint, Submission, Delivery, Json, deadline.Token);

        var accepting = listener.AcceptTcpClientAsync(deadline.Token).AsTask();
        if (await Task.WhenAny(accepting, pendingSend) == pendingSend)
        {
            throw new InvalidOperationException($"Callback completed before connecting ({(await pendingSend).Outcome}).");
        }
        using var peer = await accepting;
        var request = await ReadRequest(peer, deadline.Token);
        request.Target.Should().Be("POST /receive?token=private HTTP/1.1");
        request.Headers["Host"].Should().Be($"unresolvable.invalid:{port}");
        request.Headers["X-Tokueue-Submission-Id"].Should().Be(Submission.ToString());
        request.Headers["X-Tokueue-Delivery-Id"].Should().Be(Delivery.ToString());
        request.Headers["Content-Type"].Should().StartWith("application/json");
        request.Headers.Keys.Should().NotContain(["Authorization", "Proxy-Authorization", "Cookie", "traceparent", "baggage"]);
        request.Body.Should().Be(Json);
        await Reply(peer, 204, deadline.Token);

        var result = await pendingSend;
        result.Should().Be(new CallbackSendResult(CallbackSendOutcome.Response, HttpStatusCode.NoContent));
        networkLookups.Should().Be(1);
        telemetry.QueryFields.Should().Contain(field => field.StartsWith("/receive", StringComparison.Ordinal));
        telemetry.QueryFields.Should().NotContain(field => field.Contains("private", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Returns_redirect_status_without_following_it_or_waiting_for_the_body()
    {
        using var recipient = new TcpListener(IPAddress.Loopback, 0);
        using var redirected = new TcpListener(IPAddress.Loopback, 0);
        recipient.Start();
        redirected.Start();
        var target = $"http://127.0.0.1:{((IPEndPoint)redirected.LocalEndpoint).Port}/elsewhere";
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)recipient.LocalEndpoint).Port}/callback";
        var transport = Transport(endpoint);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        var pendingSend = transport.SendAsync(endpoint, Submission, Delivery, Json, deadline.Token);
        using var peer = await recipient.AcceptTcpClientAsync(deadline.Token);
        await ReadRequest(peer, deadline.Token);
        await peer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {target}\r\nContent-Length: 1000000000\r\n\r\n"), deadline.Token);

        (await pendingSend).Should().Be(new CallbackSendResult(CallbackSendOutcome.Response, HttpStatusCode.TemporaryRedirect));
        redirected.Pending().Should().BeFalse();
    }

    [Fact]
    public async Task A_new_DNS_answer_outside_the_configured_network_is_refused_before_sending()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://unresolvable.invalid:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        var lookupCount = 0;
        var transport = Transport(endpoint, "127.0.0.0/8", resolve: (_, _) =>
        {
            var answers = Interlocked.Increment(ref lookupCount) == 1
                ? new[] { IPAddress.IPv6Loopback, IPAddress.Loopback }
                : new[] { IPAddress.Any, IPAddress.IPv6Loopback };
            return Task.FromResult(answers);
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        var first = transport.SendAsync(endpoint, Submission, Delivery, Json, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        await ReadRequest(peer, deadline.Token);
        await Reply(peer, 204, deadline.Token);
        (await first).Should().Be(new CallbackSendResult(CallbackSendOutcome.Response, HttpStatusCode.NoContent));

        var rebound = await transport.SendAsync(endpoint, Submission, Delivery, Json, deadline.Token);
        rebound.Should().Be(new CallbackSendResult(CallbackSendOutcome.DestinationDenied));
        lookupCount.Should().Be(2);
        listener.Pending().Should().BeFalse();
    }

    [Fact]
    public async Task An_answer_outside_the_allowlist_never_opens_a_socket_even_when_a_receiver_is_reachable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://unresolvable.invalid:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        var transport = Transport(endpoint, "192.0.2.0/24", resolve: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));

        var result = await transport.SendAsync(endpoint, Submission, Delivery, Json, TestCancellation);

        result.Should().Be(new CallbackSendResult(CallbackSendOutcome.DestinationDenied));
        listener.Pending().Should().BeFalse();
    }

    [Fact]
    public async Task A_named_endpoint_can_use_the_system_resolver_and_a_configured_subnet()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var pendingSend = Transport(endpoint, "127.0.0.0/8").SendAsync(
            endpoint, Submission, Delivery, Json, deadline.Token);

        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        await ReadRequest(peer, deadline.Token);
        await Reply(peer, 202, deadline.Token);

        (await pendingSend).Should().Be(new CallbackSendResult(CallbackSendOutcome.Response, HttpStatusCode.Accepted));
    }

    [Fact]
    public async Task DNS_failure_is_retryable_and_does_not_disclose_the_resolver_error()
    {
        const string endpoint = "http://unresolvable.invalid/callback?token=private";
        var transport = Transport(endpoint, resolve: (_, _) =>
            Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        var result = await transport.SendAsync(endpoint, Submission, Delivery, Json, TestCancellation);

        result.Should().Be(new CallbackSendResult(CallbackSendOutcome.TransportFailure));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_deadline_covers_DNS_and_distinguishes_caller_cancellation(bool callerCancels)
    {
        const string endpoint = "http://unresolvable.invalid/callback";
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = Transport(endpoint, timeoutMs: callerCancels ? 30000 : 100, resolve: async (_, token) =>
        {
            lookupStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        });
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        caller.CancelAfter(TimeSpan.FromSeconds(10));
        var pending = transport.SendAsync(endpoint, Submission, Delivery, Json, caller.Token);
        await lookupStarted.Task.WaitAsync(caller.Token);

        if (callerCancels)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            (await pending).Should().Be(new CallbackSendResult(CallbackSendOutcome.TimedOut));
        }
    }

    [Fact]
    public async Task HTTPS_uses_the_configured_hostname_for_TLS_and_rejects_an_untrusted_certificate()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"https://unresolvable.invalid:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=unresolvable.invalid", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1));

        var transport = Transport(endpoint, resolve: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var pendingSend = transport.SendAsync(endpoint, Submission, Delivery, Json, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = new SslStream(peer.GetStream());
        string? serverName = null;
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = (_, host) =>
            {
                serverName = host;
                return certificate;
            }
        };
        try
        {
            // Depending on the TLS provider, the server may observe the peer alert during or after the handshake.
            await stream.AuthenticateAsServerAsync(options, deadline.Token);
        }
        catch (Exception error) when (error is IOException or AuthenticationException)
        {
        }

        serverName.Should().Be("unresolvable.invalid");
        (await pendingSend).Should().Be(new CallbackSendResult(CallbackSendOutcome.TransportFailure));
    }

    [Fact]
    public async Task Revoked_or_changed_legacy_destinations_are_rejected_at_send()
    {
        const string endpoint = "http://127.0.0.1:8102/hook";
        var transport = Transport(endpoint, enabled: false);

        var result = await transport.SendAsync(endpoint, Submission, Delivery, Json, TestCancellation);

        result.Should().Be(new CallbackSendResult(CallbackSendOutcome.DestinationDenied));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Own_timeout_is_classified_and_caller_cancellation_propagates(bool callerCancels)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        var transport = Transport(endpoint, timeoutMs: callerCancels ? 30000 : 1500);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        caller.CancelAfter(TimeSpan.FromSeconds(10));
        var pending = transport.SendAsync(endpoint, Submission, Delivery, Json, caller.Token);
        using var peer = await listener.AcceptTcpClientAsync(caller.Token);
        await ReadRequest(peer, caller.Token);

        if (callerCancels)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            (await pending).Should().Be(new CallbackSendResult(CallbackSendOutcome.TimedOut));
        }
    }

    [Fact]
    public async Task Exhausted_or_refused_pins_return_a_safe_transport_result()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/hook";
        listener.Stop();

        var result = await Transport(endpoint).SendAsync(endpoint, Submission, Delivery, Json, TestCancellation);

        result.Should().Be(new CallbackSendResult(CallbackSendOutcome.TransportFailure));
    }

    private sealed class HttpEvents : EventListener
    {
        public ConcurrentQueue<string> QueryFields { get; } = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Net.Http")
            {
                EnableEvents(source, EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName == "RequestStart" && eventData.Payload?[3] is string pathAndQuery)
            {
                QueryFields.Enqueue(pathAndQuery);
            }
        }
    }

    private static CallbackTransport Transport(string endpoint, string addresses = "127.0.0.1", int timeoutMs = 3000,
        bool enabled = true, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        using var configuration = new ConfigurationManager();
        configuration["Callbacks:Destinations:test:Url"] = endpoint;
        configuration["Callbacks:Destinations:test:Addresses"] = addresses;
        configuration["Callbacks:Destinations:test:Enabled"] = enabled.ToString();
        configuration["Callbacks:TimeoutMs"] = timeoutMs.ToString();
        var policy = CallbackDestinationPolicy.Load(configuration.GetSection("Callbacks"), []);
        return resolve is null ? new CallbackTransport(policy) : new CallbackTransport(policy, resolve);
    }

    private static async Task<(string Target, Dictionary<string, string> Headers, string Body)> ReadRequest(
        TcpClient peer, CancellationToken token)
    {
        using var reader = new StreamReader(peer.GetStream(), Encoding.UTF8, leaveOpen: true);
        var target = (await reader.ReadLineAsync(token))!;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
        {
            var fields = header.Split(':', 2, StringSplitOptions.TrimEntries);
            headers.Add(fields[0], fields[1]);
        }
        var body = new char[int.Parse(headers["Content-Length"])];
        await reader.ReadBlockAsync(body, token);
        return (target, headers, new string(body));
    }

    private static Task Reply(TcpClient peer, int status, CancellationToken token) =>
        peer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} Callback status\r\nContent-Length: 0\r\n\r\n"), token).AsTask();
}
