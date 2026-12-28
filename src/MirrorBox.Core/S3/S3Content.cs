using System.Globalization;

namespace MirrorBox.Core.S3;

/// <summary>
/// An object that is being downloaded. If the connection breaks, the rest is asked for, with the condition that the object is
/// still the same version.
/// </summary>
internal sealed class S3Content : IContent
{
    private readonly S3Client _client;
    private readonly string _key;
    private readonly string? _etag;
    private readonly StoredFacts _facts;
    private S3Answer? _answer;
    private Stream? _body;
    private long _position;
    private int _failures;

    private S3Content(S3Client client, string key, S3Answer answer, long length)
    {
        _client = client;
        _key = key;
        _answer = answer;
        _etag = answer.ETag;
        _facts = S3Metadata.Read(answer);
        Length = length;
    }

    public long Length { get; }

    public DateTime? ModifiedUtc => _facts.ModifiedUtc;

    public static async Task<IContent> OpenAsync(S3Client client, string key, Item listed, CancellationToken stop)
    {
        var answer = await client.SendAsync(new S3Request(HttpMethod.Get, key) { Stream = true }, stop);
        if (answer.Length is not { } length || answer.ETag == listed.ETag && length != listed.Size)
        {
            answer.Dispose();
            throw new StoreException($"The store says two different sizes for the same version: {listed.Size} in the listing, {answer.Length?.ToString(CultureInfo.InvariantCulture) ?? "none"} in the answer.");
        }

        return new S3Content(client, key, answer, length);
    }

    public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken stop)
    {
        if (offset != _position)
        {
            throw new InvalidOperationException("A download can only be read from front to back.");
        }

        while (_position < Length)
        {
            try
            {
                var count = await ReadOnceAsync(buffer, stop);
                _position += count;
                _failures = 0;
                return count;
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                Close();
                if (e is S3Exception { Status: 412 or 404 })
                {
                    throw new SourceChangedException("It changed at the source while it was read.");
                }

                await _client.PauseOrThrowAsync($"GET {_key}", ++_failures, e, stop);
            }
        }

        return 0;
    }

    public void Confirm(ContentHashes? read)
    {
        if (read is null)
        {
            return;
        }

        var (found, expected) = _facts.Sha256 is not null ? (read.Sha256, _facts.Sha256) : (read.Md5, _facts.Md5);
        if (expected is not null && found != expected)
        {
            throw new StoreException("The content does not have the checksum that the store keeps for it. It is damaged, or it was damaged on the way.");
        }
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    private async Task<int> ReadOnceAsync(Memory<byte> buffer, CancellationToken stop)
    {
        if (_answer is null)
        {
            // The attempts are counted here for the whole download, so the client must not count on its own as well.
            _answer = await _client.SendAsync(new S3Request(HttpMethod.Get, _key)
            {
                Stream = true,
                Headers = [("range", $"bytes={_position.ToString(CultureInfo.InvariantCulture)}-"), ("if-match", $"\"{_etag}\"")],
            }, stop);
            if (_answer.ETag != _etag)
            {
                throw new SourceChangedException("It changed at the source while it was read.");
            }

            if (_answer.Status != 206 || _answer.RangeStart != _position)
            {
                throw new StoreException("The connection broke, and the server does not send the rest of an object.");
            }
        }

        try
        {
            _answer.Idle.Touch();
            _body ??= await _answer.OpenBodyAsync();
            var count = await _body.ReadAsync(buffer, _answer.Idle.Token);
            _answer.Idle.Suspend();
            return count > 0 ? count : throw new IOException("The connection was closed too early.");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException("Nothing arrived for a long time.");
        }
    }

    private void Close()
    {
        _body?.Dispose();
        _body = null;
        _answer?.Dispose();
        _answer = null;
    }
}

/// <summary>What MirrorBox writes next to every object.</summary>
internal static class S3Metadata
{
    private const string Sha256 = "x-amz-meta-mirrorbox-sha256";

    /// <summary>Seconds since 1970 as a decimal number, which rclone documents for its own objects too.</summary>
    private const string Modified = "x-amz-meta-mtime";

    public static IReadOnlyList<(string Name, string Value)> For(string sha256, DateTime? modified) => modified is { } time
        ? [(Sha256, sha256), (Modified, ((decimal)(time - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond).ToString("0.0000000", CultureInfo.InvariantCulture))]
        : [(Sha256, sha256)];

    public static StoredFacts Read(S3Answer answer)
    {
        DateTime? modified = null;
        if (decimal.TryParse(answer.Header(Modified), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
            && seconds < 100_000_000_000)
        {
            modified = DateTime.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond));
        }

        var md5 = ETags.MayBeMd5(answer.ETag) && !answer.HasOpaqueETag ? answer.ETag : null;
        return new StoredFacts(answer.Header(Sha256), md5, modified);
    }
}
