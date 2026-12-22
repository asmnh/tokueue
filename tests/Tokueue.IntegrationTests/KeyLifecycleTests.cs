using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace Tokueue.IntegrationTests;

public partial class PublicStatusTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admin_can_rotate_in_place_then_permanently_revoke_a_shared_key(bool bootstrap)
    {
        const string root = "/api/status/v1/";
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, new FleetBackend());
        using var owner = api.CreateClient();
        using var user = api.CreateClient();
        using var caller = api.CreateClient();
        owner.Login();
        user.Login("member");
        var settings = new
        {
            name = "shared", requestValidator = "https://check.example/in",
            responseValidator = "https://check.example/out", allowWithoutVerification = true
        };
        var created = await owner.PostAsJsonAsync(root + "keys", settings, token);
        var generatedId = (await created.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetGuid();
        var original = (await owner.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!;
        var id = original.Single(k => (k.GetProperty("id").GetGuid() != generatedId) == bootstrap).GetProperty("id").GetGuid();
        var path = root + "keys/" + id;
        if (bootstrap) (await owner.PutAsJsonAsync(path, settings, token)).EnsureSuccessStatusCode();
        var member = await user.GetFromJsonAsync<JsonElement>(root + "me", token);
        var account = root + "accounts/" + member.GetProperty("id").GetGuid();
        var grant = new { globalAdmin = false, keyIds = new[] { id } };
        (await owner.PutAsJsonAsync(account, grant, token)).EnsureSuccessStatusCode();

        async Task<string> Reveal() =>
            (await user.GetFromJsonAsync<JsonElement>(path + "/secret", token)).GetProperty("secret").GetString()!;
        async Task CheckCredential(string secret, HttpStatusCode expected)
        {
            caller.DefaultRequestHeaders.Authorization = new("Bearer", secret);
            Assert.Equal(expected, (await caller.GetAsync("/v1/models", token)).StatusCode);
            if (expected == HttpStatusCode.Unauthorized)
                Assert.Equal(expected, (await caller.PostAsJsonAsync("/v1/chat/completions", new { }, token)).StatusCode);
        }

        var old = bootstrap ? FleetKey : await Reveal();
        foreach (var action in new[] { "/rotate", "/revoke" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await caller.PostAsync(path + action, null, token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync(path + action, null, token)).StatusCode);
        }
        await CheckCredential(old, HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync(path + "/rotate", null, token)).StatusCode);
        await CheckCredential(old, HttpStatusCode.Unauthorized);
        var replacement = await Reveal();
        Assert.NotEqual(old, replacement);
        await CheckCredential(replacement, HttpStatusCode.OK);
        var keys = (await owner.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!;
        var rotated = Assert.Single(keys, k => k.GetProperty("id").GetGuid() == id);
        Assert.Equal(settings.name, rotated.GetProperty("name").GetString());
        Assert.Equal(settings.requestValidator, rotated.GetProperty("requestValidator").GetString());
        Assert.Equal(settings.responseValidator, rotated.GetProperty("responseValidator").GetString());
        Assert.True(rotated.GetProperty("allowWithoutVerification").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync(path + "/revoke", null, token)).StatusCode);
        await CheckCredential(replacement, HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path + "/secret", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(path + "/secret", token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(account, grant, token)).StatusCode);
        Assert.Empty((await user.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!);
        Assert.Single((await owner.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!);
        foreach (var action in new[] { "/rotate", "/revoke" })
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync(path + action, null, token)).StatusCode);
    }

    [Fact]
    public async Task Unavailable_encryption_leaves_the_old_key_valid_but_does_not_prevent_revocation()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, new FleetBackend())
            .WithWebHostBuilder(host => host.UseSetting("ApiKeys:EncryptionKey", "invalid"));
        using var owner = api.CreateClient();
        owner.Login();
        var key = Assert.Single((await owner.GetFromJsonAsync<JsonElement[]>("/api/status/v1/keys", token))!);
        var path = "/api/status/v1/keys/" + key.GetProperty("id");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await owner.PostAsync(path + "/rotate", null, token)).StatusCode);
        using var caller = api.CreateClient();
        caller.DefaultRequestHeaders.Authorization = new("Bearer", FleetKey);
        (await caller.GetAsync("/v1/models", token)).EnsureSuccessStatusCode();
        (await owner.PostAsync(path + "/revoke", null, token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await caller.GetAsync("/v1/models", token)).StatusCode);
    }
}
