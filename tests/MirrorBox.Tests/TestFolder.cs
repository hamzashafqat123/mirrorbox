using System.Text;

namespace MirrorBox.Tests;

/// <summary>A new folder below the temporary folder. It is removed at the end.</summary>
public sealed class TestFolder : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"mirrorbox-test-{Guid.NewGuid():N}");
    private int _minutes;

    public TestFolder() => Directory.CreateDirectory(_path);

    public string At(string key) => Path.Combine(_path, key.Replace('/', Path.DirectorySeparatorChar));

    public string Write(string key, string text) => Write(key, Encoding.UTF8.GetBytes(text));

    /// <summary>Every write gets its own modification time, so no test depends on how fast the clock ticks.</summary>
    public string Write(string key, byte[] content)
    {
        var path = At(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_minutes).AddTicks(1_234_567));
        return path;
    }

    public void Dispose()
    {
        // Links first: .NET cannot remove a junction whose target is already gone.
        foreach (var link in Links(new DirectoryInfo(_path)))
        {
            link.Delete();
        }

        foreach (var file in Directory.EnumerateFiles(_path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, MaxRecursionDepth = 60 }))
        {
            if (new FileInfo(file) is { LinkTarget: null, IsReadOnly: true } info)
            {
                info.IsReadOnly = false;
            }
        }

        Directory.Delete(_path, recursive: true);
    }

    private static List<DirectoryInfo> Links(DirectoryInfo folder) => folder.GetDirectories("*", new EnumerationOptions { AttributesToSkip = 0 })
        .SelectMany(inner => inner.LinkTarget is null ? Links(inner) : [inner]).ToList();
}
