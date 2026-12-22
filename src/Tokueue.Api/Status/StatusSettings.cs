namespace Tokueue.Api.Status;

internal sealed record StatusSettings(TimeZoneInfo Zone, int RequestHistorySize)
{
    public static StatusSettings Load(IConfigurationSection options, string? timeZoneOverride)
    {
        var id = timeZoneOverride ?? options["TimeZone"] ?? "UTC";
        var size = options.GetValue("RequestHistorySize", 50);
        if (size < 0) throw new InvalidOperationException("Status:RequestHistorySize must be non-negative.");
        return new(TimeZoneInfo.FindSystemTimeZoneById(id), size);
    }
}
