using System.Buffers;
using System.Security.Cryptography;

namespace MirrorBox.Core;

/// <param name="Sha256">In lower-case hex, like all hashes here.</param>
public sealed record ContentHashes(long Length, string Sha256, string Md5);

/// <summary>Numbers that a display may read at any time.</summary>
public sealed class RunProgress
{
    private long _bytes;
    private int _done;
    private int _retries;

    public volatile string Phase = "";

    public volatile int Total;

    public long Bytes => Interlocked.Read(ref _bytes);

    public int Done => Volatile.Read(ref _done);

    public int Retries => Volatile.Read(ref _retries);

    public Action<string> Log { get; init; } = _ => { };

    public void AddBytes(long count) => Interlocked.Add(ref _bytes, count);

    public void Retry(string message)
    {
        Interlocked.Increment(ref _retries);
        Log(message);
    }

    public void ItemDone() => Interlocked.Increment(ref _done);

    public void Begin(string phase, int total)
    {
        Total = total;
        Volatile.Write(ref _done, 0);
        Phase = phase;
    }
}

public static class Transfer
{
    public const int ChunkBytes = 128 * 1024;

    /// <summary>Reads the content once, from front to back, and hashes it on the way.</summary>
    /// <param name="use">Gets every chunk, for example to write it somewhere.</param>
    public static async Task<ContentHashes> ReadAsync(IContent content, Func<ReadOnlyMemory<byte>, ValueTask>? use, CancellationToken stop)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            long position = 0;
            while (position < content.Length)
            {
                var wanted = (int)Math.Min(ChunkBytes, content.Length - position);
                var count = await content.ReadAsync(position, buffer.AsMemory(0, wanted), stop);
                if (count == 0)
                {
                    throw new SourceChangedException($"It became shorter while it was read ({position} of {content.Length} bytes).");
                }

                sha256.AppendData(buffer, 0, count);
                md5.AppendData(buffer, 0, count);
                if (use is not null)
                {
                    await use(buffer.AsMemory(0, count));
                }

                position += count;
            }

            return new ContentHashes(position, Hex(sha256), Hex(md5));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string Hex(IncrementalHash hash) => Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
}
