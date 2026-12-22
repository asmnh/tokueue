using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Tokueue.IntegrationTests;

public partial class PublicStatusTests
{
    [Fact]
    public async Task Dashboard_requires_valid_tokens_and_scopes_accounts_and_key_secrets()
    {
        var token = TestContext.Current.CancellationToken;
        var backend = new FleetBackend();
        backend.ReleaseInference.SetResult();
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, backend);
        using var owner = api.CreateClient();
        using var user = api.CreateClient();
        const string root = "/api/status/v1/";
        foreach (var endpoint in new[] { "health", "live", "running", "queue", "history", "models", "me", "accounts", "keys" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync(root + endpoint, token)).StatusCode);
        user.Login("mallory", audience: "other");
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync(root + "me", token)).StatusCode);
        user.Login("mallory", issuer: "https://other.example");
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync(root + "me", token)).StatusCode);
        user.Login("mallory", application: "another");
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync(root + "me", token)).StatusCode);
        user.Login("mallory", seconds: -60);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync(root + "me", token)).StatusCode);

        owner.Login();
        user.Login("second");
        Assert.True((await owner.GetFromJsonAsync<JsonElement>(root + "me", token)).GetProperty("globalAdmin").GetBoolean());
        var second = await user.GetFromJsonAsync<JsonElement>(root + "me", token);
        Assert.False(second.GetProperty("globalAdmin").GetBoolean());
        Assert.Empty((await user.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!);
        foreach (var endpoint in new[] { "live", "running", "queue", "history", "models" })
            Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(root + endpoint, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(root + "accounts", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync(root + "keys", new { name = "bad" }, token)).StatusCode);
        var created = await owner.PostAsJsonAsync(root + "keys", new { name = "new" }, token);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetGuid();
        var reveal = root + $"keys/{id}/secret";
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(reveal, token)).StatusCode);
        var account = root + "accounts/" + second.GetProperty("id").GetGuid();
        var grant = new { globalAdmin = false, keyIds = new[] { id } };
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(account, grant, token)).StatusCode);
        (await owner.PutAsJsonAsync(account, grant, token)).EnsureSuccessStatusCode();
        var key = (await user.GetFromJsonAsync<JsonElement>(reveal, token)).GetProperty("secret").GetString();
        Assert.DoesNotContain(key!, await user.GetStringAsync(root + "keys", token));
        using var caller = api.CreateClient();
        caller.DefaultRequestHeaders.Authorization = new("Bearer", key);
        (await caller.GetAsync("/v1/models", token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await caller.GetAsync(root + "me", token)).StatusCode);
        (await Submit(owner, "other-source", "default", token)).EnsureSuccessStatusCode();
        Assert.DoesNotContain("other-source", await user.GetStringAsync(root + "history", token));
        Assert.Contains("other-source", await owner.GetStringAsync(root + "history", token));
        var scoped = await user.GetFromJsonAsync<JsonElement>(root + "models", token);
        Assert.All(scoped.GetProperty("rows").EnumerateArray(), row => Assert.Equal(0, row.GetProperty("attempts").GetInt32()));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new { model = "default", messages = new[] { new { role = "user", content = "hi" } } })
        };
        request.Headers.Add("X-SourceSystem", "mine");
        (await caller.SendAsync(request, token)).EnsureSuccessStatusCode();
        Assert.Contains("mine", await user.GetStringAsync(root + "history", token));
        var visible = await user.GetStringAsync(root + "running?queued=true&past=true", token);
        Assert.Contains("mine", visible);
        Assert.DoesNotContain("other-source", visible);
        Assert.DoesNotContain("private-status-test", visible);
        var mine = await user.GetFromJsonAsync<JsonElement>(root + "models", token);
        Assert.Contains(mine.GetProperty("rows").EnumerateArray(), row => row.GetProperty("attempts").GetInt32() == 1);
        (await owner.PutAsJsonAsync(account, new { globalAdmin = true, keyIds = Array.Empty<Guid>() }, token)).EnsureSuccessStatusCode();
        Assert.Equal(2, (await user.GetFromJsonAsync<JsonElement[]>(root + "accounts", token))!.Length);
    }

    [Fact]
    public async Task Empty_oidc_shares_admin_without_consuming_first_login()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Postgres", connection);
            host.UseSetting("Bootstrap:ApiKey", FleetKey);
        });
        using var client = api.CreateClient();
        const string root = "/api/status/v1/";
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/api/status/oidc", token)).StatusCode);
        foreach (var endpoint in new[] { "health", "live", "keys" })
            (await client.GetAsync(root + endpoint, token)).EnsureSuccessStatusCode();
        var me = await client.GetFromJsonAsync<JsonElement>(root + "me", token);
        Assert.True(me.GetProperty("globalAdmin").GetBoolean());
        Assert.Equal(Guid.Empty, me.GetProperty("id").GetGuid());
        var id = (await client.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!.Single().GetProperty("id");
        var path = root + "keys/" + id;
        foreach (var action in new[] { "/rotate", "/revoke" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + action, null, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, new { name = "test" }, token)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Tokueue-Dashboard", "0");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + "/revoke", null, token)).StatusCode);
        client.Login("someone");
        (await client.PutAsJsonAsync(path, new { name = "test" }, token)).EnsureSuccessStatusCode();
        Assert.Equal(me.GetRawText(), await client.GetStringAsync(root + "me", token));
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(root + "accounts", token))!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/models", token)).StatusCode);
        await api.DisposeAsync();
        await using var secured = CreateFleetApi(connection, new FleetBackend());
        using var owner = secured.CreateClient();
        owner.Login();
        Assert.True((await owner.GetFromJsonAsync<JsonElement>(root + "me", token)).GetProperty("globalAdmin").GetBoolean());
    }

    [Theory]
    [InlineData("Authority", "https://issuer.example")]
    [InlineData("ClientId", "browser")]
    [InlineData("Audience", " ")]
    public async Task Partial_oidc_keeps_dashboard_closed(string setting, string value)
    {
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Postgres", connection);
            host.UseSetting("Bootstrap:ApiKey", FleetKey);
            host.UseSetting("Oidc:" + setting, value);
        });
        using var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/status/oidc", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/status/v1/me", token)).StatusCode);
    }

    [Fact]
    public async Task Simultaneous_first_logins_elect_one_admin_and_assignments_are_many_to_many()
    {
        var token = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using var api = CreateFleetApi(connection, new FleetBackend());
        const string root = "/api/status/v1/";
        async Task<JsonElement> Login(int index)
        {
            using var client = api.CreateClient();
            client.Login("user-" + (index % 3));
            return await client.GetFromJsonAsync<JsonElement>(root + "me", token);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 9).Select(Login));
        var users = results.DistinctBy(u => u.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(3, users.Length);
        var admin = Assert.Single(users, u => u.GetProperty("globalAdmin").GetBoolean());
        using var owner = api.CreateClient();
        owner.Login(admin.GetProperty("subject").GetString()!);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(root + "keys",
            new { name = "invalid", requestValidator = "file:///test" }, token)).StatusCode);
        (await owner.PostAsJsonAsync(root + "keys", new { name = "shared" }, token)).EnsureSuccessStatusCode();
        var keys = (await owner.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!;
        var ids = keys.Select(k => k.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(2, ids.Length);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(root + $"keys/{ids[0]}/secret", token)).StatusCode);
        var secretPath = root + $"keys/{ids[1]}/secret";
        var secret = await owner.GetStringAsync(secretPath, token);
        foreach (var user in users.Where(u => !u.GetProperty("globalAdmin").GetBoolean()))
        {
            var path = root + "accounts/" + user.GetProperty("id");
            (await owner.PutAsJsonAsync(path, new { globalAdmin = false, keyIds = ids }, token)).EnsureSuccessStatusCode();
        }
        foreach (var user in users.Where(u => !u.GetProperty("globalAdmin").GetBoolean()))
        {
            using var client = api.CreateClient();
            client.Login(user.GetProperty("subject").GetString()!);
            Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement[]>(root + "keys", token))!.Length);
            Assert.Equal(secret, await client.GetStringAsync(secretPath, token));
            var path = root + "accounts/" + user.GetProperty("id");
            (await owner.PutAsJsonAsync(path, new { globalAdmin = false, keyIds = Array.Empty<Guid>() }, token)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(secretPath, token)).StatusCode);
        }
        await api.DisposeAsync();
        await using var restarted = CreateFleetApi(connection, new FleetBackend());
        using var current = restarted.CreateClient();
        current.Login(admin.GetProperty("subject").GetString()!);
        Assert.Equal(secret, await current.GetStringAsync(secretPath, token));
    }
}
