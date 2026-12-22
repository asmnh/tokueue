using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Tokueue.Api.Status;
using Xunit;

namespace Tokueue.Api.Tests;

public sealed class AccountTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("bad")]
    [InlineData("AQID")]
    public void Keys_require_a_full_encryption_secret(string? key)
    {
        using var config = new ConfigurationManager();
        config["ApiKeys:EncryptionKey"] = key;
        Assert.Throws<CryptographicException>(() => new KeySecrets(config).Generate());
    }

    [Fact]
    public void Keys_are_random_authenticated_and_bound_to_their_record()
    {
        using var config = new ConfigurationManager();
        config["ApiKeys:EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var secrets = new KeySecrets(config);
        var key = secrets.Generate();
        var secret = secrets.Reveal(key.Id, key.EncryptedSecret!);
        Assert.Equal(key.Verifier, Tokueue.Api.BootstrapCredential.CreateVerifier(secret));
        var replacement = secrets.GenerateCredential(key.Id);
        var rotated = secrets.Reveal(key.Id, replacement.EncryptedSecret);
        Assert.NotEqual(secret, rotated);
        Assert.Equal(replacement.Verifier, Tokueue.Api.BootstrapCredential.CreateVerifier(rotated));
        Assert.NotEqual(key.Verifier, secrets.Generate().Verifier);
        Assert.ThrowsAny<CryptographicException>(() => secrets.Reveal(Guid.NewGuid(), key.EncryptedSecret!));
        Assert.ThrowsAny<CryptographicException>(() => secrets.Reveal(key.Id, []));
        key.EncryptedSecret![0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => secrets.Reveal(key.Id, key.EncryptedSecret));
    }

    [Theory]
    [InlineData("https://id.test", "client", "project", true)]
    [InlineData("http://id.test", "client", "project", false)]
    [InlineData("https://id.test", "", "project", false)]
    [InlineData("https://id.test", "client", "", false)]
    [InlineData("https://id.test", "client", "client", false)]
    [InlineData("https://user@id.test", "client", "project", false)]
    [InlineData("https://id.test#x", "client", "project", false)]
    [InlineData("https://id.test?q", "client", "project", false)]
    public void Configuration_requires_https_and_distinct_audience(string authority, string client, string audience, bool expected) =>
        Assert.Equal(expected, new DashboardAuth(authority, client, audience).Configured);

    [Theory]
    [InlineData("ok", null, null, true)]
    [InlineData("ok", "http://local/test", "https://check.example", true)]
    [InlineData("ok", "file:///tmp", null, false)]
    [InlineData("ok", null, "https://user:pw@check.example", false)]
    [InlineData(" ", null, null, false)]
    public void Key_settings_require_name_and_http_endpoints(string name, string? before, string? after, bool expected) =>
        Assert.Equal(expected, new AccountEndpoints.KeySettings(name, before, after, false).Valid);
}
