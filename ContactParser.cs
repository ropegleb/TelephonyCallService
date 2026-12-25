using System.Text.RegularExpressions;

namespace TelephonyCallService;

public static class ContactParser
{
    private static readonly Regex XiPattern = new(@"(?:^|[;?&\s])x-i=([^;>\s&]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // bare id without the x-i= prefix, e.g. "abc123"; anything with SIP header chars is rejected
    private static readonly Regex BareIdPattern = new(@"^[^<>;@:=\s]+$", RegexOptions.Compiled);

    public static string? ExtractHeaderXi(string contact)
    {
        var match = XiPattern.Match(contact);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string? ExtractXi(string contact)
    {
        var xi = ExtractHeaderXi(contact);
        if (xi is not null) return xi;

        var trimmed = contact.Trim();
        return BareIdPattern.IsMatch(trimmed) ? trimmed : null;
    }
}
