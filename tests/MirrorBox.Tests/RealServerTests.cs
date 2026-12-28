using MirrorBox.Core;
using MirrorBox.Core.S3;

namespace MirrorBox.Tests;

/// <summary>
/// The same client against a server that I did not write. CI starts SeaweedFS in a container and sets the variables. Never point
/// this at a bucket with anything in it.
/// </summary>
public class RealServerTests
{
    public const string EndpointVariable = "MIRRORBOX_TEST_ENDPOINT";

    [RealServerFact]
    public async Task A_real_server_agrees()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(EndpointVariable)!);
        var keys = Credentials.FromEnvironment(Environment.GetEnvironmentVariable);
        using var client = new S3Client(new S3Location(endpoint, "us-east-1", "demo"), keys, new RetryPolicy(), 4, Throttle.None, new RunProgress());
        IStore Bucket() => new S3Store(client, $"tests/{Environment.ProcessId}", new S3StoreOptions { PartBytes = 5 * 1024 * 1024, Parallel = 4 });
        using var folder = new TestFolder();
        async Task Check(string text, MirrorResult up, int copied, int deleted)
        {
            Mirror.AssertDone(up);
            Assert.True((up.Copied.Count, up.Deleted.Count) == (copied, deleted), $"{text}: {up.Copied.Count} copied, {up.Deleted.Count} deleted");
            Mirror.AssertDone(await Mirror.RunAsync(Bucket(), Mirror.Folder(folder.At("back"))));
            Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(folder.At("back")));
        }

        string[] names = ["plain.txt", "with space", "plus+and%25", "a&b=c;d", "#hash", "ä/日本語/📦", "quote'(1)!", "~tilde", "..dots", "empty"];
        for (var i = 0; i < names.Length; i++)
        {
            folder.Write("source/" + names[i], Trees.Bytes(i, names[i] == "empty" ? 0 : 1000 + i));
        }

        for (var i = 0; i < 1100; i++)
        {
            // More than one page in a listing.
            folder.Write($"source/many/{i}", $"{i}");
        }

        folder.Write("source/large", Trees.Bytes(99, 11 * 1024 * 1024));
        await Check("first run", await Mirror.RunAsync(Mirror.Folder(folder.At("source")), Bucket()), names.Length + 1101, 0);
        await Check("no changes", await Mirror.RunAsync(Mirror.Folder(folder.At("source")), Bucket()), 0, 0);
        await Check("full check", await Mirror.RunAsync(Mirror.Folder(folder.At("source")), Bucket(), new MirrorOptions { Full = true }), 0, 0);

        folder.Write("source/large", Trees.Bytes(100, 11 * 1024 * 1024));
        folder.Write("source/plain.txt", Trees.Bytes(101, 1000));
        File.Delete(folder.At("source/with space"));
        File.Delete(folder.At("source/plus+and%25"));
        await Check("some changes", await Mirror.RunAsync(Mirror.Folder(folder.At("source")), Bucket()), 2, 2);
    }

    private sealed class RealServerFactAttribute : FactAttribute
    {
        public RealServerFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EndpointVariable)))
            {
                Skip = $"Runs in CI against SeaweedFS. {EndpointVariable} is not set.";
            }
        }
    }
}
