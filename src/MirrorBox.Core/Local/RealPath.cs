namespace MirrorBox.Core.Local;

public static class RealPath
{
    /// <summary>The path with every symbolic link and junction in it replaced by the place it leads to.</summary>
    public static string Resolve(string path)
    {
        var rest = new Stack<string>(Parts(Path.GetFullPath(path)).Reverse());
        var real = Path.GetPathRoot(Path.GetFullPath(path))!;
        for (var links = 0; rest.TryPop(out var part);)
        {
            var next = Path.Combine(real, part);
            var link = new DirectoryInfo(next).LinkTarget;
            if (link is null)
            {
                real = next;
                continue;
            }

            if (++links > 40)
            {
                throw new StoreException($"Too many links in the path {path}.");
            }

            var target = Path.GetFullPath(link, real);
            real = Path.GetPathRoot(target)!;
            foreach (var step in Parts(target).Reverse())
            {
                rest.Push(step);
            }
        }

        return Path.TrimEndingDirectorySeparator(real);
    }

    /// <summary>True if the two folders are the same or one contains the other. A mirror of a folder into itself would never end or destroy its source.</summary>
    public static bool Overlap(string first, string second)
    {
        var a = Path.TrimEndingDirectorySeparator(Resolve(first)) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(Resolve(second)) + Path.DirectorySeparatorChar;

        // Without regard to case on every system: a false alarm costs a new folder name, a missed overlap costs the data.
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] Parts(string fullPath) =>
        fullPath[Path.GetPathRoot(fullPath)!.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
}
