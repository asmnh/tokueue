using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Tokueue.IntegrationTests;

internal static class DashboardIdentity
{
    private const string Issuer = "https://issuer.example";
    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };
    private static readonly string EncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static void Configure(IWebHostBuilder host)
    {
        host.UseSetting("Oidc:Authority", Issuer);
        host.UseSetting("Oidc:ClientId", "browser");
        host.UseSetting("Oidc:Audience", "project");
        host.UseSetting("ApiKeys:EncryptionKey", EncryptionKey);
        host.ConfigureTestServices(services => services.Configure<JwtBearerOptions>("Bearer", options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer, SigningKeys = { SigningKey } };
        }));
    }

    public static void Login(this HttpClient client, string subject = "owner", string audience = "project",
        string issuer = Issuer, string application = "browser", int seconds = 300)
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer, Audience = audience, Expires = DateTime.UtcNow.AddSeconds(seconds),
            NotBefore = DateTime.UtcNow.AddHours(-1), IssuedAt = DateTime.UtcNow.AddHours(-1),
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["azp"] = application },
            SigningCredentials = new(SigningKey, SecurityAlgorithms.RsaSha256)
        });
        client.DefaultRequestHeaders.Remove("X-Tokueue-Dashboard");
        client.DefaultRequestHeaders.Add("X-Tokueue-Dashboard", "1");
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    }
}
