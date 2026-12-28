using System.Text;
using MirrorBox.Core;
using MirrorBox.Core.S3;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

public class BucketTests
{
    [Fact]
    public async Task An_etag_that_is_no_md5_is_not_taken_for_one()
    {
        // Encrypted objects have ETags that look like an MD5. Large ones have the number of parts at the end.
        await using var server = await StartAsync(new S3TestOptions { OpaqueETags = true, LeastPartBytes = 1 });
        using var folder = new TestFolder();
        folder.Write("source/small", Trees.Bytes(1, 500));
        folder.Write("source/large", Trees.Bytes(2, 5000));
        Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server));
        Assert.EndsWith("-5", server.Snapshot()["box/large"].ETag);

        var again = await Mirror.UpAsync(folder.At("source"), server);
        Assert.Equal((0, 2), (again.Copied.Count, again.Plan!.Same.Count));
        Mirror.AssertDone(await Mirror.DownAsync(server, folder.At("target")));
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(folder.At("target")));

        folder.Write("source/large", Trees.Bytes(3, 5000));
        Assert.Equal(["large"], (await Mirror.UpAsync(folder.At("source"), server)).Copied);
    }

    [Fact]
    public async Task Without_a_checksum_the_time_in_the_metadata_decides_and_without_a_time_the_file_is_copied()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        var time = File.GetLastWriteTimeUtc(folder.Write("source/a", "old text"));
        var seconds = ((decimal)(time - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond).ToString(System.Globalization.CultureInfo.InvariantCulture);
        void Put(string? mtime) => server.Put("box/a", Encoding.UTF8.GetBytes("new text"), "0123456789abcdef0123456789abcdef-2", mtime is null ? null : new Dictionary<string, string> { ["x-amz-meta-mtime"] = mtime });

        // This is the change that can be missed: equal size, equal time, no checksum. Only --full finds it.
        Put(seconds);
        Assert.Empty((await Mirror.UpAsync(folder.At("source"), server)).Copied);
        Assert.Equal(["a"], (await Mirror.UpAsync(folder.At("source"), server, new MirrorOptions { Full = true })).Copied);

        foreach (var other in (string?[])["1", "nonsense", "99999999999999999999", null])
        {
            Put(other);
            Assert.Equal(["a"], (await Mirror.UpAsync(folder.At("source"), server)).Copied);
        }
    }

    [Fact]
    public async Task The_full_check_finds_and_repairs_damage_that_the_metadata_hides()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "right");
        Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server));
        var stored = server.Snapshot()["box/a"];
        server.Put("box/a", Encoding.UTF8.GetBytes("wrong"), stored.ETag, stored.Metadata);

        Assert.Empty((await Mirror.UpAsync(folder.At("source"), server)).Copied);

        // On the way back the checksum does not fit, so the damaged content does not get its name.
        var down = await Mirror.DownAsync(server, folder.At("target"));
        Assert.Equal(Outcome.Failed, down.Outcome);
        Assert.Contains("checksum", Assert.Single(down.Failures).Reason);
        Assert.Empty(Trees.Read(folder.At("target")));

        Assert.Equal(["a"], (await Mirror.UpAsync(folder.At("source"), server, new MirrorOptions { Full = true })).Copied);
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(server));
    }

    [Fact]
    public async Task Only_the_prefix_is_touched()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "a");
        foreach (var key in (string[])["boxes/a", "box-old/a", "box", "other", "box/extra"])
        {
            server.Put(key, [1]);
        }

        server.StartUpload("boxes/a");
        server.StartUpload("box/a");
        var result = await Mirror.UpAsync(folder.At("source"), server);
        Mirror.AssertDone(result);
        Assert.Equal((1, "extra"), (result.LeftoversRemoved, Assert.Single(result.Deleted)));
        Assert.Equal(["box", "box-old/a", "box/a", "boxes/a", "other"], server.Snapshot().Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["boxes/a"], server.UnfinishedUploads);
    }

    [Fact]
    public async Task Deleting_a_strange_key_does_not_hit_another_one()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/b", "b");
        foreach (var key in (string[])["box/a/../b", "box/./b", "box//b", "box/b/", "box/%2e%2e/b", "box/a b", "box/a+b", "box/a%20b", "box/a?x=1#y", "box/a\nb"])
        {
            server.Put(key, [1]);
        }

        var result = await Mirror.UpAsync(folder.At("source"), server);
        Mirror.AssertDone(result);
        Assert.Equal(10, result.Deleted.Count);
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(server));
    }

    [Fact]
    public async Task Hostile_keys_do_not_leave_the_target_folder_and_prevent_deletions()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("precious", "outside");
        folder.Write("target/extra", "extra");
        server.Put("box/good", [1]);
        foreach (var key in (string[])["box/../precious", "box/x/../../precious", "box//precious", "box/.."])
        {
            server.Put(key, [1]);
        }

        var result = await Mirror.DownAsync(server, folder.At("target"));
        Assert.Equal(Outcome.Failed, result.Outcome);
        Assert.Equal(4, result.Failures.Count);
        Assert.Equal("outside", File.ReadAllText(folder.At("precious")));
        Assert.Equal(["extra", "good"], Trees.Read(folder.At("target")).Keys);
    }

    [Fact]
    public async Task Empty_objects_that_stand_for_folders_are_no_files()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        server.Put("box/", []);
        server.Put("box/photos/", []);
        server.Put("box/photos/a", [1]);
        Mirror.AssertDone(await Mirror.DownAsync(server, folder.At("target")));
        Assert.Equal(["photos/a"], Trees.Read(folder.At("target")).Keys);
    }

    [Fact]
    public async Task Parts_are_sent_in_parallel_but_never_more_than_allowed()
    {
        const int parallel = 3;
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/large", Trees.Bytes(1, 9 * Mirror.PartBytes));
        folder.Write("source/large-too", Trees.Bytes(2, 9 * Mirror.PartBytes + 1));

        // The first parts are only answered when three of them are here at once.
        var waiting = 0;
        var together = new TaskCompletionSource();
        server.OnRequest = async request =>
        {
            if (request.Operation == "UploadPart")
            {
                if (Interlocked.Increment(ref waiting) == parallel)
                {
                    together.TrySetResult();
                }

                await together.Task.WaitAsync(TimeSpan.FromMinutes(1));
            }

            return Fault.None;
        };
        Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server, new MirrorOptions { Parallel = parallel }));
        Assert.Equal(parallel, server.MostRequestsAtOnce);
        Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(server));
        Assert.EndsWith("-10", server.Snapshot()["box/large-too"].ETag);
    }

    [Fact]
    public async Task A_lost_answer_to_create_or_complete_leaves_no_second_upload()
    {
        foreach (var operation in (string[])["CreateUpload", "CompleteUpload", "AbortUpload"])
        {
            await using var server = await StartAsync(new S3TestOptions { LeastPartBytes = 1, ListsUploadsByExactKey = true });
            using var folder = new TestFolder();
            folder.Write("source/large", Trees.Bytes(1, 5000));
            server.StartUpload("box/large");
            var lost = 0;
            server.OnRequest = request => Task.FromResult(request.Operation == operation && Interlocked.Increment(ref lost) == 1 ? Fault.AnswerLost : Fault.None);
            Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server));
            Assert.True(lost > 0);
            Assert.Empty(server.UnfinishedUploads);
            Assert.Equal(Trees.Read(folder.At("source")), Trees.Read(server));
            Assert.Single(server.Versions);
        }
    }

    [Fact]
    public async Task An_upload_that_disappears_is_not_taken_for_a_success()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/large", Trees.Bytes(1, 5000));
        server.Put("box/large", Trees.Bytes(2, 5000));
        server.Put("box/extra", [1]);
        server.OnRequest = request =>
        {
            if (request.Operation == "CompleteUpload")
            {
                server.DropUploads();
            }

            return Task.FromResult(Fault.None);
        };
        var result = await Mirror.UpAsync(folder.At("source"), server);
        Assert.Equal(Outcome.Failed, result.Outcome);
        Assert.Contains("NoSuchUpload", Assert.Single(result.Failures).Reason);
        Assert.Contains("box/extra", server.Snapshot().Keys);
        Assert.Equal(Trees.Hash(Trees.Bytes(2, 5000)), Trees.Read(server)["large"]);
        Assert.Empty(server.UnfinishedUploads);
    }

    [Fact]
    public async Task A_download_goes_on_where_it_broke_and_notices_a_new_version()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        var content = Trees.Bytes(1, 700_000);
        server.Put("box/a", content);
        server.OnRequest = request => Task.FromResult(request is { Operation: "Get" } && server.Requests.Count(other => other.Operation == "Get") <= 3 ? Fault.CutInside : Fault.None);
        Mirror.AssertDone(await Mirror.DownAsync(server, folder.At("target")));
        Assert.Equal(Trees.Hash(content), Trees.Read(folder.At("target"))["a"]);

        // Between the first half and the rest the object is replaced. The two halves must not be joined.
        var newer = Trees.Bytes(2, 700_000);
        server.Put("box/a", Trees.Bytes(3, 700_000));
        var cut = false;
        server.OnRequest = request =>
        {
            if (request.Operation != "Get")
            {
                return Task.FromResult(Fault.None);
            }

            if (!cut)
            {
                cut = true;
                return Task.FromResult(Fault.CutInside);
            }

            server.Put("box/a", newer);
            return Task.FromResult(Fault.None);
        };
        Mirror.AssertDone(await Mirror.DownAsync(server, folder.At("target")));
        Assert.Equal(Trees.Hash(newer), Trees.Read(folder.At("target"))["a"]);
    }

    [Fact]
    public async Task Errors_that_do_not_go_away_are_not_tried_again()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "a");
        server.OnRequest = request => Task.FromResult(request.Operation == "Put" ? Fault.Forbidden : Fault.None);
        Assert.Equal(Outcome.Failed, (await Mirror.UpAsync(folder.At("source"), server)).Outcome);
        Assert.Single(server.Requests, request => request.Operation == "Put");

        server.ForgetRequests();
        server.OnRequest = request => Task.FromResult(request.Operation == "Put" ? Fault.Error : Fault.None);
        Assert.Equal(Outcome.Failed, (await Mirror.UpAsync(folder.At("source"), server)).Outcome);
        Assert.Equal(Mirror.Impatient.Attempts, server.Requests.Count(request => request.Operation == "Put"));
    }

    [Fact]
    public async Task Retry_after_is_respected()
    {
        await using var server = await StartAsync();
        using var folder = new TestFolder();
        folder.Write("source/a", "a");
        List<TimeSpan> pauses = [];
        var retries = Mirror.Impatient with
        {
            Random = () => 0,
            Wait = (pause, _) =>
            {
                pauses.Add(pause);
                return Task.CompletedTask;
            },
        };
        server.OnRequest = request => Task.FromResult(request.Number == 1 ? Fault.Throttled : request.Number == 2 ? Fault.Error : Fault.None);
        Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server, new MirrorOptions { Parallel = 1 }, retries));
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.Zero], pauses);
    }

    [Fact]
    public async Task Messages_do_not_contain_keys()
    {
        await using var server = await StartAsync();
        List<string> log = [];
        var progress = new RunProgress { Log = log.Add };
        using var wrong = new S3Client(new S3Location(server.Endpoint, "us-east-1", "demo"), new Credentials(S3TestServer.AccessKeyId, "hush-wrong-secret"), Mirror.Impatient, 1, Throttle.None, progress);
        var result = await Mirror.RunAsync(Mirror.Bucket(wrong), Mirror.Folder("unused"));
        var text = Assert.Single(result.Failures).Reason;
        Assert.Contains("SignatureDoesNotMatch", text);

        server.OnRequest = _ => Task.FromResult(Fault.Error);
        await Mirror.RunAsync(Mirror.Bucket(wrong), Mirror.Folder("unused"));
        Assert.NotEmpty(log);
        Assert.All(log.Append(text), line => Assert.DoesNotMatch("(?i)hush|" + S3TestServer.AccessKeyId + "|signature=", line));
    }

    [Fact]
    public async Task Another_writer_at_the_target_stops_the_deletions()
    {
        foreach (var intrude in (Action<S3TestServer>[])[server => server.Put("box/unknown", [1]), server => server.Put("box/extra", [2]), server => server.Put("box/a", [3]), server => server.Remove("box/same")])
        {
            await using var server = await StartAsync();
            using var folder = new TestFolder();
            folder.Write("source/a", "a");
            folder.Write("source/same", "same");
            server.Put("box/same", Encoding.UTF8.GetBytes("same"));
            server.Put("box/extra", [1]);
            var copied = false;
            server.OnRequest = request =>
            {
                if (copied && request.Operation == "List")
                {
                    intrude(server);
                }

                copied |= request.Operation == "Put";
                return Task.FromResult(Fault.None);
            };
            var result = await Mirror.UpAsync(folder.At("source"), server);
            Assert.Equal(Outcome.Failed, result.Outcome);
            Assert.DoesNotContain(server.Requests, request => request.Operation == "Delete");
        }
    }

    private static Task<S3TestServer> StartAsync(S3TestOptions? options = null) => S3TestServer.StartAsync(options ?? new S3TestOptions { LeastPartBytes = 1 });
}
