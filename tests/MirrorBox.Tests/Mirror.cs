using MirrorBox.Core;
using MirrorBox.Core.Local;
using MirrorBox.Core.S3;
using MirrorBox.Lab;

namespace MirrorBox.Tests;

/// <summary>Runs the real stores in this process, with small parts and without real pauses between attempts.</summary>
internal static class Mirror
{
    public const int PartBytes = 1000;

    public static readonly RetryPolicy Impatient = new() { Attempts = 4, Wait = (_, _) => Task.CompletedTask };

    public static Credentials TestKeys { get; } = new(S3TestServer.AccessKeyId, S3TestServer.SecretAccessKey);

    public static S3Client Client(S3TestServer server, RetryPolicy? retries = null, int parallel = 4, RunProgress? progress = null) => new(
        new S3Location(server.Endpoint, S3TestServer.Region, "demo"), TestKeys, retries ?? Impatient, parallel, Throttle.None, progress ?? new RunProgress());

    public static S3Store Bucket(S3Client client, int parallel = 4, string prefix = "box") => new(client, prefix, new S3StoreOptions { PartBytes = PartBytes, Parallel = parallel, CleanUpLimit = TimeSpan.FromMinutes(2) });

    public static LocalStore Folder(string path, Func<LocalStep, string, Task>? onStep = null) => new(path, Throttle.None, new RunProgress(), onStep);

    public static async Task<MirrorResult> UpAsync(string folder, S3TestServer server, MirrorOptions? options = null, RetryPolicy? retries = null, CancellationToken stop = default)
    {
        options ??= new MirrorOptions { Parallel = 4 };
        using var client = Client(server, retries, options.Parallel);
        return await RunAsync(Folder(folder), Bucket(client, options.Parallel), options, stop);
    }

    public static async Task<MirrorResult> DownAsync(
        S3TestServer server, string folder, MirrorOptions? options = null, RetryPolicy? retries = null, Func<LocalStep, string, Task>? onStep = null, CancellationToken stop = default)
    {
        options ??= new MirrorOptions { Parallel = 4 };
        using var client = Client(server, retries, options.Parallel);
        return await RunAsync(Bucket(client, options.Parallel), Folder(folder, onStep), options, stop);
    }

    public static Task<MirrorResult> AcrossAsync(string from, string to, MirrorOptions? options = null) => RunAsync(Folder(from), Folder(to), options ?? new MirrorOptions { Parallel = 4 });

    public static Task<MirrorResult> RunAsync(IStore source, IStore target, MirrorOptions? options = null, CancellationToken stop = default) =>
        new MirrorRun(source, target, options ?? new MirrorOptions(), new RunProgress()).RunAsync(stop);

    public static void AssertDone(MirrorResult result) =>
        Assert.True(result.Outcome == Outcome.Done, $"{result.Outcome} {result.Refusal} {string.Join("; ", result.Failures)}");
}
