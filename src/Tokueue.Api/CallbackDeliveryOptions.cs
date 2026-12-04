using System.Globalization;
using Tokueue.Core;
using Tokueue.Data.Postgres;

namespace Tokueue.Api;

public sealed record CallbackDeliveryOptions(
    int MaxAttempts, int MaxConcurrentReceivers, TimeSpan PollInterval, TimeSpan InitialBackoff, TimeSpan MaxBackoff)
{
    public static CallbackDeliveryOptions Load(
        IConfigurationSection settings, IEnumerable<KeyValuePair<string, string>> overrides)
    {
        if (settings.Value is not null)
        {
            throw new InvalidOperationException($"Invalid callback delivery setting '{settings.Path}'.");
        }

        string[] fields = ["MaxAttempts", "MaxConcurrentReceivers", "PollIntervalMs", "InitialBackoffMs", "MaxBackoffMs"];
        var values = fields.ToDictionary(field => $"{settings.Path}:{field}", field => settings[field], StringComparer.OrdinalIgnoreCase);
        foreach (var field in settings.GetChildren())
        {
            if (!values.ContainsKey(field.Path) || field.Value is null || field.GetChildren().Any())
            {
                throw new InvalidOperationException($"Invalid callback delivery setting '{field.Path}'.");
            }
        }

        var overridden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in overrides)
        {
            if (!values.ContainsKey(key) || !overridden.Add(key))
            {
                throw new InvalidOperationException($"Invalid or duplicate callback delivery override '{key}'.");
            }
            values[key] = value;
        }

        var initialBackoff = Read("InitialBackoffMs", 10, 86_400_000, defaultValue: 1_000);
        return new CallbackDeliveryOptions(
            Read("MaxAttempts", 1, 32, defaultValue: 8), Read("MaxConcurrentReceivers", 1, 64, defaultValue: 4),
            TimeSpan.FromMilliseconds(Read("PollIntervalMs", 10, 60_000, defaultValue: 250)),
            TimeSpan.FromMilliseconds(initialBackoff), TimeSpan.FromMilliseconds(Read("MaxBackoffMs", initialBackoff, 86_400_000, defaultValue: 60_000)));

        int Read(string field, int minimum, int maximum, int defaultValue)
        {
            var path = $"{settings.Path}:{field}";
            var value = defaultValue;
            if ((values[path] is { } configured && !int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) ||
                value < minimum || value > maximum)
            {
                throw new InvalidOperationException($"{path} must be an integer between {minimum} and {maximum}.");
            }
            return value;
        }
    }

    public CallbackDeliveryUpdate Resolve(CallbackSendResult result, int attemptNumber, DateTimeOffset resolvedAt)
    {
        var code = (int?)result.StatusCode;
        if (result.Outcome == CallbackSendOutcome.Response && code is >= 200 and <= 299)
        {
            return new CallbackDeliveryUpdate(DeliveryStatus.Delivered, null, resolvedAt, null);
        }

        var (retryable, error) = result.Outcome switch
        {
            CallbackSendOutcome.Response when code is int status =>
                (status is 408 or 429 or >= 500 and <= 599, $"http_{status.ToString(CultureInfo.InvariantCulture)}"),
            CallbackSendOutcome.TimedOut => (true, "timeout"),
            CallbackSendOutcome.TransportFailure => (true, "transport_failure"),
            CallbackSendOutcome.DestinationDenied => (false, "destination_denied"),
            _ => throw new InvalidOperationException("Invalid callback transport result.")
        };
        if (!retryable || attemptNumber >= MaxAttempts)
        {
            return new CallbackDeliveryUpdate(DeliveryStatus.Exhausted, null, resolvedAt, error);
        }

        var delay = TimeSpan.FromMilliseconds(Math.Min(
            InitialBackoff.TotalMilliseconds * Math.Pow(2, attemptNumber - 1), MaxBackoff.TotalMilliseconds));
        return new CallbackDeliveryUpdate(DeliveryStatus.Pending, resolvedAt + delay, null, error);
    }
}
