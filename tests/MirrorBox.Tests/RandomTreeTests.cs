using MirrorBox.Core;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

/// <summary>
/// Random changes at the source and at the target. The model is a dictionary: after a run the target must be equal to it, and
/// the numbers in the plan must be the ones that the two dictionaries give.
/// </summary>
public class RandomTreeTests
{
    private static readonly string[] Names =
    [
        "a", "b", "a.txt", "ä", "a\u0308", "日本語", "📦", "with space", "plus+and%25", "semi;colon&=", "#hash", "~", "quote'", "{x}", "-", "..dots", "é.e\u0301",
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Folder_to_bucket(int seed)
    {
        await using var server = await S3TestServer.StartAsync(new S3TestOptions { PageSize = 7, LeastPartBytes = 1 });
        using var folder = new TestFolder();
        var random = new Random(seed);
        SortedDictionary<string, byte[]> model = new(StringComparer.Ordinal);
        for (var round = 0; round < 25; round++)
        {
            Change(random, model, folder, "source/", random.Next(1, 12));
            if (random.Next(4) == 0)
            {
                server.Put("box/" + RandomKey(random), Trees.Bytes(random.Next(), 50));
            }

            server.OnRequest = random.Next(3) == 0 ? Unreliable(random.Next()) : null;
            await CheckAsync(model, Trees.Read(server), () => Mirror.UpAsync(folder.At("source"), server, Many, Mirror.Impatient with { Attempts = 12 }), () => Trees.Read(server));
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Bucket_to_folder(int seed)
    {
        await using var server = await S3TestServer.StartAsync(new S3TestOptions { PageSize = 7, LeastPartBytes = 1, OpaqueETags = seed == 6 });
        using var folder = new TestFolder();
        var random = new Random(seed);
        SortedDictionary<string, byte[]> model = new(StringComparer.Ordinal);
        for (var round = 0; round < 25; round++)
        {
            Change(random, model, folder, "source/", random.Next(1, 12));
            server.OnRequest = null;
            Mirror.AssertDone(await Mirror.UpAsync(folder.At("source"), server, Many));
            if (random.Next(4) == 0)
            {
                SpoilTarget(random, folder);
            }

            server.OnRequest = random.Next(3) == 0 ? Unreliable(random.Next()) : null;
            await CheckAsync(model, Trees.Read(folder.At("target")),
                () => Mirror.DownAsync(server, folder.At("target"), Many, Mirror.Impatient with { Attempts = 12 }), () => Trees.Read(folder.At("target")));
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Folder_to_folder(int seed)
    {
        using var folder = new TestFolder();
        var random = new Random(seed);
        SortedDictionary<string, byte[]> model = new(StringComparer.Ordinal);
        for (var round = 0; round < 40; round++)
        {
            Change(random, model, folder, "source/", random.Next(1, 12));
            if (random.Next(4) == 0)
            {
                SpoilTarget(random, folder);
            }

            // Between folders there is no checksum, so a file with equal content and another time is copied too.
            await CheckAsync(model, Trees.Read(folder.At("target")),
                () => Mirror.AcrossAsync(folder.At("source"), folder.At("target"), Many), () => Trees.Read(folder.At("target")), mayCopyMore: true);
        }
    }

    private static MirrorOptions Many => new() { Parallel = 4, MaxDelete = 1000, AllowEmptySource = true };

    private static async Task CheckAsync(
        SortedDictionary<string, byte[]> model, SortedDictionary<string, string> before, Func<Task<MirrorResult>> run, Func<SortedDictionary<string, string>> read,
        bool mayCopyMore = false)
    {
        var wanted = new SortedDictionary<string, string>(model.ToDictionary(pair => pair.Key, pair => Trees.Hash(pair.Value)), StringComparer.Ordinal);
        var result = await run();
        Mirror.AssertDone(result);
        Assert.Equal(wanted, read());
        Assert.Equal(wanted.Keys.Except(before.Keys).Order(StringComparer.Ordinal), result.Plan!.Copies.Where(copy => copy.Replaces is null).Select(copy => copy.Source.Key));
        Assert.Equal(before.Keys.Except(wanted.Keys).Order(StringComparer.Ordinal), result.Deleted);
        var changed = wanted.Where(pair => before.TryGetValue(pair.Key, out var old) && old != pair.Value).Select(pair => pair.Key).ToList();
        var replaced = result.Plan.Copies.Where(copy => copy.Replaces is not null).Select(copy => copy.Source.Key).ToList();
        Assert.Equal(changed, mayCopyMore ? replaced.Intersect(changed) : replaced);

        var again = await run();
        Mirror.AssertDone(again);
        Assert.Empty(again.Copied.Concat(again.Deleted));
    }

    private static void Change(Random random, SortedDictionary<string, byte[]> model, TestFolder folder, string root, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (model.Count > 0 && random.Next(3) == 0)
            {
                var gone = model.Keys.ElementAt(random.Next(model.Count));
                model.Remove(gone);
                File.Delete(folder.At(root + gone));
                continue;
            }

            // A name can change from a file to a folder and back.
            var key = model.Count > 0 && random.Next(3) == 0 ? model.Keys.ElementAt(random.Next(model.Count)) : RandomKey(random);
            foreach (var clash in model.Keys.Where(other => other.StartsWith(key + "/", StringComparison.Ordinal) || key.StartsWith(other + "/", StringComparison.Ordinal)).ToList())
            {
                model.Remove(clash);
                File.Delete(folder.At(root + clash));
            }

            if (Directory.Exists(folder.At(root + key)))
            {
                Directory.Delete(folder.At(root + key), recursive: true);
            }

            // Few sizes, so that a changed file often keeps its size.
            var content = Trees.Bytes(random.Next(), random.Next(6) switch { 0 => 0, 1 => 1000, 2 => 1001, 3 => 3500, _ => 60 });
            model[key] = content;
            folder.Write(root + key, content);
        }

        Directory.CreateDirectory(folder.At(root.TrimEnd('/')));
    }

    private static void SpoilTarget(Random random, TestFolder folder)
    {
        var key = "target/" + RandomKey(random);
        try
        {
            folder.Write(key, Trees.Bytes(random.Next(), 40));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The name is a folder, or a part of it is a file.
        }
    }

    private static string RandomKey(Random random) => string.Join('/', Enumerable.Range(0, random.Next(1, 4)).Select(_ => Names[random.Next(Names.Length)]));

    private static Func<S3TestRequest, Task<Fault>> Unreliable(int seed)
    {
        var random = new Random(seed);
        Fault[] faults = [Fault.Error, Fault.Throttled, Fault.CutBefore, Fault.AnswerLost, Fault.CutInside, Fault.ErrorInside200];
        return _ =>
        {
            lock (random)
            {
                return Task.FromResult(random.Next(8) == 0 ? faults[random.Next(faults.Length)] : Fault.None);
            }
        };
    }
}
