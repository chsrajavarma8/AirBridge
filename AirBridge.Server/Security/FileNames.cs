using System.Text;
using System.Text.RegularExpressions;

namespace AirBridge.Server.Security;

/// <summary>Makes untrusted names safe for the Windows filesystem without losing Unicode, spaces or extensions.</summary>
public static partial class FileNames
{
    const int MaxNameBytes = 200;

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    public static string Sanitize(string? input)
    {
        var name = (input ?? "").Normalize(NormalizationForm.FormC);
        name = name.Split('/', '\\').Last();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (IsInvisibleFormatting(ch)) continue; // bidi overrides could disguise "x\u202Etxt.exe" as a .txt
            sb.Append(ch < 32 || ch is >= (char)127 and <= (char)159 || "<>:\"|?*".Contains(ch) ? '_' : ch);
        }
        // Length limit first, then the clean-up, so truncation can't leave a trailing dot or space
        // (Windows silently drops those, so the saved name would differ from the checked one).
        name = TruncateUtf8(sb.ToString(), MaxNameBytes - 1).TrimStart();
        var end = name.Length;
        while (end > 0 && (name[end - 1] == '.' || char.IsWhiteSpace(name[end - 1]))) end--;
        name = name[..end];
        if (name is "" or "." or "..") name = "file";
        if (Reserved().IsMatch(name)) name = "_" + name;
        return name;
    }

    /// <summary>Bidirectional overrides/isolates and zero-width marks: invisible, and able to reorder how a name is displayed.</summary>
    static bool IsInvisibleFormatting(char ch) =>
        ch is '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\uFEFF' or '\u061C'
        || ch is >= '\u202A' and <= '\u202E'
        || ch is >= '\u2066' and <= '\u2069';

    /// <summary>Folder part of a relative path ("Trip/Day 1/a.jpg" -> "Trip\Day 1"), sanitized per segment.</summary>
    public static string? SanitizeRelativeDir(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var parts = input.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not "..")
            .ToList();
        if (parts.Count <= 1) return null;
        var dirs = parts.Take(parts.Count - 1).Take(16).Select(Sanitize);
        return string.Join(Path.DirectorySeparatorChar, dirs);
    }

    /// <summary>Joins under <paramref name="root"/> and guarantees the result stays inside it.</summary>
    public static string SafeJoin(string root, params string[] parts)
    {
        var baseFull = Path.GetFullPath(root);
        var target = Path.GetFullPath(Path.Combine([baseFull, .. parts]));
        var prefix = Path.EndsInDirectorySeparator(baseFull) ? baseFull : baseFull + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(target, baseFull, cmp) || target.StartsWith(prefix, cmp)) return target;
        throw new InvalidOperationException("Path escapes the destination folder");
    }

    public static string Numbered(string name, int n)
    {
        var ext = Path.GetExtension(name);
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;
        return $"{stem} ({n}){ext}";
    }

    /// <summary>RFC 6266 / 5987 Content-Disposition with an ASCII fallback.</summary>
    public static string ContentDisposition(string name)
    {
        var fallback = new string(name.Select(c => c is < ' ' or > '~' or '"' or '\\' ? '_' : c).ToArray());
        var encoded = Uri.EscapeDataString(name).Replace("'", "%27").Replace("(", "%28").Replace(")", "%29").Replace("*", "%2A");
        return $"attachment; filename=\"{fallback}\"; filename*=UTF-8''{encoded}";
    }

    static string TruncateUtf8(string name, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(name) <= maxBytes) return name;
        var ext = Path.GetExtension(name);
        var keepExt = ext.Length > 0 && Encoding.UTF8.GetByteCount(ext) < maxBytes / 2;
        var budget = keepExt ? maxBytes - Encoding.UTF8.GetByteCount(ext) : maxBytes;
        var stem = keepExt ? name[..^ext.Length] : name;
        var runes = stem.EnumerateRunes().ToList();
        while (runes.Count > 0 && runes.Sum(r => r.Utf8SequenceLength) > budget) runes.RemoveAt(runes.Count - 1);
        var sb = new StringBuilder();
        foreach (var r in runes) sb.Append(r.ToString());
        return keepExt ? sb + ext : sb.ToString();
    }

    static readonly Dictionary<string, string> Mime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".gif"] = "image/gif",
        [".heic"] = "image/heic", [".heif"] = "image/heif", [".webp"] = "image/webp",
        [".mp4"] = "video/mp4", [".mov"] = "video/quicktime", [".m4v"] = "video/x-m4v", [".mkv"] = "video/x-matroska",
        [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".wav"] = "audio/wav", [".flac"] = "audio/flac",
        [".pdf"] = "application/pdf", [".zip"] = "application/zip",
        [".apk"] = "application/vnd.android.package-archive", [".exe"] = "application/vnd.microsoft.portable-executable",
        [".txt"] = "text/plain",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    public static string MimeFor(string name, string? fallback = null)
    {
        if (Mime.TryGetValue(Path.GetExtension(name), out var m)) return m;
        if (fallback is not null && Regex.IsMatch(fallback, @"^[\w.+-]+/[\w.+-]+$")) return fallback;
        return "application/octet-stream";
    }

    public static string DescribeUserAgent(string? ua)
    {
        if (string.IsNullOrEmpty(ua)) return "Unknown device";
        if (ua.Contains("iPhone")) return "iPhone";
        if (ua.Contains("iPad") || (ua.Contains("Macintosh") && ua.Contains("Mobile"))) return "iPad";
        if (ua.Contains("Android")) return "Android";
        if (ua.Contains("Windows")) return "Windows";
        if (ua.Contains("Macintosh")) return "Mac";
        return "Browser";
    }
}
