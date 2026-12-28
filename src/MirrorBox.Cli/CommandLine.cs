using System.Globalization;
using MirrorBox.Core;
using MirrorBox.Core.S3;

namespace MirrorBox.Cli;

public sealed class UsageException(string message) : Exception(message);

public sealed record CommandLine
{
    public const string Help = """
        MirrorBox makes a folder or bucket an exact copy of another one, in one direction.

          mirrorbox <source> <target> [options]

        A place is a folder, or s3://bucket/prefix. One of the two must be a folder.

          --dry-run              Show the plan and change nothing.
          --full                 Compare by reading both sides completely. Finds damage that
                                 checksums and times in the store do not show.
          --max-delete N         Refuse a plan that deletes more than N items (default 100).
          --allow-empty-source   Go on if the source is empty or missing.
                                 This deletes everything at the target.
          --parallel N           Requests or files at the same time (default 8).
          --bwlimit RATE         Bytes per second for all transfers together, such as 500K or 5M.
          --part-size SIZE       Send larger files in parts of this size (default 16M, at least 5M).
          --retries N            Attempts per request (default 6).
          --timeout SECONDS      Give up a request when nothing moves for so long (default 60).
          --endpoint URL         Address of the S3 server. Or set AWS_ENDPOINT_URL.
          --region NAME          Or set AWS_REGION. Default us-east-1.
          --credentials-file F   Lines with aws_access_key_id and aws_secret_access_key.
                                 Otherwise the variables AWS_ACCESS_KEY_ID and
                                 AWS_SECRET_ACCESS_KEY are used.
          --json                 Print one JSON document at the end instead of text.
          --verbose              Show every item and every repeated request.

        Exit codes: 0 the target is an exact mirror (or the plan is shown), 1 something failed,
        2 the command is wrong, 3 a safety rule refused the run, 130 interrupted.
        """;

    public required string Source { get; init; }

    public required string Target { get; init; }

    public string? Endpoint { get; private set; }

    public string? Region { get; private set; }

    public string? CredentialsFile { get; private set; }

    public MirrorOptions Run { get; private set; } = new();

    public long PartBytes { get; private set; } = 16 * 1024 * 1024;

    public long? BytesPerSecond { get; private set; }

    public int Attempts { get; private set; } = 6;

    public TimeSpan IdleLimit { get; private set; } = TimeSpan.FromSeconds(60);

    public bool Json { get; private set; }

    public bool Verbose { get; private set; }

    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var places = new List<string>();
        var options = new List<(string Name, string? Value)>();
        var takesValue = new HashSet<string>
        {
            "--max-delete", "--parallel", "--bwlimit", "--part-size", "--retries", "--timeout", "--endpoint", "--region", "--credentials-file",
        };
        var takesNone = new HashSet<string> { "--dry-run", "--full", "--allow-empty-source", "--json", "--verbose" };
        for (var i = 0; i < args.Count; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                places.Add(args[i]);
                continue;
            }

            var (name, value) = args[i].Split('=', 2) is [var left, var right] ? (left, right) : (args[i], null);
            if (value is null && takesValue.Contains(name))
            {
                value = ++i < args.Count ? args[i] : throw new UsageException($"{name} needs a value.");
            }
            else if (!takesValue.Contains(name) && (value is not null || !takesNone.Contains(name)))
            {
                // The value is not repeated in the message. It could be a secret.
                throw new UsageException(Unknown(name));
            }

            options.Add((name, value));
        }

        if (places is not [var source, var target])
        {
            throw new UsageException("Give exactly one source and one target.");
        }

        var line = new CommandLine { Source = source, Target = target };
        foreach (var (name, value) in options)
        {
            line.Set(name, value!);
        }

        return IsBucket(source) && IsBucket(target) ? throw new UsageException("One of the two places must be a folder.") : line;
    }

    public static bool IsBucket(string place) => place.StartsWith("s3:", StringComparison.OrdinalIgnoreCase);

    public static (string Bucket, string Prefix) SplitBucket(string place)
    {
        var parts = place.StartsWith("s3://", StringComparison.OrdinalIgnoreCase) ? place[5..].Split('/', 2) : [""];
        return parts[0].Length > 0 && parts[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
            ? (parts[0], parts.ElementAtOrDefault(1) ?? "")
            : throw new UsageException("A bucket is written as s3://bucket or s3://bucket/prefix.");
    }

    public static S3Location Locate(string bucket, string? endpoint, string region)
    {
        if (!Uri.TryCreate(endpoint ?? $"https://s3.{region}.amazonaws.com", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new UsageException("The endpoint must be a URL such as https://s3.example.com.");
        }

        return uri.UserInfo.Length > 0 || uri.Query.Length > 0
            ? throw new UsageException("The endpoint must not have a user name, password or query in it.")
            : new S3Location(uri, region, bucket);
    }

    private void Set(string name, string value)
    {
        switch (name)
        {
            case "--dry-run": Run = Run with { DryRun = true }; break;
            case "--full": Run = Run with { Full = true }; break;
            case "--allow-empty-source": Run = Run with { AllowEmptySource = true }; break;
            case "--max-delete": Run = Run with { MaxDelete = (int)Number(name, value, 0, int.MaxValue) }; break;
            case "--parallel": Run = Run with { Parallel = (int)Number(name, value, 1, 256) }; break;
            case "--bwlimit": BytesPerSecond = Size(name, value, 1024); break;
            case "--part-size": PartBytes = Size(name, value, 5 * 1024 * 1024); break;
            case "--retries": Attempts = (int)Number(name, value, 1, 100); break;
            case "--timeout": IdleLimit = TimeSpan.FromSeconds(Number(name, value, 1, 86_400)); break;
            case "--endpoint": Endpoint = value; break;
            case "--region": Region = value; break;
            case "--credentials-file": CredentialsFile = value; break;
            case "--json": Json = true; break;
            case "--verbose": Verbose = true; break;
            default: throw new UsageException(Unknown(name));
        }
    }

    private static string Unknown(string name) => name.Contains("key", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        ? "Keys are never read from the command line, where other users of the machine can see them. Use the environment or --credentials-file."
        : $"There is no option {name}, or it takes no value.";

    private static long Number(string name, string value, long least, long most) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= least && number <= most
            ? number
            : throw new UsageException($"{name} needs a number from {least} to {most}.");

    private static long Size(string name, string value, long least)
    {
        var factor = value.LastOrDefault() switch
        {
            'K' or 'k' => 1024L,
            'M' or 'm' => 1024L * 1024,
            'G' or 'g' => 1024L * 1024 * 1024,
            _ => 1,
        };
        return Number(name, factor == 1 ? value : value[..^1], 0, 1024 * 1024) * factor is var size && size >= least && factor > 1
            ? size
            : throw new UsageException($"{name} needs a size such as 5M, and at least {least / 1024}K.");
    }
}
