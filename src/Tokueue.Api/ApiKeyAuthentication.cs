using Microsoft.EntityFrameworkCore;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

internal static class ApiKeyAuthentication
{
    public static string RequireVerifier(IHeaderDictionary headers) =>
        BootstrapCredential.RequestVerifier(headers) ?? throw InvalidKey();

    public static async Task<Guid> RequireActiveKeyAsync(
        TokueueDbContext database, string verifier, CancellationToken cancellationToken) =>
        await database.ApiKeys
            .Where(key => key.Verifier == verifier && key.RevokedAt == null)
            .Select(key => (Guid?)key.Id)
            .SingleOrDefaultAsync(cancellationToken) ?? throw InvalidKey();

    private static AdmissionException InvalidKey() =>
        new("invalid_api_key", "A valid bearer API key is required.", statusCode: StatusCodes.Status401Unauthorized);
}
