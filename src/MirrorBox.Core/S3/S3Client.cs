using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MirrorBox.Core.S3;

public sealed record S3Location(Uri Endpoint, string Region, string Bucket);

/// <summary>A part of some content that is sent as a request body. The hash is known before, because it is part of the signature.</summary>
/// <param name="Last">The request makes the object visible, so the content is confirmed before its last byte is sent.</param>
public sealed record S3Body(IContent Content, long Offset, long Length, string Sha256, bool Last);

public sealed record S3Request(HttpMethod Method, string? Key)
{
    public IReadOnlyList<(string Name, string Value)> Query { get; init; } = [];

    public IReadOnlyList<(string Name, string Value)> Headers { get; init; } = [];

    public S3Body? Content { get; init; }

    public string? Xml { get; init; }

    /// <summary>Leave the body of the answer to the caller, who must dispose the answer.</summary>
    public bool Stream { get; init; }

    public override string ToString() => $"{Method} {Key ?? "bucket"}{(Query.Count == 0 ? "" : $" ({Query[0].Name})")}";
}

/// <summary>Sends signed requests, a limited number at a time, and repeats those that are worth it.</summary>
public sealed class S3Client : IDisposable
{
    private const int LongestXml = 32 * 1024 * 1024;

    private readonly S3Location _location;
    private readonly Credentials _credentials;
    private readonly Throttle _throttle;
    private readonly RunProgress _progress;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _places;
    private readonly HttpClient _http;
    private readonly string _host;

    public S3Client(S3Location location, Credentials credentials, RetryPolicy retries, int parallel, Throttle throttle, RunProgress progress, TimeProvider? clock = null)
    {
        _location = location;
        _credentials = credentials;
        Retries = retries;
        _throttle = throttle;
        _progress = progress;
        _clock = clock ?? TimeProvider.System;
        _places = new SemaphoreSlim(parallel);
        _host = location.Endpoint.IsDefaultPort ? location.Endpoint.IdnHost : $"{location.Endpoint.Host}:{location.Endpoint.Port}";

        // No redirects: a signature is valid for one host only. No decompression: the bytes must arrive as they are stored.
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public RetryPolicy Retries { get; }

    public string Bucket => _location.Bucket;

    public Throttle Throttle => _throttle;

    public RunProgress Progress => _progress;

    public async Task<S3Answer> SendAsync(S3Request request, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryAsync(request, attempt, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                await PauseOrThrowAsync(request.ToString(), attempt, e, stop);
            }
        }
    }

    /// <summary>Waits before the next attempt, or throws if there should be none.</summary>
    public async Task PauseOrThrowAsync(string request, int attempt, Exception error, CancellationToken stop)
    {
        if (Retries.PauseAfter(attempt, error) is not { } pause)
        {
            if (error is StoreException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            }

            throw new StoreException($"{request}: {error.Message} (attempt {attempt})", error);
        }

        _progress.Retry($"{request}: {(error as S3Exception)?.Code ?? error.Message} Attempt {attempt + 1} of {Retries.Attempts} follows in {pause.TotalSeconds:0.0} s.");
        await Retries.Wait(pause, stop);
    }

    public void Dispose()
    {
        _http.Dispose();
        _places.Dispose();
    }

    private async Task<S3Answer> TryAsync(S3Request request, int attempt, CancellationToken stop)
    {
        await _places.WaitAsync(stop);
        var idle = new IdleLimit(Retries.IdleLimit, stop);
        S3BodyContent? body = null;
        HttpResponseMessage? response = null;
        var handedOver = false;
        try
        {
            using var message = Build(request, idle, out body);
            response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            idle.Touch();
            var isStream = request.Stream && response.IsSuccessStatusCode;
            var xml = isStream || request.Method == HttpMethod.Head ? null : await ReadXmlAsync(response, idle);
            ThrowIfError(request, response, xml);
            var answer = new S3Answer(response, xml, attempt, idle, isStream ? _places : null);
            handedOver = isStream;
            idle.Suspend();
            return answer;
        }
        catch (Exception) when (body?.Failure is { } failure)
        {
            // HttpClient would present a problem with our own file as one of the network, and it would be tried again in vain.
            throw failure;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException($"Nothing happened for {Retries.IdleLimit.TotalSeconds:0} s.");
        }
        finally
        {
            if (!handedOver)
            {
                response?.Dispose();
                idle.Dispose();
                _places.Release();
            }
        }
    }

    private HttpRequestMessage Build(S3Request request, IdleLimit idle, out S3BodyContent? body)
    {
        var path = $"{_location.Endpoint.AbsolutePath.TrimEnd('/')}/{SignatureV4.EncodePath(_location.Bucket)}"
            + (request.Key is null ? "" : "/" + SignatureV4.EncodePath(request.Key));
        var query = SignatureV4.Query(request.Query);
        var url = $"{_location.Endpoint.Scheme}://{_host}{path}{(query.Length == 0 ? "" : "?" + query)}";

        // Otherwise .NET would turn "a/../b" into "b", and a deletion would hit another object.
        var message = new HttpRequestMessage(request.Method, new Uri(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }))
        {
            Version = HttpVersion.Version11,
        };

        body = null;
        var payloadHash = SignatureV4.EmptyPayloadHash;
        if (request.Content is { } content)
        {
            payloadHash = content.Sha256;
            message.Content = body = new S3BodyContent(content, _throttle, _progress, idle);
        }
        else if (request.Xml is { } xml)
        {
            var bytes = Encoding.UTF8.GetBytes(xml);
            payloadHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            message.Content = new ByteArrayContent(bytes);
        }

        var now = _clock.GetUtcNow();
        List<(string Name, string Value)> headers = [("x-amz-content-sha256", payloadHash), ("x-amz-date", SignatureV4.Timestamp(now)), .. request.Headers];
        if (_credentials.SessionToken is { } token)
        {
            headers.Add(("x-amz-security-token", token));
        }

        foreach (var (name, value) in headers)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }

        message.Headers.Host = _host;
        message.Headers.TryAddWithoutValidation("Authorization", SignatureV4.Authorization(
            request.Method.Method, path, request.Query, headers.Append(("host", _host)), payloadHash, _credentials, _location.Region, now));
        return message;
    }

    private static async Task<XElement?> ReadXmlAsync(HttpResponseMessage response, IdleLimit idle)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
        using var text = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (await stream.ReadAsync(buffer, idle.Token) is var count and > 0)
        {
            idle.Touch();
            text.Write(buffer, 0, count);
            if (text.Length > LongestXml)
            {
                throw new StoreException("The answer is far too long.");
            }
        }

        // While a multipart upload is completed, the server may send spaces to keep the connection alive.
        var trimmed = Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        try
        {
            using var reader = XmlReader.Create(new StringReader(trimmed), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return XElement.Load(reader);
        }
        catch (XmlException) when (!response.IsSuccessStatusCode)
        {
            return null;
        }
        catch (XmlException e)
        {
            throw new IOException("The answer is not complete XML.", e);
        }
    }

    private void ThrowIfError(S3Request request, HttpResponseMessage response, XElement? xml)
    {
        // Completing a multipart upload can fail after the status 200 has been sent. Then only the body tells.
        var isError = xml?.Name.LocalName == "Error";
        if (response.IsSuccessStatusCode && !isError)
        {
            return;
        }

        var status = (int)response.StatusCode;
        var code = isError ? xml!.Text("Code") : null;
        var region = response.Headers.TryGetValues("x-amz-bucket-region", out var regions) ? regions.First() : null;
        var hint = code switch
        {
            "RequestTimeTooSkewed" => "The clock of this computer is wrong.",
            "SignatureDoesNotMatch" => "The secret key or the region is wrong.",
            "InvalidAccessKeyId" => "The server does not know the access key.",
            _ when region is not null && region != _location.Region => $"The bucket is in the region {region}.",
            _ when status is >= 300 and < 400 => "The endpoint sends elsewhere. Check --endpoint and --region.",
            _ => null,
        };
        throw new S3Exception(request.ToString(), status, code, RetryAfter(response), hint);
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } when date > _clock.GetUtcNow() => date - _clock.GetUtcNow(),
        _ => null,
    };
}

/// <summary>Cancels when nothing has happened for a while. A large file on a slow line may take as long as it needs.</summary>
public sealed class IdleLimit : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _limit;

    public IdleLimit(TimeSpan limit, CancellationToken stop)
    {
        _limit = limit;
        _source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _source.CancelAfter(limit);
    }

    public CancellationToken Token => _source.Token;

    public void Touch() => _source.CancelAfter(_limit);

    /// <summary>For pauses that we make ourselves.</summary>
    public void Suspend() => _source.CancelAfter(Timeout.InfiniteTimeSpan);

    public void Dispose() => _source.Dispose();
}

public sealed class S3Answer(HttpResponseMessage response, XElement? xml, int attempts, IdleLimit idle, SemaphoreSlim? place) : IDisposable
{
    private SemaphoreSlim? _place = place;

    public XElement Xml => xml ?? throw new StoreException("The answer has no body.");

    /// <summary>If it was more than one, an earlier attempt may have worked although its answer was lost.</summary>
    public int Attempts => attempts;

    public int Status => (int)response.StatusCode;

    public long? Length => response.Content.Headers.ContentLength;

    public long? RangeStart => response.Content.Headers.ContentRange?.From;

    public string? ETag => Header("ETag")?.Trim('"');

    /// <summary>With these kinds of encryption the ETag is not the MD5 of the content.</summary>
    public bool HasOpaqueETag => Header("x-amz-server-side-encryption")?.StartsWith("aws:", StringComparison.Ordinal) == true
        || Header("x-amz-server-side-encryption-customer-algorithm") is not null;

    public IdleLimit Idle => idle;

    public string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.First() : null;

    public Task<Stream> OpenBodyAsync() => response.Content.ReadAsStreamAsync(idle.Token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _place, null) is { } place)
        {
            response.Dispose();
            idle.Dispose();
            place.Release();
        }
    }
}

/// <summary>Sends a part of a file and checks on the way that it still is what was hashed for the signature.</summary>
internal sealed class S3BodyContent(S3Body body, Throttle throttle, RunProgress progress, IdleLimit idle) : HttpContent
{
    /// <summary>Set if the reason for a broken request was not the network but the content.</summary>
    public Exception? Failure { get; private set; }

    protected override bool TryComputeLength(out long length)
    {
        length = body.Length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken stop)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(Transfer.ChunkBytes);
        try
        {
            for (long sent = 0; sent < body.Length;)
            {
                var count = await ReadAsync(buffer, sent, hash, stop);
                idle.Suspend();
                await throttle.TakeAsync(count, stop);
                idle.Touch();
                await stream.WriteAsync(buffer.AsMemory(0, count), stop);
                idle.Touch();
                sent += count;
                progress.AddBytes(count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The last piece is only given out if everything was right, so the server never has a complete wrong request.</summary>
    private async Task<int> ReadAsync(byte[] buffer, long sent, IncrementalHash hash, CancellationToken stop)
    {
        try
        {
            var wanted = (int)Math.Min(Transfer.ChunkBytes, body.Length - sent);
            var count = await body.Content.ReadAsync(body.Offset + sent, buffer.AsMemory(0, wanted), stop);
            hash.AppendData(buffer, 0, count);
            if (count == 0 || sent + count == body.Length && Transfer.Hex(hash) != body.Sha256)
            {
                throw new SourceChangedException("It changed while it was read.");
            }

            if (sent + count == body.Length && body.Last)
            {
                body.Content.Confirm(null);
            }

            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Failure = e as StoreException ?? new StoreException(e.Message, e);
            throw;
        }
    }
}

internal static class XmlText
{
    public static string? Text(this XElement parent, string name) => parent.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value;

    public static IEnumerable<XElement> Named(this XElement parent, string name) => parent.Elements().Where(element => element.Name.LocalName == name);

    public static long Number(this XElement parent, string name) =>
        long.TryParse(parent.Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
            : throw new IOException($"The answer has no valid {name}.");
}
