using MirrorBox.Core;
using MirrorBox.Core.Local;
using MirrorBox.Core.S3;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

/// <summary>
/// A small run with every kind of request in it, repeated with every fault at every request. After each one:
/// success means an exact mirror, every object is old or new and complete, and nothing was deleted if anything failed before.
/// Then the run is repeated without faults and must finish the work.
/// </summary>
public class FaultTests
{
    private static readonly string[] Extras = ["old/1", "old/2"];

    /// <summary>These go away, so a run must succeed in spite of them.</summary>
    [Theory]
    [InlineData(Fault.Error)]
    [InlineData(Fault.Throttled)]
    [InlineData(Fault.CutBefore)]
    [InlineData(Fault.AnswerLost)]
    [InlineData(Fault.CutInside)]
    [InlineData(Fault.ErrorInside200)]
    public async Task One_passing_fault_at_any_request_changes_nothing(Fault fault)
    {
        await SweepAsync(up: true, fault, forever: false, Mirror.Impatient, mustSucceed: true);
        await SweepAsync(up: false, fault, forever: false, Mirror.Impatient, mustSucceed: true);
    }

    /// <summary>Here the limit is real time. Many attempts make up for a machine that stalls.</summary>
    [Fact]
    public async Task A_server_that_says_nothing_is_asked_again()
    {
        var retries = Mirror.Impatient with { IdleLimit = TimeSpan.FromSeconds(0.5), Attempts = 30 };
        await SweepAsync(up: true, Fault.Silence, forever: false, retries, mustSucceed: true);
        await SweepAsync(up: false, Fault.StallInside, forever: false, retries, mustSucceed: true);
    }

    /// <summary>The server refuses, or it lies. The run may fail, but it must not claim success and must not delete.</summary>
    [Theory]
    [InlineData(Fault.Forbidden)]
    [InlineData(Fault.HalfAnswer)]
    [InlineData(Fault.MissingEntry)]
    [InlineData(Fault.NoNextPage)]
    [InlineData(Fault.StoresHalf)]
    public async Task One_refusal_or_wrong_answer_at_any_request_does_no_harm(Fault fault)
    {
        await SweepAsync(up: true, fault, forever: false, Mirror.Impatient, mustSucceed: false);
        await SweepAsync(up: false, fault, forever: false, Mirror.Impatient, mustSucceed: false);
    }

    /// <summary>
    /// The target is still empty, so there is nothing to delete that would make the run ask again. The missing files are only noticed
    /// if the listing itself is not believed.
    /// </summary>
    [Theory]
    [InlineData(Fault.MissingEntry)]
    [InlineData(Fault.NoNextPage)]
    public async Task A_listing_with_a_hole_is_not_believed(Fault fault)
    {
        await using var server = await S3TestServer.StartAsync(new S3TestOptions { PageSize = 3 });
        using var folder = new TestFolder();
        for (var i = 0; i < 8; i++)
        {
            server.Put($"box/{i}", [1]);
        }

        for (var page = 1; page <= 2; page++)
        {
            server.ForgetRequests();
            server.OnRequest = request => Task.FromResult(request.Number == page ? fault : Fault.None);
            var result = await Mirror.DownAsync(server, folder.At("target"));
            Assert.Equal(Outcome.Failed, result.Outcome);
            Assert.Contains("cannot be trusted", Assert.Single(result.Failures).Reason);
            Assert.Empty(Trees.Read(folder.At("target")));
        }
    }

    /// <summary>The server is lost for good after any number of requests.</summary>
    [Theory]
    [InlineData(Fault.Error)]
    [InlineData(Fault.CutBefore)]
    [InlineData(Fault.AnswerLost)]
    public async Task A_server_that_goes_away_at_any_request_does_no_harm(Fault fault)
    {
        await SweepAsync(up: true, fault, forever: true, Mirror.Impatient with { Attempts = 2 }, mustSucceed: false);
        await SweepAsync(up: false, fault, forever: true, Mirror.Impatient with { Attempts = 2 }, mustSucceed: false);
    }

    /// <summary>The disk is full or a file is locked at any step of writing to a folder.</summary>
    [Fact]
    public async Task An_error_at_any_step_in_the_target_folder_does_no_harm()
    {
        foreach (var step in Enum.GetValues<LocalStep>())
        {
            for (var number = 1; ; number++)
            {
                await using var scene = await Scene.CreateAsync(up: false);
                var left = number;
                Task Break(LocalStep reached, string key) => reached == step && --left == 0 ? throw new IOException("The disk is full.") : Task.CompletedTask;
                var result = await Mirror.DownAsync(scene.Server, scene.Target, new MirrorOptions { Parallel = 1 }, onStep: Break);
                if (left > 0)
                {
                    Assert.True(number > 1);
                    Mirror.AssertDone(result);
                    break;
                }

                Assert.Equal(Outcome.Failed, result.Outcome);
                scene.AssertOldOrNew(step is LocalStep.BeforeDelete or LocalStep.AfterDelete);
                Assert.Empty(Directory.EnumerateFiles(scene.Target, ".mirrorbox-*", SearchOption.AllDirectories));
                Mirror.AssertDone(await scene.RunAsync(Mirror.Impatient));
                scene.AssertExact();
            }
        }
    }

    [Fact]
    public async Task Cancelling_at_any_request_does_no_harm_and_leaves_no_upload()
    {
        for (var number = 1; ; number++)
        {
            await using var scene = await Scene.CreateAsync(up: true);
            using var stop = new CancellationTokenSource();
            var abortable = 0;
            scene.Server.OnRequest = async request =>
            {
                if (request.Number == number)
                {
                    abortable = scene.Server.UnfinishedUploads.Count;
                    await stop.CancelAsync();
                }

                return Fault.None;
            };
            var result = await Mirror.UpAsync(scene.Source, scene.Server, new MirrorOptions { Parallel = 1 }, stop: stop.Token);
            var reached = scene.Server.Requests.Count >= number;
            scene.Server.OnRequest = null;
            if (!reached)
            {
                Mirror.AssertDone(result);
                break;
            }

            // The last request may have been answered before the client noticed.
            Assert.Contains(result.Outcome, (Outcome[])[Outcome.Interrupted, Outcome.Done]);
            scene.AssertOldOrNew(scene.Server.Requests.Any(request => request.Operation == "Delete"));
            if (abortable > 0 && scene.Server.Requests.First(request => request.Number == number).Operation is "UploadPart" or "CompleteUpload")
            {
                Assert.Empty(scene.Server.UnfinishedUploads);
            }

            Mirror.AssertDone(await scene.RunAsync(Mirror.Impatient));
            scene.AssertExact();
        }
    }

    private static async Task SweepAsync(bool up, Fault fault, bool forever, RetryPolicy retries, bool mustSucceed)
    {
        var last = 1;
        for (var number = 1; number <= last; number++)
        {
            await using var scene = await Scene.CreateAsync(up);
            var broken = "";
            scene.Server.OnRequest = request =>
            {
                var hit = request.Number == number || forever && request.Number > number;
                if (request.Number == number)
                {
                    broken = request.Operation;
                }

                return Task.FromResult(hit ? fault : Fault.None);
            };
            var result = await scene.RunAsync(retries);
            var requests = scene.Server.Requests;
            scene.Server.OnRequest = null;
            last = Math.Max(last, number == 1 && forever ? 1000 : requests.Count);
            var where = $"{fault} at request {number} ({broken}): {result.Outcome}, {string.Join("; ", result.Failures)}";
            if (broken.Length == 0)
            {
                Assert.True(number > (up ? 20 : 10), "A run has at least so many requests.");
                break;
            }

            if (result.Outcome == Outcome.Done)
            {
                scene.AssertExact(where);
            }
            else
            {
                Assert.False(mustSucceed, where);
                Assert.True(result.Outcome == Outcome.Failed, where);
                Assert.NotEmpty(result.Failures);
            }

            // Only a fault that comes after the first deletion may leave a target with some deletions done.
            scene.AssertOldOrNew(result.Outcome == Outcome.Done || result.Deleted.Count > 0 || broken == "Delete", where, trustServer: fault != Fault.StoresHalf);
            Mirror.AssertDone(await scene.RunAsync(Mirror.Impatient));
            scene.AssertExact(where);
        }
    }

    /// <summary>New, changed, equal, empty and large files, two that must go, and more than one page in every listing.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        private readonly TestFolder _folder = new();
        private readonly bool _up;
        private SortedDictionary<string, string> _old = [];
        private SortedDictionary<string, string> _new = [];

        private Scene(bool up, S3TestServer server)
        {
            _up = up;
            Server = server;
        }

        public S3TestServer Server { get; }

        public string Source => _folder.At("source");

        public string Target => _folder.At("target");

        public static async Task<Scene> CreateAsync(bool up)
        {
            var scene = new Scene(up, await S3TestServer.StartAsync(new S3TestOptions { PageSize = 3, LeastPartBytes = 1 }));
            Dictionary<string, byte[]> before = new()
            {
                ["same"] = Trees.Bytes(1, 300),
                ["same-large"] = Trees.Bytes(2, 2500),
                ["changed"] = Trees.Bytes(3, 300),
                ["changed-large"] = Trees.Bytes(4, 2500),
                [Extras[0]] = Trees.Bytes(5, 100),
                [Extras[1]] = Trees.Bytes(6, 100),
            };
            Dictionary<string, byte[]> after = new()
            {
                ["same"] = before["same"],
                ["same-large"] = before["same-large"],
                ["changed"] = Trees.Bytes(13, 300),
                ["changed-large"] = Trees.Bytes(14, 2500),
                ["new"] = Trees.Bytes(15, 400),
                ["new-empty"] = [],
            };

            // The large object that is already there was sent in parts, so its ETag is no MD5.
            foreach (var (key, content) in before)
            {
                scene._folder.Write((up ? "before/" : "target/") + key, content);
            }

            if (up)
            {
                Mirror.AssertDone(await Mirror.UpAsync(scene._folder.At("before"), scene.Server));
                scene.Server.StartUpload("box/changed-large");
                foreach (var (key, content) in after)
                {
                    scene._folder.Write("source/" + key, content);
                }
            }
            else
            {
                foreach (var (key, content) in after)
                {
                    scene._folder.Write("origin/" + key, content);
                }

                Mirror.AssertDone(await Mirror.UpAsync(scene._folder.At("origin"), scene.Server));
            }

            scene._old = scene.ReadTarget();
            scene._new = new(after.ToDictionary(pair => pair.Key, pair => Trees.Hash(pair.Value)), StringComparer.Ordinal);
            scene.Server.ForgetRequests();
            return scene;
        }

        public Task<MirrorResult> RunAsync(RetryPolicy retries) => _up
            ? Mirror.UpAsync(Source, Server, new MirrorOptions { Parallel = 1 }, retries)
            : Mirror.DownAsync(Server, Target, new MirrorOptions { Parallel = 1 }, retries);

        public void AssertExact(string where = "")
        {
            Assert.True(_new.SequenceEqual(ReadTarget()), where);
            Assert.True(Server.UnfinishedUploads.Count == 0, where);
        }

        public void AssertOldOrNew(bool mayHaveDeleted, string where = "", bool trustServer = true)
        {
            var now = ReadTarget();
            foreach (var key in _old.Keys.Union(_new.Keys))
            {
                var found = now.GetValueOrDefault(key);
                var isExtra = !_new.ContainsKey(key);
                Assert.True(found is not null && (found == _old.GetValueOrDefault(key) || found == _new.GetValueOrDefault(key) || !trustServer)
                    || found is null && (isExtra ? mayHaveDeleted : !_old.ContainsKey(key)), $"{key} after {where}");
            }

            // Not even for a moment was there anything else.
            foreach (var (key, hash) in Server.Versions.Where(_ => _up && trustServer))
            {
                Assert.True(_new.GetValueOrDefault(key["box/".Length..]) == hash, $"{key} after {where}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            _folder.Dispose();
        }

        private SortedDictionary<string, string> ReadTarget() => _up ? Trees.Read(Server) : Trees.Read(Target);
    }
}
