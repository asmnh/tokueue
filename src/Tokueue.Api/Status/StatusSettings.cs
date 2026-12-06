namespace Tokueue.Api.Status;

internal sealed record StatusSettings(TimeZoneInfo Zone)
{
    public static StatusSettings Load(IConfigurationSection options, string? timeZoneOverride)
    {
        var id = timeZoneOverride ?? options["TimeZone"] ?? "UTC";
        return new(TimeZoneInfo.FindSystemTimeZoneById(id));
    }
}
