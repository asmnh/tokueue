namespace Tokueue.Data.Postgres;

public sealed class ApiKey
{
    public Guid Id { get; init; }
    public required string Verifier { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class DatabaseInitialization
{
    public int Id { get; init; }
    public DateTimeOffset InitializedAt { get; init; }
}
