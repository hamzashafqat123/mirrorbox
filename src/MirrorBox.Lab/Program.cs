using System.Globalization;
using MirrorBox.Core.Local;
using MirrorBox.Lab;

const string help = """
    serve [port]        An S3 test server in memory with an empty bucket "demo". Ctrl+C ends it.
    demo [picture.svg]  Shows the tool on made-up files, also when the server fails.
    bench               Measures the tool against the test server and between folders.
    """;

switch (args)
{
    case ["serve", .. var rest]:
        await using (var server = await S3TestServer.StartAsync(new S3TestOptions { Port = rest is [var port] ? int.Parse(port, CultureInfo.InvariantCulture) : 9000 }))
        {
            Console.WriteLine($"S3 test server at {server.Endpoint} with the bucket demo. In another window:");
            Console.WriteLine($"  $env:AWS_ENDPOINT_URL = '{server.Endpoint.ToString().TrimEnd('/')}'");
            Console.WriteLine($"  $env:AWS_ACCESS_KEY_ID = '{S3TestServer.AccessKeyId}'");
            Console.WriteLine($"  $env:AWS_SECRET_ACCESS_KEY = '{S3TestServer.SecretAccessKey}'");
            var end = new TaskCompletionSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                end.TrySetResult();
            };
            await end.Task;
        }

        return 0;

    case ["demo", .. var rest]:
        return await Demo.RunAsync(rest.FirstOrDefault());

    case ["bench"]:
        return await Benchmark.RunAsync();

    // For the tests: runs the tool in this process and stops for ever at the n-th time a step is reached.
    case ["hold", var step, var number, .. var rest]:
        var wanted = Enum.Parse<LocalStep>(step);
        var left = int.Parse(number, CultureInfo.InvariantCulture);
        return await MirrorBox.Cli.Program.RunAsync(rest, async (reached, key) =>
        {
            if (reached == wanted && Interlocked.Decrement(ref left) == 0)
            {
                Console.Error.WriteLine($"HELD {key}");
                await Task.Delay(Timeout.Infinite);
            }
        });

    default:
        Console.WriteLine(help);
        return 2;
}
