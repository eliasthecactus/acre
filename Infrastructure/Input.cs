using MimeKit;

namespace Acre.Infrastructure;

public static class Input
{
    public static bool IsMailbox(string? value) => TryMailbox(value, out _);

    internal static bool TryMailbox(string? value, out MailboxAddress address)
    {
        if (value is not null && MailboxAddress.TryParse(value, out var parsed) && parsed.Address == value && value.Contains('@'))
        {
            address = parsed;
            return true;
        }
        address = null!;
        return false;
    }

    public static string? CanonicalHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.HostNameType != UriHostNameType.Unknown && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}
