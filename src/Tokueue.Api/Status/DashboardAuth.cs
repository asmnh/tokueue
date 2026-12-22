using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal sealed record DashboardAuth(string Authority, string ClientId, string Audience)
{
    internal static void Register(WebApplicationBuilder builder)
    {
        var config = builder.Configuration.GetSection("Oidc");
        var auth = new DashboardAuth(config["Authority"] ?? "", config["ClientId"] ?? "", config["Audience"] ?? "");
        builder.Services.AddSingleton(auth);
        builder.Services.AddScoped<DashboardAccess>();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.SaveToken = false;
            options.IncludeErrorDetails = false;
            options.Authority = auth.Configured ? auth.Authority : null;
            options.Audience = auth.Audience;
            options.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
            options.TokenValidationParameters.IgnoreTrailingSlashWhenValidatingAudience = false;
            options.Events.OnMessageReceived = context =>
            {
                if (!auth.Configured || !context.Request.Path.StartsWithSegments("/api/status/v1"))
                    context.NoResult();
                return Task.CompletedTask;
            };
            options.Events.OnTokenValidated = context =>
            {
                var user = context.Principal!;
                if (context.SecurityToken.Issuer != auth.Authority ||
                    string.IsNullOrWhiteSpace(user.FindFirst("sub")?.Value) ||
                    (user.FindFirst("azp") ?? user.FindFirst("client_id"))?.Value != auth.ClientId)
                    context.Fail("Invalid dashboard identity.");
                return Task.CompletedTask;
            };
        });
    }

    internal bool Disabled => Authority == "" && ClientId == "" && Audience == "";

    internal bool Configured => Uri.TryCreate(Authority, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" &&
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(Audience) && ClientId != Audience;
}

internal sealed record DashboardUser(Guid Id, string Subject, bool GlobalAdmin, Guid[] KeyIds);

internal sealed class DashboardAccess(TokueueDbContext database, DashboardAuth auth)
{
    internal DashboardUser User { get; private set; } = null!;
    internal bool Admin => User.GlobalAdmin;
    internal Guid[] Keys => User.KeyIds;

    internal static IQueryable<DashboardUser> Users(TokueueDbContext db, string issuer, string? subject = null) =>
        db.Accounts.Where(a => a.Issuer == issuer && (subject == null || a.Subject == subject))
            .Select(a => new DashboardUser(a.Id, a.Subject, a.GlobalAdmin,
                a.Keys.Where(k => k.RevokedAt == null).Select(k => k.Id).ToArray()));

    internal async Task LoadAsync(string? subject, CancellationToken token)
    {
        if (auth.Disabled)
        {
            User = new DashboardUser(Guid.Empty, "Shared access", true, []);
            return;
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        var query = Users(database, auth.Authority, subject);
        if (await query.SingleOrDefaultAsync(token) is { } known)
        {
            User = known;
            return;
        }

        // Serialize only first visits. Recheck after the lock for simultaneous requests from one browser.
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.Database.ExecuteSqlRawAsync("""LOCK TABLE "Accounts" IN SHARE ROW EXCLUSIVE MODE""", token);
        if (!await database.Accounts.AnyAsync(a => a.Issuer == auth.Authority && a.Subject == subject, token))
        {
            database.Accounts.Add(new Account
            {
                Issuer = auth.Authority, Subject = subject, GlobalAdmin = !await database.Accounts.AnyAsync(token)
            });
            await database.SaveChangesAsync(token);
        }
        User = await query.SingleAsync(token);
        await transaction.CommitAsync(token);
    }
}
