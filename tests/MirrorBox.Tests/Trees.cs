using System.Security.Cryptography;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

/// <summary>Content by name, read with plain file calls or straight from the server's memory: a view that does not depend on the code under test.</summary>
public static class Trees
{
    public static SortedDictionary<string, string> Read(string folder)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (Directory.Exists(folder))
        {
            Walk(new DirectoryInfo(folder), "");
        }

        return result;

        void Walk(DirectoryInfo from, string prefix)
        {
            foreach (var entry in from.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
            {
                if (entry is DirectoryInfo { LinkTarget: null } inner)
                {
                    Walk(inner, prefix + inner.Name + "/");
                }
                else
                {
                    result[prefix + entry.Name] = entry.LinkTarget is { } link ? "link to " + link : Hash(ReadFile(entry.FullName));
                }
            }
        }
    }

    public static SortedDictionary<string, string> Read(S3TestServer server, string prefix = "box/") => new(
        server.Snapshot().Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[prefix.Length..], pair => Hash(pair.Value.Content)), StringComparer.Ordinal);

    public static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    /// <summary>On Windows a file can stay locked for a moment after the process that wrote it was killed.</summary>
    private static byte[] ReadFile(string path)
    {
        for (var deadline = DateTime.UtcNow.AddMinutes(1); ;)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (IOException) when (DateTime.UtcNow < deadline && File.Exists(path))
            {
                Thread.Sleep(20);
            }
        }
    }

    public static byte[] Bytes(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
