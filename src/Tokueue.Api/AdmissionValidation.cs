using Tokueue.Core;

namespace Tokueue.Api;

internal static class AdmissionValidation
{
    public static bool IsIdentifier(string? value) =>
        !string.IsNullOrEmpty(value) &&
        !value.Any(character => character == ',' || char.IsWhiteSpace(character) || char.IsControl(character));

    public static bool TryParseCapabilities(string value, out Capability[] capabilities)
    {
        var tags = value.Split(',', StringSplitOptions.TrimEntries);
        capabilities = new Capability[tags.Length];
        for (var index = 0; index < tags.Length; index++)
        {
            if (!Capability.TryParse(tags[index], out capabilities[index]))
            {
                capabilities = [];
                return false;
            }
        }

        return true;
    }

    public static bool TryHttpUrl(string? value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) &&
        uri.IsWellFormedOriginalString() &&
        uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0;
}
