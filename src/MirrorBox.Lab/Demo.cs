using System.Text;

namespace MirrorBox.Lab;

/// <summary>Four runs of the real tool on a made-up folder. The text and the picture are what the tool printed.</summary>
internal static class Demo
{
    public static async Task<int> RunAsync(string? picture)
    {
        Environment.SetEnvironmentVariable("FORCE_COLOR", "1");
        var folder = Path.Combine(Path.GetTempPath(), $"mirrorbox-demo-{Guid.NewGuid():N}");
        var screen = new StringBuilder();
        await using var server = await S3TestServer.StartAsync();
        try
        {
            var random = new Random(29);
            void Write(string name, int size)
            {
                var path = Path.Combine(folder, "site", name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var bytes = new byte[size];
                random.NextBytes(bytes);
                File.WriteAllBytes(path, bytes);
            }

            Write("index.html", 4_210);
            Write("assets/app.css", 18_344);
            Write("assets/logo.svg", 2_048);
            Write("media/tour.mp4", 19_500_000);
            Write("media/größe & maß 100%.jpg", 240_116);
            Write("notes/draft.txt", 912);
            await Run("# A first copy. The large file goes in parts.", "site", "s3://demo/site");

            Write("index.html", 4_377);
            Write("news/2026.html", 9_120);
            File.Delete(Path.Combine(folder, "site", "notes", "draft.txt"));
            server.OnRequest = request => Task.FromResult(request is { Operation: "Put", Key: "site/index.html" } ? Fault.Forbidden : Fault.None);
            await Run("# One file changed, one is new, one is gone. The server refuses one upload.", "site", "s3://demo/site");

            server.OnRequest = null;
            await Run("# The cause is fixed.", "site", "s3://demo/site");

            Directory.Delete(Path.Combine(folder, "site"), recursive: true);
            Directory.CreateDirectory(Path.Combine(folder, "site"));
            await Run("# The source folder is empty, perhaps because a disk is not mounted.", "site", "s3://demo/site");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        if (picture is not null)
        {
            await File.WriteAllTextAsync(picture, TerminalPicture.Draw(screen.ToString()));
        }

        return 0;

        async Task Run(string comment, params string[] args)
        {
            var result = await MirrorProcess.RunAsync(server, folder, args);
            var text = $"\u001b[2m{comment}\u001b[0m\n\u001b[1m$ mirrorbox {string.Join(' ', args)}\u001b[0m\n{result.Output.ReplaceLineEndings("\n").TrimEnd()}\n{result.Error}\u001b[2m  exit code {result.ExitCode}\u001b[0m\n\n";
            Console.Write(text);
            screen.Append(text);
        }
    }
}
