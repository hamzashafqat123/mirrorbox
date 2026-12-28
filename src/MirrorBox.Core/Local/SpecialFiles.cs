using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MirrorBox.Core.Local;

/// <summary>
/// Finds pipes, sockets and devices on Linux. .NET shows them as ordinary files, and opening a pipe waits for ever.
/// statx is used because its result has the same layout on every processor.
/// </summary>
internal static class SpecialFiles
{
    private const int CurrentFolder = -100;
    private const int DoNotFollowLinks = 0x100;
    private const uint TypeOnly = 1;
    private const int ModeOffset = 28;
    private const int TypeMask = 0xF000;
    private const int RegularFile = 0x8000;

    public static bool IsSpecial(string path) => OperatingSystem.IsLinux() && IsSpecialOnLinux(path);

    [SupportedOSPlatform("linux")]
    private static bool IsSpecialOnLinux(string path)
    {
        var result = new byte[256];
        return statx(CurrentFolder, path, DoNotFollowLinks, TypeOnly, result) == 0
            && (BitConverter.ToUInt16(result, ModeOffset) & TypeMask) != RegularFile;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] result);
}
