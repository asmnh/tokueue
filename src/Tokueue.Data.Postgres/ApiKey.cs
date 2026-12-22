namespace Tokueue.Data.Postgres;

public sealed class ApiKey
{
    public Guid Id { get; init; }
    public string Name { get; set; } = "Bootstrap";
    public byte[]? EncryptedSecret { get; init; }
    public string? RequestValidator { get; set; }
    public string? ResponseValidator { get; set; }
    public bool AllowWithoutVerification { get; set; }
    public required string Verifier { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class Account
{
    public Guid Id { get; init; }
    public required string Issuer { get; init; }
    public required string Subject { get; init; }
    public bool GlobalAdmin { get; set; }
    public List<ApiKey> Keys { get; } = [];
}

public sealed class DatabaseInitialization
{
    public int Id { get; init; }
    public DateTimeOffset InitializedAt { get; init; }
}
