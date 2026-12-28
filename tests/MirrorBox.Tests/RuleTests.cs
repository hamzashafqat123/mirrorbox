using MirrorBox.Cli;
using MirrorBox.Core;
using MirrorBox.Core.S3;

namespace MirrorBox.Tests;

public class RuleTests
{
    [Theory]
    [InlineData("photos/2026/ä ö.jpg", true, true)]
    [InlineData("a", true, true)]
    [InlineData("", false, false)]
    [InlineData("../a", false, false)]
    [InlineData("a/../../b", false, false)]
    [InlineData("a/./b", false, false)]
    [InlineData("/etc/passwd", false, false)]
    [InlineData("a//b", false, false)]
    [InlineData("a/", false, false)]
    [InlineData("a\0b", false, false)]
    [InlineData(".mirrorbox-0123456789abcdef0123456789abcdef.tmp", false, false)]
    [InlineData("..\\..\\a", false, true)]
    [InlineData("C:\\a", false, true)]
    [InlineData("C:a", false, true)]
    [InlineData("a:stream", false, true)]
    [InlineData("a\nb", false, true)]
    [InlineData("what?", false, true)]
    [InlineData("name.", false, true)]
    [InlineData("folder /a", false, true)]
    [InlineData("NUL", false, true)]
    [InlineData("a/con.txt", false, true)]
    [InlineData("com1 .log", false, true)]
    [InlineData("LPT\u00B2", false, true)]
    [InlineData("CONIN$", false, true)]
    [InlineData("console.txt", true, true)]
    [InlineData("com10", true, true)]
    [InlineData("...", false, true)]
    [InlineData("..a", true, true)]
    public void Keys_that_are_no_safe_names_are_refused(string key, bool windows, bool linux)
    {
        Assert.Equal(windows, Names.ReasonToRefuseAsPath(key, windows: true) is null);
        Assert.Equal(linux, Names.ReasonToRefuseAsPath(key, windows: false) is null);
    }

    [Fact]
    public void Names_have_a_greatest_length()
    {
        Assert.Null(Names.ReasonToRefuseAsPath(new string('ä', 255), windows: true));
        Assert.NotNull(Names.ReasonToRefuseAsPath(new string('ä', 128), windows: false));
        Assert.Null(Names.ReasonToRefuseAsKey(new string('a', 1024)));
        Assert.NotNull(Names.ReasonToRefuseAsKey(new string('ä', 513)));
        Assert.NotNull(Names.ReasonToRefuseAsKey("half a character \ud83d"));
        Assert.Null(Names.ReasonToRefuseAsKey("a whole one \ud83d\udce6"));
    }

    [Fact]
    public void Names_that_a_target_without_case_cannot_hold_together_are_problems()
    {
        var pairing = Planner.PairUp(Items("Readme", "README", "docs/a", "Docs/b", "x", "X/y", "fine"), Target("readme", "old"), StringComparer.OrdinalIgnoreCase, true, _ => null);
        Assert.Equal(["Docs/b", "README", "Readme", "X/y", "docs/a", "x"], pairing.Problems.Select(problem => problem.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["fine"], pairing.New.Select(item => item.Key));
        Assert.Equal(["old"], pairing.Extra.Select(item => item.Key));

        Assert.Empty(Planner.PairUp(Items("Readme", "README", "docs/a", "Docs/b"), Target(), StringComparer.Ordinal, true, _ => null).Problems);
        Assert.Equal(2, Planner.PairUp(Items("a", "a/b"), Target(), StringComparer.Ordinal, true, _ => null).Problems.Count);
        Assert.Empty(Planner.PairUp(Items("a", "a/b"), Target(), StringComparer.Ordinal, false, _ => null).Problems);
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_not_deleted_where_case_does_not_count()
    {
        var pairing = Planner.PairUp(Items("README", "Docs/new"), Target("Readme", "docs/old"), StringComparer.OrdinalIgnoreCase, true, _ => null);
        var plan = Planner.Build(pairing, _ => true, StringComparer.OrdinalIgnoreCase, true, []);
        Assert.Equal(["docs/old"], plan.Deletes.Select(item => item.Key));
        Assert.Equal(["Docs/new", "README"], plan.Respell);
        Assert.Equal(["Docs/new"], plan.Copies.Select(copy => copy.Source.Key));
    }

    [Fact]
    public void Files_whose_place_is_taken_wait_for_the_deletions()
    {
        var pairing = Planner.PairUp(Items("a", "b/c/d", "e"), Target("a/x/y", "b", "e"), StringComparer.Ordinal, true, _ => null);
        var plan = Planner.Build(pairing, _ => false, StringComparer.Ordinal, true, []);
        Assert.Equal([("a", true), ("b/c/d", true), ("e", false)], plan.Copies.Select(copy => (copy.Source.Key, copy.Blocked)));
    }

    [Theory]
    [InlineData(500, null, true)]
    [InlineData(502, null, true)]
    [InlineData(503, "SlowDown", true)]
    [InlineData(429, null, true)]
    [InlineData(524, null, true)]
    [InlineData(400, "RequestTimeout", true)]
    [InlineData(400, "BadDigest", true)]
    [InlineData(200, "InternalError", true)]
    [InlineData(400, "InvalidPart", false)]
    [InlineData(403, "AccessDenied", false)]
    [InlineData(403, "SignatureDoesNotMatch", false)]
    [InlineData(403, "RequestTimeTooSkewed", false)]
    [InlineData(404, "NoSuchBucket", false)]
    [InlineData(412, null, false)]
    [InlineData(501, "NotImplemented", false)]
    [InlineData(301, "PermanentRedirect", false)]
    public void Only_errors_that_can_go_away_are_tried_again(int status, string? code, bool again) =>
        Assert.Equal(again, new RetryPolicy().PauseAfter(1, new S3Exception("GET a", status, code)) is not null);

    [Fact]
    public void Pauses_grow_are_random_and_respect_the_server()
    {
        var least = new RetryPolicy { Random = () => 0 };
        var most = new RetryPolicy { Random = () => 1, Attempts = 100 };
        Assert.Equal([0.2, 0.4, 0.8, 1.6, 20], new[] { 1, 2, 3, 4, 50 }.Select(attempt => most.PauseAfter(attempt, new IOException())!.Value.TotalSeconds));
        Assert.Equal(TimeSpan.Zero, least.PauseAfter(3, new IOException()));
        Assert.Null(least.PauseAfter(6, new IOException()));
        Assert.Equal(7, least.PauseAfter(1, new S3Exception("GET a", 503, "SlowDown", TimeSpan.FromSeconds(7)))!.Value.TotalSeconds);
        Assert.Null(least.PauseAfter(1, new S3Exception("GET a", 503, "SlowDown", TimeSpan.FromHours(1))));
    }

    [Fact]
    public async Task The_bandwidth_limit_holds_for_all_transfers_together()
    {
        var clock = new StandingClock();
        var longest = TimeSpan.Zero;
        var throttle = new Throttle(1000, clock, (pause, _) =>
        {
            longest = pause > longest ? pause : longest;
            return Task.CompletedTask;
        });
        await Parallel.ForAsync(0, 40, async (_, stop) => await throttle.TakeAsync(250, stop));
        Assert.Equal(10, longest.TotalSeconds, 6);

        clock.Now += TimeSpan.FromSeconds(60);
        longest = TimeSpan.Zero;
        await throttle.TakeAsync(500, default);
        Assert.Equal(0.5, longest.TotalSeconds, 6);
    }

    [Fact]
    public void The_command_line_is_read()
    {
        var line = CommandLine.Parse(["photos", "s3://b/x/y", "--max-delete=7", "--parallel", "3", "--bwlimit", "2M", "--part-size", "5M", "--dry-run", "--full"]);
        Assert.Equal((7, 3, true, true), (line.Run.MaxDelete, line.Run.Parallel, line.Run.DryRun, line.Run.Full));
        Assert.Equal((2L << 20, 5L << 20), (line.BytesPerSecond, line.PartBytes));
        Assert.Equal(("b", "x/y"), CommandLine.SplitBucket(line.Target));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("a", "b", "c")]
    [InlineData("s3://a", "s3://b")]
    [InlineData("a", "b", "--parallel", "0")]
    [InlineData("a", "b", "--part-size", "1M")]
    [InlineData("a", "b", "--max-delete")]
    [InlineData("a", "b", "--max-delete", "-1")]
    [InlineData("a", "b", "--dry-run=yes")]
    [InlineData("a", "b", "--delete")]
    public void Wrong_commands_are_refused(params string[] args) => Assert.Throws<UsageException>(() => CommandLine.Parse(args));

    [Fact]
    public void Secrets_on_the_command_line_are_refused_and_not_repeated()
    {
        foreach (var args in (string[][])[["a", "s3://b", "--secret-key=hush"], ["a", "s3://b", "--secret-key", "hush"], ["a", "s3://b", "hush"]])
        {
            Assert.DoesNotContain("hush", Assert.Throws<UsageException>(() => CommandLine.Parse(args)).Message);
        }

        Assert.DoesNotContain("hush", Assert.Throws<UsageException>(() => CommandLine.Locate("b", "https://me:hush@example.com", "r")).Message);
        Assert.DoesNotContain("hush", $"{new Credentials("id", "hush")}");
    }

    [Fact]
    public void Credentials_come_from_a_file_or_the_environment()
    {
        using var folder = new TestFolder();
        var file = folder.Write("keys", "[default]\n# mine\naws_access_key_id = id\nAWS_SECRET_ACCESS_KEY=a=b\n");
        Assert.Equal(("id", "a=b", null), Parts(Credentials.FromFile(file)));
        Assert.Throws<StoreException>(() => Credentials.FromFile(folder.Write("two", "aws_access_key_id=a\naws_access_key_id=b\n")));
        Assert.Throws<StoreException>(() => Credentials.FromFile(folder.Write("half", "aws_access_key_id=a\n")));

        var variables = new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = "id", ["AWS_SECRET_ACCESS_KEY"] = "s", ["AWS_SESSION_TOKEN"] = "t" };
        Assert.Equal(("id", "s", "t"), Parts(Credentials.FromEnvironment(variables.GetValueOrDefault)));

        static (string, string, string?) Parts(Credentials keys) => (keys.AccessKeyId, keys.SecretAccessKey, keys.SessionToken);
    }

    private static List<Item> Items(params string[] keys) => keys.Select(key => new Item(key, 1)).ToList();

    private static Dictionary<string, Item> Target(params string[] keys) => Items(keys).ToDictionary(item => item.Key);

    private sealed class StandingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
