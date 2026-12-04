using System.Text;
using System.Text.Json;
using Tokueue.Scheduler;

namespace Tokueue.Api;

public static class RequestDemand
{
    public static InferenceDemand Measure(JsonElement body, string requestBody)
    {
        long textBytes = 0;
        var overhead = 8;
        foreach (var message in body.GetProperty("messages").EnumerateArray())
        {
            overhead += 4;
            foreach (var property in message.EnumerateObject())
            {
                textBytes += property.Name switch
                {
                    "role" => 0,
                    "content" => TextBytes(property.Value),
                    _ => Encoding.UTF8.GetByteCount(property.Value.GetRawText())
                };
            }
        }

        if (body.TryGetProperty("tools", out var tools) && tools.ValueKind != JsonValueKind.Null)
        {
            textBytes += Encoding.UTF8.GetByteCount(tools.GetRawText());
        }

        var requested = body.TryGetProperty("max_completion_tokens", out var limit) && limit.ValueKind != JsonValueKind.Null
            ? limit
            : body.TryGetProperty("max_tokens", out var legacyLimit) ? legacyLimit : default;
        int? completionTokens = requested.ValueKind == JsonValueKind.Number && requested.TryGetInt32(out var count) && count > 0
            ? count
            : null;

        var promptTokens = (int)Math.Min(int.MaxValue, (textBytes + 3) / 4 + overhead);
        return new InferenceDemand(Encoding.UTF8.GetByteCount(requestBody), promptTokens, completionTokens);
    }

    private static long TextBytes(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return Encoding.UTF8.GetByteCount(content.GetString()!);
        }
        if (content.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        return content.EnumerateArray().Where(part => part.GetProperty("type").ValueEquals("text"))
            .Sum(part => (long)Encoding.UTF8.GetByteCount(part.GetProperty("text").GetString()!));
    }
}
