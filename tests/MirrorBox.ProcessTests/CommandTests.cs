using System.Diagnostics;
using System.Text.Json;
using MirrorBox.Lab;
using MirrorBox.Tests;

namespace MirrorBox.ProcessTests;

public class CommandTests
{
    [Fact]
    public async Task There_and_back_again()
    {
        await using var server = await S3TestServer.StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a b/größe %.txt", "text");
        folder.Write("source/large", Trees.Bytes(1, 6_000_000));
        var up = await MirrorProcess.RunAsync(server, folder.At(""), "source", "s3://demo/some/prefix", "--part-size=5M");
        Assert.Equal(0, up.ExitCode);
        Assert.Contains("größe %.txt", up.Output);
        Assert.Contains("exact mirror", up.Output);
        Assert.EndsWith("-2", server.Snapshot()["some/prefix/large"].ETag);
        Assert.Equal(0, (await MirrorProcess.RunAsync(server, folder.At(""), "s3://demo/some/prefix/", "back")).ExitCode);
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(folder.At("back")));
        Assert.Contains("0 to copy", (await MirrorProcess.RunAsync(server, folder.At(""), "source", "s3://demo/some/prefix")).Output);
    }

    [Fact]
    public async Task Exit_codes_say_what_happened()
    {
        await using var server = await S3TestServer.StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "a");
        folder.Write("source/inner/b", "b");
        Directory.CreateDirectory(folder.At("empty"));
        async Task Expect(int code, string text, params string[] args)
        {
            var result = await MirrorProcess.RunAsync(server, folder.At(""), args);
            Assert.True(result.ExitCode == code, result.Output + result.Error);
            Assert.Contains(text, result.Output + result.Error);
        }

        await Expect(0, "--max-delete", "--help");
        await Expect(2, "exactly one source", "source");
        await Expect(3, "one is inside the other", "source", "source/inner");
        await Expect(3, "one is inside the other", "source/inner", "source");
        await Expect(0, "Nothing was changed", "source", "s3://demo/x", "--dry-run");
        Assert.Empty(server.Snapshot());
        await Expect(0, "2 copied", "source", "s3://demo/x");
        await Expect(3, "source is empty", "empty", "s3://demo/x");
        await Expect(3, "source is missing", "missing", "s3://demo/x");
        await Expect(3, "the limit is 1", "empty", "s3://demo/x", "--allow-empty-source", "--max-delete", "1");
        Assert.Equal(2, server.Snapshot().Count);
        await Expect(1, "NoSuchBucket", "source", "s3://other");
        await Expect(0, "2 deleted", "empty", "s3://demo/x", "--allow-empty-source");
        Assert.Empty(server.Snapshot());
    }

    [Fact]
    public async Task Json_is_one_document_and_control_characters_do_not_reach_the_terminal()
    {
        await using var server = await S3TestServer.StartAsync();
        using var folder = new TestFolder();
        folder.Write("target/extra", "x");
        server.Put("box/a", [1]);
        server.Put("box/../evil\u001b[2J", [1]);
        var text = await MirrorProcess.RunAsync(server, folder.At(""), "s3://demo/box", "target");
        Assert.Equal(1, text.ExitCode);
        Assert.DoesNotContain('\u001b', text.Output);

        var json = await MirrorProcess.RunAsync(server, folder.At(""), "s3://demo/box", "target", "--json");
        Assert.Equal("", json.Error);
        var root = JsonDocument.Parse(json.Output).RootElement;
        Assert.Equal((1, "failed", 0), (root.GetProperty("exitCode").GetInt32(), root.GetProperty("outcome").GetString(), root.GetProperty("deleted").GetArrayLength()));
        Assert.Equal("extra", root.GetProperty("plan").GetProperty("delete")[0].GetProperty("key").GetString());
        Assert.Equal("../evil\u001b[2J", root.GetProperty("failures")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task Keys_never_appear_in_the_output()
    {
        await using var server = await S3TestServer.StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "a");
        var keys = folder.Write("keys", "aws_access_key_id=AKFAKEHUSH\naws_secret_access_key=hush\n");
        var wrong = await MirrorProcess.RunAsync(server, folder.At(""), "source", "s3://demo", "--verbose", "--credentials-file", keys);
        Assert.Equal(1, wrong.ExitCode);
        Assert.Contains("InvalidAccessKeyId", wrong.Output);
        Assert.DoesNotContain("hush", wrong.Output + wrong.Error, StringComparison.OrdinalIgnoreCase);

        var typed = await MirrorProcess.RunAsync(server, folder.At(""), "source", "s3://demo", "--secret-key", "hush");
        Assert.Equal(2, typed.ExitCode);
        Assert.Contains("never read from the command line", typed.Error);
        Assert.DoesNotContain("hush", typed.Output + typed.Error);

        server.OnRequest = request => Task.FromResult(request.Number % 2 == 0 ? Fault.None : Fault.Throttled);
        var good = await MirrorProcess.RunAsync(server, folder.At(""), "source", "s3://demo", "--verbose");
        Assert.Equal(0, good.ExitCode);
        Assert.Contains("SlowDown", good.Error);
        Assert.DoesNotMatch($"{S3TestServer.AccessKeyId}|{S3TestServer.SecretAccessKey}|(?i)signature", good.Output + good.Error);
    }

    /// <summary>Windows has no way to send Ctrl+C to one process of a test. There the same code is tested by cancelling in the process.</summary>
    [OnlyOn.LinuxTheory]
    [InlineData("INT")]
    [InlineData("TERM")]
    public async Task A_signal_ends_a_run_in_good_order(string signal)
    {
        await using var server = await S3TestServer.StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/large", Trees.Bytes(1, 6_000_000));
        server.Put("extra", [1]);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequest = request =>
        {
            if (request.Operation != "UploadPart")
            {
                return Task.FromResult(Fault.None);
            }

            held.TrySetResult();
            return Task.FromResult(Fault.Silence);
        };
        using var process = MirrorProcess.Start(server, folder.At(""), ["source", "s3://demo", "--part-size", "5M"]);
        var end = MirrorProcess.FinishAsync(process);
        await held.Task;
        using (var kill = Process.Start("kill", ["-" + signal, $"{process.Id}"]))
        {
            await kill.WaitForExitAsync();
        }

        var result = await end;
        Assert.Equal(130, result.ExitCode);
        Assert.Contains("Interrupted", result.Output);
        Assert.Empty(server.UnfinishedUploads);
        Assert.Equal(["extra"], server.Snapshot().Keys);
    }
}
