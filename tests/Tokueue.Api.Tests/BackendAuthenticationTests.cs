using Microsoft.Extensions.Configuration;
using Tokueue.Api;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class BackendAuthenticationTests
{
    [Fact]
    public async Task Only_machine_and_chat_paths_at_the_exact_pinned_prefix_receive_the_secret()
    {
        using var settings = new ConfigurationManager();
        settings["BackendAuth:a:BaseUrl"] = "https://router.example/api/";
        settings["BackendAuth:a:Token"] = "fixture";
        using var client = new HttpClient(new BackendAuthentication(settings) { InnerHandler = new Echo() });
        var token = TestContext.Current.CancellationToken;
        foreach (var path in new[] { "models", "models/load", "models/unload", "props", "slots?autoload=0", "v1/chat/completions" })
            Assert.Equal("Bearer fixture", await client.GetStringAsync("https://router.example/api/" + path, token));
        foreach (var url in new[] { "https://other.example/api/models", "http://router.example/api/slots",
                     "https://router.example/api/other", "https://router.example/another/models" })
            Assert.Equal("", await client.GetStringAsync(url, token));
        settings["BackendAuth:b:BaseUrl"] = "https://router.example/api";
        settings["BackendAuth:b:Token"] = "bad\nvalue";
        Assert.Throws<InvalidOperationException>(() => new BackendAuthentication(settings));
        settings["BackendAuth:b:Token"] = "fixture2";
        Assert.Throws<InvalidOperationException>(() => new BackendAuthentication(settings));
    }

    private sealed class Echo : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(request.Headers.Authorization?.ToString() ?? "") });
    }
}
