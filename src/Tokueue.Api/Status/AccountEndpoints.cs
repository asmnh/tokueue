using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal static class AccountEndpoints
{
    internal sealed record Grant(bool GlobalAdmin, Guid[] KeyIds);
    internal sealed record KeySettings(string Name, string? RequestValidator, string? ResponseValidator, bool AllowWithoutVerification)
    {
        public bool Valid => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 100 &&
            ValidUrl(RequestValidator) && ValidUrl(ResponseValidator);

        private static bool ValidUrl(string? url) =>
            url is null || url.Length <= 2048 && CallbackDestinationPolicy.TryCallbackUrl(url, out _);

        public void Apply(ApiKey key)
        {
            key.Name = Name.Trim();
            key.RequestValidator = RequestValidator;
            key.ResponseValidator = ResponseValidator;
            key.AllowWithoutVerification = AllowWithoutVerification;
        }
    }

    internal static void MapAccounts(this RouteGroupBuilder api)
    {
        api.MapGet("/me", (DashboardAccess access) => access.User);
        api.MapGet("/keys", (DashboardAccess access, TokueueDbContext db, CancellationToken token) =>
            db.ApiKeys.Where(k => k.RevokedAt == null && (access.Admin || access.Keys.Contains(k.Id)))
                .OrderBy(k => k.CreatedAt).Select(k => new
                {
                    k.Id, k.Name, k.CreatedAt, readable = k.EncryptedSecret != null,
                    requestValidator = access.Admin ? k.RequestValidator : null,
                    responseValidator = access.Admin ? k.ResponseValidator : null,
                    allowWithoutVerification = access.Admin && k.AllowWithoutVerification
                }).ToListAsync(token));
        api.MapGet("/keys/{id:guid}/secret", async Task<IResult> (Guid id, DashboardAccess access,
            TokueueDbContext db, KeySecrets secrets, CancellationToken token) =>
        {
            if (!access.Admin && !access.Keys.Contains(id)) return Results.Forbid();
            var encrypted = await db.ApiKeys.Where(k => k.Id == id && k.RevokedAt == null)
                .Select(k => k.EncryptedSecret).SingleOrDefaultAsync(token);
            return encrypted is null ? Results.NotFound() : Results.Ok(new { secret = secrets.Reveal(id, encrypted) });
        });

        var admin = api.MapGroup("");
        admin.AddEndpointFilter((context, next) => context.HttpContext.RequestServices.GetRequiredService<DashboardAccess>().Admin
            ? next(context) : ValueTask.FromResult<object?>(Results.Forbid()));
        admin.MapGet("/accounts", (TokueueDbContext db, DashboardAuth auth, CancellationToken token) =>
            DashboardAccess.Users(db, auth.Authority).ToListAsync(token));
        admin.MapPut("/accounts/{id:guid}", UpdateAccount);
        admin.MapPost("/keys", async Task<IResult> (KeySettings settings, TokueueDbContext db, KeySecrets secrets, CancellationToken token) =>
        {
            if (!settings.Valid) return Results.BadRequest();
            var key = secrets.Generate();
            settings.Apply(key);
            db.ApiKeys.Add(key);
            await db.SaveChangesAsync(token);
            return Results.Created($"/api/status/v1/keys/{key.Id}", new { key.Id });
        });
        admin.MapPost("/keys/{id:guid}/rotate", async Task<IResult> (Guid id, TokueueDbContext db, KeySecrets secrets, CancellationToken token) =>
        {
            var credential = secrets.GenerateCredential(id);
            var updated = await db.ApiKeys.Where(k => k.Id == id && k.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(k => k.Verifier, credential.Verifier)
                    .SetProperty(k => k.EncryptedSecret, credential.EncryptedSecret), token);
            return updated == 1 ? Results.NoContent() : Results.NotFound();
        });
        admin.MapPost("/keys/{id:guid}/revoke", async Task<IResult> (Guid id, TokueueDbContext db, CancellationToken token) =>
        {
            var updated = await db.ApiKeys.Where(k => k.Id == id && k.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(k => k.RevokedAt, DateTimeOffset.UtcNow)
                    .SetProperty(k => k.EncryptedSecret, (byte[]?)null), token);
            return updated == 1 ? Results.NoContent() : Results.NotFound();
        });
        admin.MapPut("/keys/{id:guid}", async Task<IResult> (Guid id, KeySettings settings, TokueueDbContext db, CancellationToken token) =>
        {
            if (!settings.Valid) return Results.BadRequest();
            var key = await db.ApiKeys.SingleOrDefaultAsync(k => k.Id == id && k.RevokedAt == null, token);
            if (key is null) return Results.NotFound();
            settings.Apply(key);
            await db.SaveChangesAsync(token);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> UpdateAccount(Guid id, Grant grant, DashboardAccess access,
        TokueueDbContext db, DashboardAuth auth, CancellationToken token)
    {
        if (id == access.User.Id || grant.KeyIds is null || grant.GlobalAdmin && grant.KeyIds.Length != 0)
            return Results.BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "Accounts" IN SHARE ROW EXCLUSIVE MODE""", token);
        if (!await db.Accounts.AnyAsync(a => a.Id == access.User.Id && a.GlobalAdmin, token)) return Results.Forbid();
        var user = await db.Accounts.Include(a => a.Keys).SingleOrDefaultAsync(a => a.Id == id && a.Issuer == auth.Authority, token);
        if (user is null) return Results.NotFound();
        var keys = await db.ApiKeys.Where(k => grant.KeyIds.Contains(k.Id) && k.RevokedAt == null).ToListAsync(token);
        if (keys.Count != grant.KeyIds.Length) return Results.BadRequest();
        user.GlobalAdmin = grant.GlobalAdmin;
        user.Keys.Clear();
        user.Keys.AddRange(keys);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return Results.NoContent();
    }
}
