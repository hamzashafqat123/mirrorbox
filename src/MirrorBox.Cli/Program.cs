using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MirrorBox.Core;
using MirrorBox.Core.Local;
using MirrorBox.Core.S3;

namespace MirrorBox.Cli;

public static class Program
{
    private const int WrongUsage = 2;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return await RunAsync(args);
    }

    /// <param name="onStep">For tests that stop the process at an exact moment.</param>
    public static async Task<int> RunAsync(string[] args, Func<LocalStep, string, Task>? onStep = null)
    {
        if (args.Length == 0 || args.Any(arg => arg is "--help" or "-h"))
        {
            Console.Out.WriteLine(CommandLine.Help);
            return args.Length == 0 ? WrongUsage : 0;
        }

        using var stop = new CancellationTokenSource();
        void OnSignal(PosixSignalContext context)
        {
            // The first Ctrl+C ends the run in good order, the second one at once.
            context.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        }

        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        try
        {
            return await RunAsync(CommandLine.Parse(args), onStep, stop.Token);
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine($"{e.Message} See mirrorbox --help.");
            return WrongUsage;
        }
        catch (StoreException e)
        {
            Console.Error.WriteLine(e.Message);
            return WrongUsage;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message);
            return ExitCode(Outcome.Failed);
        }
    }

    public static int ExitCode(Outcome outcome) => outcome switch
    {
        Outcome.Done or Outcome.Planned => 0,
        Outcome.Refused => 3,
        Outcome.Interrupted => 130,
        _ => 1,
    };

    private static async Task<int> RunAsync(CommandLine line, Func<LocalStep, string, Task>? onStep, CancellationToken stop)
    {
        var noColour = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        var colours = !noColour && (!Console.IsOutputRedirected || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FORCE_COLOR")));
        var display = new Display(Console.Out, Console.Error, line, colours, animate: !Console.IsErrorRedirected && !line.Json);
        var progress = new RunProgress { Log = display.Log };
        var throttle = new Throttle(line.BytesPerSecond);
        var watch = Stopwatch.StartNew();
        using var client = CreateClient(line, throttle, progress);
        IStore Open(string place) => CommandLine.IsBucket(place)
            ? new S3Store(client!, CommandLine.SplitBucket(place).Prefix, new S3StoreOptions { PartBytes = line.PartBytes, Parallel = line.Run.Parallel })
            : new LocalStore(place, throttle, progress, onStep);

        var source = Open(line.Source);
        var target = Open(line.Target);
        display.Header(source, target);
        MirrorResult result;
        if (client is null && RealPath.Overlap(line.Source, line.Target))
        {
            result = new MirrorResult(Outcome.Refused, null, [], [], [], [], 0, "The two folders are the same, or one is inside the other.");
        }
        else
        {
            using var animation = new CancellationTokenSource();
            var animating = display.AnimateAsync(progress, animation.Token);
            result = await new MirrorRun(source, target, line.Run, progress, display.ShowPlan).RunAsync(stop);
            await animation.CancelAsync();
            await animating;
        }

        display.ShowResult(result, progress, watch.Elapsed);
        return ExitCode(result.Outcome);
    }

    private static S3Client? CreateClient(CommandLine line, Throttle throttle, RunProgress progress)
    {
        var place = new[] { line.Source, line.Target }.FirstOrDefault(CommandLine.IsBucket);
        if (place is null)
        {
            return null;
        }

        static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        var region = line.Region ?? Variable("AWS_REGION") ?? "us-east-1";
        var location = CommandLine.Locate(CommandLine.SplitBucket(place).Bucket, line.Endpoint ?? Variable("AWS_ENDPOINT_URL"), region);
        var credentials = line.CredentialsFile is { } file ? Credentials.FromFile(file) : Credentials.FromEnvironment(Variable);
        var retries = new RetryPolicy { Attempts = line.Attempts, IdleLimit = line.IdleLimit };
        return new S3Client(location, credentials, retries, line.Run.Parallel, throttle, progress);
    }
}
