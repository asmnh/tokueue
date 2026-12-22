using System.Net.Http.Headers;
using Tokueue.Scheduler;

namespace Tokueue.Api;

// Bind secrets to exact destinations independently of database routing overrides.
internal sealed class BackendAuthentication(IConfiguration configuration) : DelegatingHandler
{
    private static readonly string[] Paths = ["/props", "/models", "/slots", "/models/load", "/models/unload", "/v1/chat/completions"];
    private readonly Dictionary<string, AuthenticationHeaderValue> credentials = Read(configuration);

    private static Dictionary<string, AuthenticationHeaderValue> Read(IConfiguration configuration)
    {
        var result = new Dictionary<string, AuthenticationHeaderValue>(StringComparer.Ordinal);
        foreach (var entry in configuration.GetSection("BackendAuth").GetChildren())
        {
            if (!AdmissionValidation.TryHttpUrl(entry["BaseUrl"], out var address) || address!.Query.Length != 0 ||
                entry["Token"] is not { Length: > 0 } token || token.Any(c => c < 33 || c > 126))
                throw new InvalidOperationException("Invalid backend credential configuration.");
            var prefix = DispatchTarget.PhysicalNodeKey(address);
            foreach (var path in Paths)
                if (!result.TryAdd(prefix + path, new("Bearer", token)))
                    throw new InvalidOperationException("Duplicate backend credential destination.");
        }
        return result;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var destination = request.RequestUri!.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        if (credentials.TryGetValue(destination, out var authorization))
            request.Headers.Authorization = authorization;
        return base.SendAsync(request, cancellationToken);
    }
}
