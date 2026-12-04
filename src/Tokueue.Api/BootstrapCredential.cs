using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Tokueue.Api;

public static class BootstrapCredential
{
    public static string? ReadVerifier(IConfiguration configuration)
    {
        var key = configuration["Bootstrap:ApiKey"];
        var file = configuration["Bootstrap:ApiKeyFile"];
        if (key is not null && file is not null)
        {
            throw new InvalidOperationException("Set only one of Bootstrap:ApiKey and Bootstrap:ApiKeyFile.");
        }
        if (file is not null)
        {
            try
            {
                key = File.ReadAllText(file).TrimEnd('\r', '\n');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidOperationException("Bootstrap:ApiKeyFile could not be read.", error);
            }
        }

        if (key is null)
        {
            return null;
        }
        if (!IsValidKey(key))
        {
            throw new InvalidOperationException("The bootstrap API key must be a nonempty bearer token.");
        }
        return CreateVerifier(key);
    }

    public static string? RequestVerifier(IHeaderDictionary headers)
    {
        var authorization = headers.Authorization;
        if (authorization.Count != 1
            || !AuthenticationHeaderValue.TryParse(authorization[0], out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { } key
            || !IsValidKey(key))
        {
            return null;
        }

        return CreateVerifier(key);
    }

    public static string CreateVerifier(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static bool IsValidKey(string key)
    {
        var token = key.AsSpan().TrimEnd('=');
        foreach (var character in token)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '.' or '_' or '~' or '+' or '/'))
            {
                return false;
            }
        }
        return !token.IsEmpty;
    }
}
