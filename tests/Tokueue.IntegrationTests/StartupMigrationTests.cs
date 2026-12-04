using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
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
                    builder.UseUrls("http://127.0.0.1:0");
                    builder.UseSetting("ConnectionStrings:Postgres", connectionString);
                    builder.UseSetting("Bootstrap:ApiKey", "migration-integration-key");
                });
            using var client = api.CreateClient();
            api.Services.GetRequiredService<IInferenceMachineClient>().Should().BeOfType<LlamaCppMachineClient>();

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
            migrations.Should().OnlyHaveUniqueItems();
        }
    }
}
