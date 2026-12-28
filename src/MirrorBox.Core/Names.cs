using System.Text;
using System.Text.RegularExpressions;

namespace MirrorBox.Core;

/// <summary>
/// Keys from a bucket are text that anybody may have written, not paths. This says which of them can safely be the name of a file.
/// Names are never changed to make them fit: a changed name could hit another file, and the way back would not find it.
/// </summary>
public static partial class Names
{
    private const string Forbidden = "<>:\"\\|?*";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Why the key cannot be a file below a folder, or null.</summary>
    public static string? ReasonToRefuseAsPath(string key, bool windows)
    {
        if (key.Length == 0)
        {
            return "The name is empty.";
        }

        foreach (var part in key.Split('/'))
        {
            var reason = part switch
            {
                "" => "The name begins or ends with a slash, or has two in a row.",
                "." or ".." => "The name has a part that means another folder.",
                _ when part.Contains('\0') => "The name has a zero character.",
                _ when IsTemporary(part) => "The name has the form of MirrorBox's own temporary files.",
                _ when (windows ? part.Length : Encoding.UTF8.GetByteCount(part)) > 255 => "A part of the name is longer than 255.",
                _ when windows => ReasonOnWindows(part),
                _ => null,
            };
            if (reason is not null)
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary>Why a file name cannot be a key, or null. Keys are UTF-8, at most 1024 bytes long.</summary>
    public static string? ReasonToRefuseAsKey(string key)
    {
        try
        {
            return StrictUtf8.GetByteCount(key) > 1024 ? "The name is longer than the 1024 bytes that a key may have." : null;
        }
        catch (EncoderFallbackException)
        {
            return "The name is not valid Unicode.";
        }
    }

    public static string NewTemporary() => $".mirrorbox-{Guid.NewGuid():N}.tmp";

    public static bool IsTemporary(string fileName) => TemporaryName().IsMatch(fileName);

    private static string? ReasonOnWindows(string part)
    {
        if (part.Any(c => c < ' ' || Forbidden.Contains(c)))
        {
            return "The name has a character that Windows does not allow.";
        }

        if (part[^1] is '.' or ' ')
        {
            return "Windows drops a dot or space at the end of a name.";
        }

        return DeviceName().IsMatch(part) ? "The name is reserved for a device on Windows." : null;
    }

    [GeneratedRegex(@"^\.mirrorbox-[0-9a-f]{32}\.tmp\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemporaryName();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9\u00B9\u00B2\u00B3]) *(\..*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}
