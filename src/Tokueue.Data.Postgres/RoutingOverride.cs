namespace Tokueue.Data.Postgres;

public sealed class RoutingOverride
{
    public required string Key { get; init; }
    public required string Value { get; set; }
}
