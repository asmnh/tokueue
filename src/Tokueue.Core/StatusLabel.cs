using System.Security.Cryptography;
using System.Text;

namespace Tokueue.Core;

public static class StatusLabel
{
    public static string Source(string value, bool explicitSource)
    {
        if (value.Length == 0 || !explicitSource && value == "unknown")
        {
            return "unknown";
        }

        return explicitSource ? Identifier(value, "source") : Opaque(value, "agent");
    }

    public static string Routing(string value, string kind) => Identifier(value.ToLowerInvariant(), kind);

    private static string Identifier(string value, string kind) =>
        value.Length is > 0 and <= 80 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') &&
            !value.StartsWith("source-", StringComparison.Ordinal) &&
            !value.StartsWith("agent-", StringComparison.Ordinal) &&
            !value.StartsWith("legacy-", StringComparison.Ordinal) &&
            !value.StartsWith(kind + "-", StringComparison.Ordinal)
            ? value
            : Opaque(value, kind);

    private static string Opaque(string value, string kind) =>
        kind + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 12));
}
