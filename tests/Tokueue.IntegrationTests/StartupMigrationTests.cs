using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;
using Tokueue.Api;
using Tokueue.InferenceClient;
using Tokueue.LlamaCppInference;
using Xunit;

namespace Tokueue.IntegrationTests;

public class StartupMigrationTests
{
    [Fact]
    public async Task Starting_twice_on_the_same_database_applies_the_baseline_once()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
        await postgres.StartAsync(cancellationToken);
        var connectionString = postgres.GetConnectionString();

        for (var start = 0; start < 2; start++)
        {
            await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(
                builder =>
                {
                    DashboardIdentity.Configure(builder);
                    builder.UseUrls("http://127.0.0.1:0");
                    builder.UseSetting("ConnectionStrings:Postgres", connectionString);
                    builder.UseSetting("Bootstrap:ApiKey", "migration-integration-key");
                    builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["Routing:Downloads:Enabled"] = "false",
                            ["Routing:Observation:PollIntervalMs"] = "4000"
                        }));
                });
            using var client = api.CreateClient();
            client.Login();
            api.Services.GetRequiredService<IInferenceMachineClient>().Should().BeOfType<LlamaCppMachineClient>();
            api.Services.GetRequiredService<ModelDownloadOptions>().Enabled.Should().Be(start == 1);
            api.Services.GetRequiredService<RoutingConfiguration>().Observation.PollInterval.Should()
                .Be(TimeSpan.FromMilliseconds(start == 0 ? 4000 : 1900));

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var query = new NpgsqlCommand(
                """SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" """, connection);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            var migrations = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                migrations.Add(reader.GetString(0));
            }

            migrations.Should().ContainSingle(id => id.EndsWith("_InitialBaseline"));
            migrations.Should().ContainSingle(id => id.EndsWith("_Admission"));
            migrations.Should().ContainSingle(id => id.EndsWith("_SynchronousDispatch"));
            migrations.Should().ContainSingle(id => id.EndsWith("_PublicStatus"));
            migrations.Should().ContainSingle(id => id.EndsWith("_DashboardAccounts"));
            migrations.Should().OnlyHaveUniqueItems();
            var historyText = await client.GetStringAsync("/api/status/v1/history", cancellationToken);
            using var history = System.Text.Json.JsonDocument.Parse(historyText);
            history.RootElement.GetProperty("timeZone").GetString().Should().Be(start == 0 ? "UTC" : "Europe/Warsaw");
            if (start == 0)
            {
                await reader.DisposeAsync();
                await using var persistRouting = new NpgsqlCommand(
                    """
                    INSERT INTO "RoutingOverrides" ("Key", "Value")
                    VALUES ('Routing:Downloads:Enabled', 'true'), ('Routing:Observation:PollIntervalMs', '1900'),
                        ('Status:TimeZone', 'Europe/Warsaw')
                    """, connection);
                await persistRouting.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }
}
