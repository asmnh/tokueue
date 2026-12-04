using System.Globalization;

namespace Tokueue.Api;

public sealed record RetentionOptions(bool Enabled, TimeSpan FulfilledAge, TimeSpan ExhaustedAge, int BatchSize, TimeSpan PollInterval)
{
    public static RetentionOptions Load(IConfigurationSection settings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        if (settings.Value is not null)
        {
            throw new InvalidOperationException($"{settings.Path} must be an object.");
        }

        string[] fields = ["Enabled", "FulfilledDays", "ExhaustedDays", "BatchSize", "PollIntervalSeconds"];
        var values = fields.ToDictionary(field => $"{settings.Path}:{field}", field => settings[field], StringComparer.OrdinalIgnoreCase);
        foreach (var field in settings.GetChildren())
        {
            if (!values.ContainsKey(field.Path) || field.Value is null || field.GetChildren().Any())
            {
                throw new InvalidOperationException($"Invalid retention setting '{field.Path}'.");
            }
        }

        var overridden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in overrides)
        {
            if (!values.ContainsKey(key) || !overridden.Add(key))
            {
                throw new InvalidOperationException($"Invalid or duplicate retention override '{key}'.");
            }
            values[key] = value;
        }

        var enabled = false;
        if (values[$"{settings.Path}:Enabled"] is { } configured && !bool.TryParse(configured, out enabled))
        {
            throw new InvalidOperationException($"{settings.Path}:Enabled must be true or false.");
        }

        return new RetentionOptions(enabled,
            TimeSpan.FromDays(Read("FulfilledDays", 7, 3650)), TimeSpan.FromDays(Read("ExhaustedDays", 30, 3650)),
            Read("BatchSize", 500, 5000), TimeSpan.FromSeconds(Read("PollIntervalSeconds", 3600, 86_400)));

        int Read(string field, int fallback, int maximum)
        {
            var path = $"{settings.Path}:{field}";
            if (values[path] is not { } configuredValue)
            {
                return fallback;
            }
            if (!int.TryParse(configuredValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
                value < 1 || value > maximum)
            {
                throw new InvalidOperationException($"{path} must be an integer between 1 and {maximum}.");
            }
            return value;
        }
    }
}
