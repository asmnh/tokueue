using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<TokueueDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<TokueueDbContext>();
    await database.Database.MigrateAsync();
}

await app.RunAsync();

public partial class Program;
