namespace MirrorBox.Core.S3;

/// <summary>When to try again: only after errors that can go away by themselves, with growing random pauses.</summary>
public sealed record RetryPolicy
{
    private static readonly HashSet<string> TransientCodes =
    [
        "InternalError", "SlowDown", "ServiceUnavailable", "Busy", "Throttling", "ThrottlingException", "TooManyRequests",
        "RequestLimitExceeded", "RequestTimeout", "OperationAborted",

        // Our own check has seen that the right bytes were sent, so they were damaged on the way.
        "BadDigest", "XAmzContentSHA256Mismatch",
    ];

    public int Attempts { get; init; } = 6;

    public TimeSpan FirstPause { get; init; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan LongestPause { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>If the server asks for more patience than this, the request fails.</summary>
    public TimeSpan LongestRetryAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long nothing may arrive or leave before a request counts as lost.</summary>
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromSeconds(60);

    public Func<double> Random { get; init; } = System.Random.Shared.NextDouble;

    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    /// <summary>The pause before the next attempt, or null if there should be none.</summary>
    public TimeSpan? PauseAfter(int attempt, Exception error)
    {
        var retryAfter = (error as S3Exception)?.RetryAfter;
        if (attempt >= Attempts || !IsTransient(error) || retryAfter > LongestRetryAfter)
        {
            return null;
        }

        // Full jitter: anything between nothing and the limit, so that many clients do not come back at the same moment.
        var limit = Math.Min(LongestPause.TotalSeconds, FirstPause.TotalSeconds * Math.Pow(2, attempt - 1));
        return TimeSpan.FromSeconds(limit * Random()) + (retryAfter ?? TimeSpan.Zero);
    }

    public static bool IsTransient(Exception error) => error switch
    {
        S3Exception e => e.Code is not null && TransientCodes.Contains(e.Code) || e.Status is 408 or 429 or 500 or 502 or 503 or 504 or >= 520 and <= 530,
        HttpRequestException or IOException or TimeoutException => true,
        _ => false,
    };
}

/// <summary>An answer that says no. The message has the code but not the text of the server, which can repeat keys and signatures.</summary>
public sealed class S3Exception(string request, int status, string? code, TimeSpan? retryAfter = null, string? hint = null)
    : StoreException($"{request}: {code ?? "the server answered"} ({status}).{(hint is null ? "" : " " + hint)}")
{
    public int Status { get; } = status;

    public string? Code { get; } = code;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}
