using System.Diagnostics;
using System.Text;

namespace MirrorBox.Lab;

public sealed record ProcessResult(int ExitCode, string Output, string Error);

/// <summary>Starts the real command line tool as a process of its own.</summary>
public static class MirrorProcess
{
    public static Process Start(S3TestServer? server, string workFolder, IEnumerable<string> args, string program = "mirrorbox.dll")
    {
        var start = new ProcessStartInfo(Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path) == "dotnet" ? path : "dotnet")
        {
            WorkingDirectory = workFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, program));
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        // Nothing from the real environment of the user may leak into a test.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(name);
        }

        if (server is not null)
        {
            start.Environment["AWS_ACCESS_KEY_ID"] = S3TestServer.AccessKeyId;
            start.Environment["AWS_SECRET_ACCESS_KEY"] = S3TestServer.SecretAccessKey;
            start.Environment["AWS_ENDPOINT_URL"] = server.Endpoint.ToString();
        }

        return Process.Start(start)!;
    }

    public static async Task<ProcessResult> RunAsync(S3TestServer? server, string workFolder, params string[] args)
    {
        using var process = Start(server, workFolder, args);
        return await FinishAsync(process);
    }

    public static async Task<ProcessResult> FinishAsync(Process process)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await output, await error);
    }
}
