using System.Text.RegularExpressions;

namespace AirBridge.Server.Security;

/// <summary>
/// Last line of defence for log files: whatever a message or exception contains, file-system paths,
/// the user's account name and download links are masked before anything is written. (Log calls
/// themselves never include file names, keys, tokens or PINs; this also catches text inside
/// exception messages from the operating system.)
/// </summary>
public static partial class LogScrubber
{
    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\)[^\r\n""'<>|*?]*", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPath();

    [GeneratedRegex(@"(?<![\w.])/(?:home|Users|tmp|var|private|mnt|media|Volumes|root|opt|etc)/[^\s""'<>]*", RegexOptions.CultureInvariant)]
    private static partial Regex UnixPath();

    [GeneratedRegex(@"/dl/[A-Za-z0-9_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Ticket();

    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = WindowsPath().Replace(text, "<path>");
        s = UnixPath().Replace(s, "<path>");
        s = Ticket().Replace(s, "/dl/<link>");
        var user = Environment.UserName;
        if (user.Length >= 3) s = s.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        return s;
    }
}
