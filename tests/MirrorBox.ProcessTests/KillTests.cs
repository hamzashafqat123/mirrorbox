using System.Diagnostics;
using MirrorBox.Core.Local;
using MirrorBox.Lab;
using MirrorBox.Tests;

namespace MirrorBox.ProcessTests;

/// <summary>The real program is killed at chosen moments. Then the target is looked at, and the program is started again.</summary>
public class KillTests
{
    private const int Large = 11 * 1024 * 1024;
    private static readonly string[] Extras = ["old/1", "old/2"];

    /// <summary>The server holds one request after the other, and the program is killed while it waits for the answer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Killed_at_any_request_of_an_upload(bool requestIsCarriedOut)
    {
        for (var number = 1; ; number++)
        {
            await using var server = await S3TestServer.StartAsync(new S3TestOptions { PageSize = 3 });
            using var folder = new TestFolder();
            Fill(folder, "source/");
            var old = FillOld((key, content) => server.Put("box/" + key, content));
            var wanted = Trees.Read(folder.At("source"));

            var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.OnRequest = request =>
            {
                if (request.Number == number)
                {
                    held.SetResult(request.Operation);
                }

                // Either the server never does it, or it has done it and the program dies before it reads the end of the answer.
                return Task.FromResult(request.Number < number ? Fault.None : requestIsCarriedOut ? Fault.StallInside : Fault.Silence);
            };
            using var process = MirrorProcess.Start(server, folder.At(""), ["source", "s3://demo/box", "--part-size", "5M", "--parallel", "1"]);
            var end = MirrorProcess.FinishAsync(process);
            var finished = await Task.WhenAny(held.Task, end) == end;
            if (!finished)
            {
                process.Kill();
            }

            var result = await end;
            server.OnRequest = null;
            if (finished)
            {
                Assert.Equal(0, result.ExitCode);
                Assert.True(number > 15);
                break;
            }

            var deleting = server.Requests.Any(request => request.Operation == "Delete");
            AssertOldOrNew(old, wanted, Trees.Read(server), deleting, $"request {number}, {await held.Task}");
            await FinishAsync(server, folder, "source", "s3://demo/box");
            Assert.Equal(wanted, Trees.Read(server));
            Assert.Empty(server.UnfinishedUploads);
        }
    }

    [Theory]
    [InlineData(LocalStep.HalfWritten)]
    [InlineData(LocalStep.BeforeRename)]
    [InlineData(LocalStep.AfterRename)]
    [InlineData(LocalStep.BeforeDelete)]
    [InlineData(LocalStep.AfterDelete)]
    public async Task Killed_at_any_step_of_a_download(LocalStep step)
    {
        await using var server = await S3TestServer.StartAsync(new S3TestOptions { PageSize = 3 });
        for (var number = 1; ; number++)
        {
            using var folder = new TestFolder();
            Fill(folder, "origin/");
            await FinishAsync(server, folder, "origin", "s3://demo/box");
            var old = FillOld((key, content) => folder.Write("target/" + key, content));
            var wanted = Trees.Read(folder.At("origin"));

            using var process = MirrorProcess.Start(server, folder.At(""), ["hold", step.ToString(), $"{number}", "s3://demo/box", "target", "--parallel", "1"], "MirrorBox.Lab.dll");
            var line = await process.StandardError.ReadLineAsync();
            if (line?.StartsWith("HELD ", StringComparison.Ordinal) != true)
            {
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
                Assert.True(number > 1);
                break;
            }

            process.Kill();
            await process.WaitForExitAsync();
            var found = Trees.Read(folder.At("target"));
            var temporary = found.Keys.Where(key => key.Contains(".mirrorbox-")).ToList();
            Assert.Equal(step is LocalStep.HalfWritten or LocalStep.BeforeRename, temporary.Count > 0);
            temporary.ForEach(key => found.Remove(key));
            AssertOldOrNew(old, wanted, found, step is LocalStep.BeforeDelete or LocalStep.AfterDelete, $"{step} {number}: {line}");

            await FinishAsync(server, folder, "s3://demo/box", "target");
            Assert.Equal(wanted, Trees.Read(folder.At("target")));
        }
    }

    [Fact]
    public async Task A_folder_makes_room_for_a_file_and_the_run_is_killed_in_between()
    {
        using var folder = new TestFolder();
        folder.Write("source/a", "now a file");
        folder.Write("target/a/x", "was in a folder");
        foreach (var (step, number) in ((LocalStep, int)[])[(LocalStep.HalfWritten, 1), (LocalStep.BeforeDelete, 1), (LocalStep.AfterDelete, 1), (LocalStep.BeforeRename, 1)])
        {
            using var process = MirrorProcess.Start(null, folder.At(""), ["hold", step.ToString(), $"{number}", "source", "target"], "MirrorBox.Lab.dll");
            Assert.StartsWith("HELD", await process.StandardError.ReadLineAsync());
            process.Kill();
            await process.WaitForExitAsync();
        }

        await FinishAsync(null, folder, "source", "target");
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(folder.At("target")));
    }

    private static async Task FinishAsync(S3TestServer? server, TestFolder folder, string source, string target)
    {
        var result = await MirrorProcess.RunAsync(server, folder.At(""), source, target, "--part-size", "5M");
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
    }

    private static void Fill(TestFolder folder, string root)
    {
        folder.Write(root + "changed", Trees.Bytes(1, 3000));
        folder.Write(root + "changed-large", Trees.Bytes(2, Large));
        folder.Write(root + "new", Trees.Bytes(3, 200_000));
        folder.Write(root + "same", Trees.Bytes(4, 100));
    }

    private static Dictionary<string, string> FillOld(Action<string, byte[]> put)
    {
        Dictionary<string, byte[]> old = new()
        {
            ["changed"] = Trees.Bytes(11, 3000),
            ["changed-large"] = Trees.Bytes(12, 5000),
            ["same"] = Trees.Bytes(4, 100),
            [Extras[0]] = [1],
            [Extras[1]] = [2],
        };
        foreach (var (key, content) in old)
        {
            put(key, content);
        }

        return old.ToDictionary(pair => pair.Key, pair => Trees.Hash(pair.Value));
    }

    private static void AssertOldOrNew(Dictionary<string, string> old, SortedDictionary<string, string> wanted, SortedDictionary<string, string> found, bool deleting, string where)
    {
        foreach (var (key, hash) in found)
        {
            Assert.True(hash == old.GetValueOrDefault(key) || hash == wanted.GetValueOrDefault(key), $"{key} after {where}");
        }

        foreach (var key in old.Keys.Where(key => !found.ContainsKey(key)))
        {
            Assert.True(deleting && Extras.Contains(key), $"{key} is gone after {where}");
        }
    }
}
