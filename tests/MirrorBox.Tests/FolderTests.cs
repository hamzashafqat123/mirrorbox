using System.Diagnostics;
using MirrorBox.Core;
using MirrorBox.Core.Local;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

public class FolderTests : IDisposable
{
    private readonly TestFolder _folder = new();

    private string Source => _folder.At("source");

    private string Target => _folder.At("target");

    public void Dispose()
    {
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_dry_run_changes_nothing_and_shows_the_same_plan()
    {
        _folder.Write("source/new", "new");
        _folder.Write("source/changed", "one");
        _folder.Write("target/changed", "two");
        _folder.Write("target/extra", "extra");
        var before = Trees.Read(Target);
        var dry = await Mirror.AcrossAsync(Source, Target, new MirrorOptions { DryRun = true });
        Assert.Equal(Outcome.Planned, dry.Outcome);
        Assert.Equal(before, Trees.Read(Target));

        var real = await Mirror.AcrossAsync(Source, Target);
        Assert.Equal(real.Copied, dry.Plan!.Copies.Select(copy => copy.Source.Key));
        Assert.Equal(real.Deleted, dry.Plan.Deletes.Select(item => item.Key));
        Assert.False(Directory.Exists(_folder.At("elsewhere")));
        await Mirror.AcrossAsync(Source, _folder.At("elsewhere"), new MirrorOptions { DryRun = true });
        Assert.False(Directory.Exists(_folder.At("elsewhere")));
    }

    [Fact]
    public async Task An_empty_or_missing_source_is_refused_unless_forced()
    {
        _folder.Write("target/a", "a");
        Assert.Equal(Outcome.Refused, (await Mirror.AcrossAsync(Source, Target)).Outcome);
        Directory.CreateDirectory(_folder.At("source/only/folders"));
        Assert.Equal(Outcome.Refused, (await Mirror.AcrossAsync(Source, Target)).Outcome);
        Assert.Single(Trees.Read(Target));
        foreach (var source in (string[])[Source, _folder.At("missing")])
        {
            _folder.Write("target/a", "a");
            Mirror.AssertDone(await Mirror.AcrossAsync(source, Target, new MirrorOptions { AllowEmptySource = true }));
            Assert.Empty(Trees.Read(Target));
        }
    }

    [Fact]
    public async Task Too_many_deletions_are_refused_before_anything_is_copied()
    {
        _folder.Write("source/new", "new");
        for (var i = 0; i < 5; i++)
        {
            _folder.Write($"target/{i}", "x");
        }

        var refused = await Mirror.AcrossAsync(Source, Target, new MirrorOptions { MaxDelete = 4 });
        Assert.Equal(Outcome.Refused, refused.Outcome);
        Assert.Equal(["0", "1", "2", "3", "4"], Trees.Read(Target).Keys);
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target, new MirrorOptions { MaxDelete = 5 }));
        Assert.Equal(["new"], Trees.Read(Target).Keys);
    }

    [Fact]
    public async Task One_file_that_cannot_be_read_keeps_all_deletions_from_happening()
    {
        _folder.Write("source/good", "good");
        _folder.Write("source/vanishes", "bad");
        _folder.Write("target/extra", "extra");
        var source = new Wrapped(Mirror.Folder(Source)) { OnOpen = key => key == "vanishes" ? throw new IOException("It is locked.") : Task.CompletedTask };
        var result = await Mirror.RunAsync(source, Mirror.Folder(Target));
        Assert.Equal((Outcome.Failed, "vanishes"), (result.Outcome, Assert.Single(result.Failures).Key));
        Assert.Equal(["extra", "good"], Trees.Read(Target).Keys);
    }

    [Fact]
    public async Task A_listing_that_forgot_something_does_not_lead_to_its_deletion()
    {
        _folder.Write("source/a", "a");
        _folder.Write("source/b", "b");
        _folder.Write("target/b", "b");
        _folder.Write("target/c", "c");
        var source = new Wrapped(Mirror.Folder(Source)) { Forget = "b" };
        var result = await Mirror.RunAsync(source, Mirror.Folder(Target));
        Assert.Equal((Outcome.Failed, "b"), (result.Outcome, Assert.Single(result.Failures).Key));
        Assert.Equal(["a", "b", "c"], Trees.Read(Target).Keys);
    }

    /// <summary>The file is overwritten once, with the same length, between any two pieces that are read. Its time may even stay the same.</summary>
    [Theory]
    [InlineData(500, false)]
    [InlineData(500, true)]
    [InlineData(4000, false)]
    [InlineData(4000, true)]
    [InlineData(300_000, false)]
    [InlineData(300_000, true)]
    public async Task A_file_that_changes_while_it_is_read_is_read_again(int length, bool keepTime)
    {
        await using var server = await S3TestServer.StartAsync(new S3TestOptions { LeastPartBytes = 1 });
        using var client = Mirror.Client(server);
        var parts = new Core.S3.S3Store(client, "box", new Core.S3.S3StoreOptions { PartBytes = length == 4000 ? 1000 : 1_000_000 });
        var (first, second) = (Trees.Bytes(1, length), Trees.Bytes(2, length));
        for (var moment = 0; ; moment++)
        {
            var path = _folder.Write("source/busy", first);
            var time = File.GetLastWriteTimeUtc(path);
            var reads = 0;
            var changed = false;
            void Change(string key, long offset)
            {
                if (Interlocked.Increment(ref reads) - 1 == moment)
                {
                    changed = true;
                    _folder.Write("source/busy", second);
                    if (keepTime)
                    {
                        File.SetLastWriteTimeUtc(path, time);
                    }
                }
            }

            Mirror.AssertDone(await Mirror.RunAsync(new Wrapped(Mirror.Folder(Source)) { OnRead = Change }, parts));
            var stored = Assert.Single(server.Versions).Sha256;
            Assert.Equal(Trees.Hash(changed ? second : first), stored);
            server.Remove("box/busy");
            server.ForgetRequests();
            if (!changed)
            {
                Assert.True(moment >= 2);
                break;
            }
        }
    }

    [Fact]
    public async Task A_file_that_never_stops_changing_is_an_error()
    {
        _folder.Write("source/busy", Trees.Bytes(1, 1000));
        _folder.Write("target/busy", "the old one");
        _folder.Write("target/extra", "extra");
        var round = 10;
        var source = new Wrapped(Mirror.Folder(Source)) { OnRead = (_, _) => _folder.Write("source/busy", Trees.Bytes(++round, 1000)) };
        var result = await Mirror.RunAsync(source, Mirror.Folder(Target));
        Assert.Equal(Outcome.Failed, result.Outcome);
        Assert.Contains("changed", Assert.Single(result.Failures).Reason);
        Assert.Equal("the old one", File.ReadAllText(_folder.At("target/busy")));
        Assert.True(File.Exists(_folder.At("target/extra")));
    }

    [Fact]
    public async Task A_file_becomes_a_folder_and_a_folder_becomes_a_file()
    {
        _folder.Write("source/a", "now a file");
        _folder.Write("source/b/c/d", "now in a folder");
        _folder.Write("source/e", "in the place of empty folders");
        _folder.Write("target/a/x/y", "was in a folder");
        _folder.Write("target/b", "was a file");
        Directory.CreateDirectory(_folder.At("target/e/empty/folders"));
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        Assert.Equal(Trees.Read(Source), Trees.Read(Target));
    }

    [Fact]
    public async Task If_a_copy_fails_a_folder_is_not_deleted_to_make_room_for_a_file()
    {
        _folder.Write("source/a", "now a file");
        _folder.Write("source/bad", "bad");
        _folder.Write("target/a/x", "was in a folder");
        var source = new Wrapped(Mirror.Folder(Source)) { OnOpen = key => key == "bad" ? throw new IOException("It is locked.") : Task.CompletedTask };
        Assert.Equal(Outcome.Failed, (await Mirror.RunAsync(source, Mirror.Folder(Target))).Outcome);
        Assert.Equal(["a/x"], Trees.Read(Target).Keys);
    }

    [Fact]
    public async Task Links_in_the_source_are_reported_and_not_followed()
    {
        _folder.Write("outside/secret", "secret");
        _folder.Write("source/a", "a");
        if (!TryLink(_folder.At("source/link"), _folder.At("outside")))
        {
            return;
        }

        var result = await Mirror.AcrossAsync(Source, Target);
        Mirror.AssertDone(result);
        Assert.Equal("link", Assert.Single(result.Notes).Key);
        Assert.Equal(["a"], Trees.Read(Target).Keys);
    }

    [Fact]
    public async Task Links_in_the_target_are_removed_and_never_written_through()
    {
        _folder.Write("outside/x", "outside");
        _folder.Write("source/dir/x", "x");
        _folder.Write("source/file", "file");
        Directory.CreateDirectory(Target);
        if (!TryLink(_folder.At("target/dir"), _folder.At("outside")) || !TryLink(_folder.At("target/file"), _folder.At("outside")) || !TryLink(_folder.At("target/more"), _folder.At("outside")))
        {
            return;
        }

        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        Assert.Equal(Trees.Read(Source), Trees.Read(Target));
        Assert.Equal("outside", File.ReadAllText(_folder.At("outside/x")));
    }

    [Fact]
    public void Folders_that_overlap_are_recognised()
    {
        Directory.CreateDirectory(_folder.At("source/inner"));
        Directory.CreateDirectory(_folder.At("source2"));
        Assert.True(RealPath.Overlap(Source, Source + Path.DirectorySeparatorChar));
        Assert.True(RealPath.Overlap(Source, _folder.At("source/inner/deeper")));
        Assert.True(RealPath.Overlap(_folder.At("source/inner"), Source));
        Assert.True(RealPath.Overlap(Source, _folder.At("other/../source")));
        Assert.False(RealPath.Overlap(Source, _folder.At("source2")));
        if (TryLink(_folder.At("door"), _folder.At("source/inner")))
        {
            Assert.True(RealPath.Overlap(Source, _folder.At("door/new")));
        }
    }

    [Fact]
    public async Task Case_and_unicode_forms_are_kept_as_they_are()
    {
        _folder.Write("source/README", "text");
        _folder.Write("source/Docs/a", "a");
        _folder.Write("source/Docs/new", "new");
        _folder.Write("source/\u00e9", "one form");
        _folder.Write("source/e\u0301", "another form");
        _folder.Write("target/Readme", "text");
        _folder.Write("target/docs/a", "a");
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        Assert.Equal(Trees.Read(Source), Trees.Read(Target));

        // The same with nothing to copy: only the spelling differs.
        File.SetLastWriteTimeUtc(_folder.Write("source/README", "text"), new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        File.Move(_folder.At("target/README"), _folder.At("target/readme"));
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        Assert.Equal(Trees.Read(Source), Trees.Read(Target));
    }

    [Fact]
    public async Task Two_names_that_differ_in_case_are_not_mixed_up()
    {
        await using var server = await S3TestServer.StartAsync();
        server.Put("box/Readme", [1]);
        server.Put("box/README", [2]);
        server.Put("box/other", [3]);
        _folder.Write("target/readme", "old");
        var result = await Mirror.DownAsync(server, Target);
        if (Directory.EnumerateFiles(Target).Any(file => Path.GetFileName(file) == "readme"))
        {
            Assert.Equal((Outcome.Failed, 2), (result.Outcome, result.Failures.Count));
            Assert.Equal("old", File.ReadAllText(_folder.At("target/readme")));
        }
        else
        {
            Mirror.AssertDone(result);
            Assert.Equal(["README", "Readme", "other"], Trees.Read(Target).Keys);
        }
    }

    [Fact]
    public async Task Long_paths_empty_files_times_and_read_only_files_work()
    {
        var deep = string.Join('/', Enumerable.Repeat("a rather long name of a folder", 12));
        _folder.Write($"source/{deep}/x", "deep");
        _folder.Write("source/empty", "");
        _folder.Write("source/fixed", "new");
        File.SetAttributes(_folder.Write("target/fixed", "old"), FileAttributes.ReadOnly);
        File.SetAttributes(_folder.Write("target/fixed too", "old"), FileAttributes.ReadOnly);
        Mirror.AssertDone(await Mirror.AcrossAsync(Source, Target));
        Assert.Equal(Trees.Read(Source), Trees.Read(Target));
        Assert.Equal(File.GetLastWriteTimeUtc(_folder.At("source/empty")), File.GetLastWriteTimeUtc(_folder.At("target/empty")));
        Assert.Empty((await Mirror.AcrossAsync(Source, Target)).Copied);
    }

    [OnlyOn.WindowsFact]
    public async Task Names_that_only_windows_forbids_are_uploaded_and_refused_on_the_way_back()
    {
        // Possible with the long form of a path, and some programs create them.
        Directory.CreateDirectory(Source);
        foreach (var name in (string[])["NUL", "dot.", "space "])
        {
            await File.WriteAllTextAsync(@"\\?\" + _folder.At("source/" + name), name);
        }

        await using var server = await S3TestServer.StartAsync();
        Mirror.AssertDone(await Mirror.UpAsync(Source, server));
        Assert.Equal(["NUL", "dot.", "space "], Trees.Read(server).Keys);
        Assert.Equal(3, (await Mirror.DownAsync(server, Target)).Failures.Count);
        foreach (var name in (string[])["NUL", "dot.", "space "])
        {
            File.Delete(@"\\?\" + _folder.At("source/" + name));
        }
    }

    [OnlyOn.LinuxFact]
    public async Task Pipes_and_unreadable_names_do_not_hang_or_hide()
    {
        _folder.Write("source/a", "a");
        _folder.Write("target/extra", "extra");
        Shell($"mkfifo '{Source}/pipe'");
        var result = await Mirror.AcrossAsync(Source, Target);
        Mirror.AssertDone(result);
        Assert.Equal("pipe", Assert.Single(result.Notes).Key);

        // A name that is no UTF-8 cannot be copied under its own name, so it is an error, and nothing is deleted.
        _folder.Write("target/extra", "extra");
        Shell($"touch \"{Source}/$(printf 'bad\\377')\"");
        Assert.Equal(Outcome.Failed, (await Mirror.AcrossAsync(Source, Target)).Outcome);
        Assert.True(File.Exists(_folder.At("target/extra")));
        Shell($"rm \"{Source}/$(printf 'bad\\377')\"");
    }

    [Fact]
    public async Task What_a_dead_run_has_left_is_removed()
    {
        _folder.Write("source/a", "a");
        _folder.Write("target/a", "a");
        _folder.Write("target/dir/" + Names.NewTemporary(), "half");
        var result = await Mirror.AcrossAsync(Source, Target);
        Mirror.AssertDone(result);
        Assert.Equal(1, result.LeftoversRemoved);
        Assert.Equal(["a"], Trees.Read(Target).Keys);
    }

    private static void Shell(string command)
    {
        using var process = Process.Start("sh", ["-c", command]);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>On Windows a junction is used, because symbolic links need a special right there.</summary>
    private static bool TryLink(string link, string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, folder);
            return true;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, folder]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    /// <summary>A store that misbehaves in chosen ways.</summary>
    private sealed class Wrapped(IStore inner) : IStore
    {
        public Func<string, Task> OnOpen { get; init; } = _ => Task.CompletedTask;

        public Action<string, long> OnRead { get; init; } = (_, _) => { };

        public string? Forget { get; init; }

        public string Description => inner.Description;

        public bool HasFolders => inner.HasFolders;

        public bool KeepsChecksums => inner.KeepsChecksums;

        public async Task<Listing> ListAsync(CancellationToken stop)
        {
            var listing = await inner.ListAsync(stop);
            return listing with { Items = listing.Items.Where(pair => pair.Key != Forget).ToDictionary(pair => pair.Key, pair => pair.Value) };
        }

        public string? ReasonToRefuse(string key) => inner.ReasonToRefuse(key);

        public Task<StoredFacts> GetFactsAsync(Item item, CancellationToken stop) => inner.GetFactsAsync(item, stop);

        public Task<bool> ExistsAsync(string key, CancellationToken stop) => inner.ExistsAsync(key, stop);

        public async Task<IContent> OpenAsync(Item item, CancellationToken stop)
        {
            await OnOpen(item.Key);
            return new WatchedContent(await inner.OpenAsync(item, stop), offset => OnRead(item.Key, offset));
        }

        public Task<IStagedItem> StageAsync(string key, IContent content, bool commit, CancellationToken stop) => inner.StageAsync(key, content, commit, stop);

        public Task DeleteAsync(Item item, CancellationToken stop) => inner.DeleteAsync(item, stop);

        public Task FixCaseAsync(string key, CancellationToken stop) => inner.FixCaseAsync(key, stop);

        public Task<int> RemoveLeftoversAsync(CancellationToken stop) => inner.RemoveLeftoversAsync(stop);
    }

    private sealed class WatchedContent(IContent inner, Action<long> onRead) : IContent
    {
        public long Length => inner.Length;

        public DateTime? ModifiedUtc => inner.ModifiedUtc;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken stop)
        {
            onRead(offset);
            return inner.ReadAsync(offset, buffer, stop);
        }

        public void Confirm(ContentHashes? read) => inner.Confirm(read);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
