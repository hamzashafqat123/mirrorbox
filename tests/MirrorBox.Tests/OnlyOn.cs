namespace MirrorBox.Tests;

/// <summary>A test for one system is shown as skipped on the other, and not as passed.</summary>
public static class OnlyOn
{
    public sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Only on Windows.";
    }

    public sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Only on Linux.";
    }

    public sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Only on Linux.";
    }
}
