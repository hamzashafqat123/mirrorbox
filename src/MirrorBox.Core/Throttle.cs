namespace MirrorBox.Core;

/// <summary>
/// A limit on bytes per second, shared by all transfers of a run. Every chunk reserves its time on one common line,
/// so parallel transfers together stay below the limit.
/// </summary>
public sealed class Throttle(long? bytesPerSecond, TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? wait = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;
    private readonly object _line = new();
    private DateTimeOffset _free = DateTimeOffset.MinValue;

    public static Throttle None { get; } = new(null);

    public Task TakeAsync(int bytes, CancellationToken stop)
    {
        if (bytesPerSecond is not { } rate)
        {
            return Task.CompletedTask;
        }

        TimeSpan pause;
        lock (_line)
        {
            var now = _clock.GetUtcNow();
            var start = _free > now ? _free : now;
            _free = start + TimeSpan.FromSeconds((double)bytes / rate);
            pause = _free - now;
        }

        return _wait(pause, stop);
    }
}
