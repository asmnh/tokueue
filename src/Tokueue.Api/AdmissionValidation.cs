namespace Tokueue.Api;

internal static class AdmissionValidation
{
    public static bool IsIdentifier(string? value) =>
        !string.IsNullOrEmpty(value) &&
        !value.Any(character => character == ',' || char.IsWhiteSpace(character) || char.IsControl(character));

    public static bool TryHttpUrl(string? value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) &&
        uri.IsWellFormedOriginalString() &&
        uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0;
}
