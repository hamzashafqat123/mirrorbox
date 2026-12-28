using System.Diagnostics;
using System.Globalization;

namespace MirrorBox.Lab;

/// <summary>Times the real program as a process of its own, from start to exit. The server is in this process, on the same machine.</summary>
internal static class Benchmark
{
    private const int SmallFiles = 500;
    private const int SmallBytes = 4096;
    private const int LargeBytes = 64 * 1024 * 1024;
    private const int Rounds = 3;

    public static async Task<int> RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mirrorbox-bench-{Guid.NewGuid():N}");
        try
        {
            Fill(Path.Combine(folder, "small"), SmallFiles, SmallBytes);
            Fill(Path.Combine(folder, "large"), 1, LargeBytes);
            Console.WriteLine($"{SmallFiles} files of {SmallBytes / 1024} KB, and one file of {LargeBytes >> 20} MB. Median of {Rounds} runs, with the slowest in brackets.");
            Console.WriteLine();
            Report("Start of the program and nothing else (--help)", await MeasureAsync(null, folder, () => { }, "--help"));
            foreach (var delay in (int[])[0, 20])
            {
                await using var server = await S3TestServer.StartAsync(new S3TestOptions { Delay = TimeSpan.FromMilliseconds(delay) });
                void Clear() => server.Snapshot().Keys.ToList().ForEach(server.Remove);
                Console.WriteLine();
                Console.WriteLine(delay == 0 ? "Server without delay" : $"Server that waits {delay} ms before every answer");
                foreach (var parallel in (string[])["1", "8", "32"])
                {
                    Report($"  small files, new, --parallel {parallel}", await MeasureAsync(server, folder, Clear, "small", "s3://demo", "--parallel", parallel));
                }

                Report("  small files, no changes", await MeasureAsync(server, folder, () => { }, "small", "s3://demo"));
                Report("  small files, back to a new folder", await MeasureAsync(server, folder, () => Remove(folder, "back"), "s3://demo", "back"));
                foreach (var parallel in (string[])["1", "8"])
                {
                    Report($"  large file, new, --parallel {parallel}", await MeasureAsync(server, folder, Clear, "large", "s3://demo", "--parallel", parallel));
                }

                Report("  large file, no changes", await MeasureAsync(server, folder, () => { }, "large", "s3://demo"));
                Report("  large file, back to a new folder", await MeasureAsync(server, folder, () => Remove(folder, "back"), "s3://demo", "back"));
            }

            Console.WriteLine();
            Console.WriteLine("From folder to folder");
            foreach (var parallel in (string[])["1", "8"])
            {
                Report($"  small files, new, --parallel {parallel}", await MeasureAsync(null, folder, () => Remove(folder, "copy"), "small", "copy", "--parallel", parallel));
            }

            Report("  small files, no changes", await MeasureAsync(null, folder, () => { }, "small", "copy"));
            Report("  large file, new", await MeasureAsync(null, folder, () => Remove(folder, "copy"), "large", "copy"));
            return 0;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<List<double>> MeasureAsync(S3TestServer? server, string folder, Action prepare, params string[] args)
    {
        List<double> times = [];
        for (var round = 0; round < Rounds; round++)
        {
            prepare();
            var watch = Stopwatch.StartNew();
            var result = await MirrorProcess.RunAsync(server, folder, args);
            times.Add(watch.Elapsed.TotalSeconds);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(result.Output + result.Error);
            }
        }

        times.Sort();
        return times;
    }

    private static void Report(string what, List<double> times) =>
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{what,-50} {times[times.Count / 2],7:0.00} s  ({times[^1]:0.00} s)"));

    private static void Fill(string folder, int files, int bytes)
    {
        var random = new Random(1);
        var content = new byte[bytes];
        for (var i = 0; i < files; i++)
        {
            var path = Path.Combine(folder, $"{i % 10}", $"{i}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            random.NextBytes(content);
            File.WriteAllBytes(path, content);
        }
    }

    private static void Remove(string folder, string name)
    {
        if (Directory.Exists(Path.Combine(folder, name)))
        {
            Directory.Delete(Path.Combine(folder, name), recursive: true);
        }
    }
}
