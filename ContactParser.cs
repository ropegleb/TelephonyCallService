using System.Text.RegularExpressions;

namespace TelephonyCallService;

public static class ContactParser
{
    private static readonly Regex XiPattern = new(@"x-i=([^;>\s]+)", RegexOptions.Compiled);
    // bare id without the x-i= prefix, e.g. "abc123"; anything with SIP header chars is rejected
    private static readonly Regex BareIdPattern = new(@"^[^<>;@:=\s]+$", RegexOptions.Compiled);

    public static string? ExtractXi(string contact)
    {
        var match = XiPattern.Match(contact);
        if (match.Success)
            return match.Groups[1].Value;

        var trimmed = contact.Trim();
        return BareIdPattern.IsMatch(trimmed) ? trimmed : null;
    }
}
