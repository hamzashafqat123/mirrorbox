using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MirrorBox.Lab;

public sealed record StoredObject(byte[] Content, string ETag, IReadOnlyDictionary<string, string> Metadata);

public sealed record S3TestOptions
{
    public int Port { get; init; }

    public string Bucket { get; init; } = "demo";

    /// <summary>Entries per page of a listing.</summary>
    public int PageSize { get; init; } = 1000;

    public int LeastPartBytes { get; init; } = 5 * 1024 * 1024;

    /// <summary>As with encryption by a key service: the ETag looks like an MD5 but is none.</summary>
    public bool OpaqueETags { get; init; }

    /// <summary>Lists unfinished uploads only for an exact key, as some servers do.</summary>
    public bool ListsUploadsByExactKey { get; init; }

    /// <summary>Added to every request, to stand for a network.</summary>
    public TimeSpan Delay { get; init; }
}

public enum Fault
{
    None,

    /// <summary>500, and nothing has happened.</summary>
    Error,

    /// <summary>503 with Retry-After.</summary>
    Throttled,

    /// <summary>403. Trying again is pointless.</summary>
    Forbidden,

    /// <summary>The connection ends and nothing has happened.</summary>
    CutBefore,

    /// <summary>The request is carried out completely, but the answer never arrives.</summary>
    AnswerLost,

    /// <summary>The connection ends after half of the answer.</summary>
    CutInside,

    /// <summary>No answer until the client gives up.</summary>
    Silence,

    /// <summary>Status 200, but the body is an error. S3 does this when it completes multipart uploads.</summary>
    ErrorInside200,

    /// <summary>Half of the body with a matching Content-Length. For listings: half of the entries, and "this was all".</summary>
    HalfAnswer,

    /// <summary>A page of a listing says how many entries it has, but one is missing.</summary>
    MissingEntry,

    /// <summary>More pages are promised, but there is no way to them.</summary>
    NoNextPage,

    /// <summary>Half of the upload is stored, and the server says that all is well.</summary>
    StoresHalf,

    /// <summary>Half of the answer, then nothing until the client is gone.</summary>
    StallInside,
}

/// <param name="Number">Counts from 1.</param>
public sealed record S3TestRequest(int Number, string Method, string? Key, string Operation);

/// <summary>
/// A small S3 server in memory for tests and demos. It follows Amazon's documentation where MirrorBox depends on it, and it can
/// fail on command. Its check of signatures is written separately from the client's, and both are tested with Amazon's examples.
/// </summary>
public sealed class S3TestServer : IAsyncDisposable
{
    public const string AccessKeyId = "FAKE-TEST-KEY";
    public const string SecretAccessKey = "fake-test-secret-not-a-real-key";
    public const string Region = "us-east-1";

    private readonly S3TestOptions _options;
    private readonly WebApplication _app;
    private readonly object _lock = new();
    private readonly SortedDictionary<string, StoredObject> _objects = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<S3TestRequest> _requests = new();
    private readonly ConcurrentQueue<(string Key, string Sha256)> _versions = new();
    private int _number;
    private int _open;
    private int _mostOpen;

    private S3TestServer(S3TestOptions options, WebApplication app)
    {
        _options = options;
        _app = app;
    }

    public Uri Endpoint { get; private set; } = null!;

    /// <summary>Asked for every request before anything happens. It may also wait.</summary>
    public Func<S3TestRequest, Task<Fault>>? OnRequest { get; set; }

    public IReadOnlyList<S3TestRequest> Requests => _requests.ToList();

    /// <summary>Every content that was ever visible under a key.</summary>
    public IReadOnlyList<(string Key, string Sha256)> Versions => _versions.ToList();

    public int MostRequestsAtOnce => _mostOpen;

    public IReadOnlyList<string> UnfinishedUploads
    {
        get
        {
            lock (_lock)
            {
                return _uploads.Values.Select(upload => upload.Key).ToList();
            }
        }
    }

    public static async Task<S3TestServer> StartAsync(S3TestOptions? options = null)
    {
        options ??= new S3TestOptions();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, options.Port);
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;
        });
        var app = builder.Build();
        var server = new S3TestServer(options, app);
        app.Run(server.HandleAsync);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Endpoint = new Uri(address);
        return server;
    }

    public IReadOnlyDictionary<string, StoredObject> Snapshot()
    {
        lock (_lock)
        {
            return new Dictionary<string, StoredObject>(_objects, StringComparer.Ordinal);
        }
    }

    public void Put(string key, byte[] content, string? etag = null, IReadOnlyDictionary<string, string>? metadata = null)
    {
        lock (_lock)
        {
            _objects[key] = new StoredObject(content, etag ?? ETagOf(content), metadata ?? new Dictionary<string, string>());
        }
    }

    public void Remove(string key)
    {
        lock (_lock)
        {
            _objects.Remove(key);
        }
    }

    public void StartUpload(string key)
    {
        lock (_lock)
        {
            var id = NewId();
            _uploads[$"{key}\n{id}"] = new Upload(key, id, new Dictionary<string, string>());
        }
    }

    /// <summary>Somebody else ends all unfinished uploads.</summary>
    public void DropUploads()
    {
        lock (_lock)
        {
            _uploads.Clear();
        }
    }

    public void ForgetRequests()
    {
        _requests.Clear();
        _versions.Clear();
        _number = 0;
        _mostOpen = 0;
    }

    public async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.Zero);
        await _app.StopAsync(limit.Token);
        await _app.DisposeAsync();
    }

    /// <summary>The signature that a request must have, calculated from what arrived.</summary>
    public static string ExpectedSignature(string method, string path, IEnumerable<KeyValuePair<string, string>> query, string signedHeaders,
        Func<string, string> header, string payloadHash, string secret, string scope, string time)
    {
        var text = new StringBuilder();
        text.Append(method).Append('\n').Append(path).Append('\n');
        text.AppendJoin('&', query.Select(pair => Escape(pair.Key, false) + "=" + Escape(pair.Value, false)).Order(StringComparer.Ordinal)).Append('\n');
        foreach (var name in signedHeaders.Split(';'))
        {
            text.Append(name).Append(':').Append(header(name).Trim()).Append('\n');
        }

        text.Append('\n').Append(signedHeaders).Append('\n').Append(payloadHash);
        var toSign = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Sha256(Encoding.UTF8.GetBytes(text.ToString()))}";
        var parts = scope.Split('/');
        var date = Mac(Encoding.UTF8.GetBytes("AWS4" + secret), parts[0]);
        return Convert.ToHexString(Mac(Mac(Mac(Mac(date, parts[1]), parts[2]), parts[3]), toSign)).ToLowerInvariant();

        static byte[] Mac(byte[] key, string value)
        {
            using var mac = new HMACSHA256(key);
            return mac.ComputeHash(Encoding.UTF8.GetBytes(value));
        }
    }

    private static string Escape(string text, bool keepSlashes) =>
        keepSlashes ? string.Join('/', text.Split('/').Select(Uri.EscapeDataString)) : Uri.EscapeDataString(text);

    private async Task HandleAsync(HttpContext context)
    {
        var open = Interlocked.Increment(ref _open);
        for (var most = _mostOpen; open > most; most = _mostOpen)
        {
            Interlocked.CompareExchange(ref _mostOpen, open, most);
        }

        try
        {
            await AnswerAsync(context);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or BadHttpRequestException)
        {
            // The client has gone.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        // The raw target, because ASP.NET would clean up a path like "a/../b".
        var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var path = target.Split('?')[0];
        var names = path.TrimStart('/').Split('/', 2);
        var key = names.Length == 2 && names[1].Length > 0 ? Uri.UnescapeDataString(names[1]) : null;
        var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
        var call = new S3TestRequest(Interlocked.Increment(ref _number), context.Request.Method, key, OperationOf(context.Request.Method, key, query));
        _requests.Enqueue(call);
        var fault = OnRequest is { } ask ? await ask(call) : Fault.None;
        if (_options.Delay > TimeSpan.Zero)
        {
            await Task.Delay(_options.Delay, context.RequestAborted);
        }

        switch (fault)
        {
            case Fault.Silence:
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
                return;
            case Fault.CutBefore:
                context.Abort();
                return;
        }

        using var buffer = new MemoryStream((int)(context.Request.ContentLength ?? 0));
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        var body = buffer.ToArray();
        var answer = fault switch
        {
            Fault.Error => Refuse(500, "InternalError"),
            Fault.Throttled => Refuse(503, "SlowDown") with { RetryAfter = "1" },
            Fault.Forbidden => Refuse(403, "AccessDenied"),
            Fault.ErrorInside200 when call.Method == "POST" => Refuse(500, "InternalError") with { Status = 200 },
            _ when CheckSignature(context.Request, path, query, body) is { } refusal => refusal,
            _ when Uri.UnescapeDataString(names[0]) != _options.Bucket => Refuse(404, "NoSuchBucket"),
            _ => Carry(call, query, context.Request, fault == Fault.StoresHalf ? body[..(body.Length / 2)] : body, fault),
        };
        if (fault == Fault.AnswerLost)
        {
            context.Abort();
            return;
        }

        await SendAsync(context, answer, fault);
    }

    private static async Task SendAsync(HttpContext context, Answer answer, Fault fault)
    {
        var body = fault == Fault.HalfAnswer && context.Request.Method == "GET" && answer.Xml is null ? answer.Body[..(answer.Body.Length / 2)] : answer.Body;
        context.Response.StatusCode = answer.Status;
        context.Response.ContentLength = context.Request.Method == "HEAD" ? answer.Length ?? body.Length : body.Length;
        foreach (var (name, value) in answer.Headers)
        {
            context.Response.Headers[name] = value;
        }

        if (answer.RetryAfter is { } pause)
        {
            context.Response.Headers.RetryAfter = pause;
        }

        if (fault is Fault.CutInside or Fault.StallInside)
        {
            await context.Response.Body.WriteAsync(body.AsMemory(0, body.Length / 2), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            if (fault == Fault.StallInside)
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }

            context.Abort();
        }
        else if (context.Request.Method != "HEAD")
        {
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
        }
    }

    private static string OperationOf(string method, string? key, Dictionary<string, string> query) => (method, key) switch
    {
        ("GET", null) when query.ContainsKey("uploads") => "ListUploads",
        ("GET", null) => "List",
        ("POST", not null) when query.ContainsKey("uploads") => "CreateUpload",
        ("POST", not null) => "CompleteUpload",
        ("PUT", not null) when query.ContainsKey("uploadId") => "UploadPart",
        ("DELETE", not null) when query.ContainsKey("uploadId") => "AbortUpload",
        ("PUT", not null) => "Put",
        ("GET", not null) => "Get",
        ("HEAD", not null) => "Head",
        ("DELETE", not null) => "Delete",
        _ => "Unknown",
    };

    private static Answer? CheckSignature(HttpRequest request, string path, Dictionary<string, string> query, byte[] body)
    {
        var fields = request.Headers.Authorization.ToString().Replace("AWS4-HMAC-SHA256 ", "", StringComparison.Ordinal).Split(',')
            .Select(field => field.Trim().Split('=', 2)).Where(field => field.Length == 2).ToDictionary(field => field[0], field => field[1]);
        if (!fields.TryGetValue("Credential", out var credential) || !fields.TryGetValue("SignedHeaders", out var signed) || !fields.TryGetValue("Signature", out var signature))
        {
            return Refuse(403, "AccessDenied");
        }

        if (credential.Split('/', 2) is not [AccessKeyId, var scope])
        {
            return Refuse(403, "InvalidAccessKeyId");
        }

        // The host and all x-amz- headers must be signed.
        var needed = request.Headers.Keys.Select(name => name.ToLowerInvariant()).Where(name => name == "host" || name.StartsWith("x-amz-", StringComparison.Ordinal));
        var payloadHash = request.Headers["x-amz-content-sha256"].ToString();
        var time = request.Headers["x-amz-date"].ToString();
        if (needed.Except(signed.Split(';')).Any() || scope != $"{time[..8]}/{Region}/s3/aws4_request")
        {
            return Refuse(403, "AccessDenied");
        }

        var sent = DateTime.ParseExact(time, "yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        if (Math.Abs((DateTime.UtcNow - sent).TotalMinutes) > 15)
        {
            return Refuse(403, "RequestTimeTooSkewed");
        }

        var expected = ExpectedSignature(request.Method, Escape(Uri.UnescapeDataString(path), true), query, signed, name => request.Headers[name].ToString(), payloadHash, SecretAccessKey, scope, time);
        return signature != expected ? Refuse(403, "SignatureDoesNotMatch")
            : payloadHash != Sha256(body) ? Refuse(400, "XAmzContentSHA256Mismatch")
            : null;
    }

    private Answer Carry(S3TestRequest call, Dictionary<string, string> query, HttpRequest request, byte[] body, Fault fault)
    {
        lock (_lock)
        {
            return call.Operation switch
            {
                "List" => List(query, fault),
                "ListUploads" => ListUploads(query),
                "Put" => Store(call.Key!, body, MetadataOf(request), null),
                "Get" or "Head" => Read(call.Key!, request),
                "Delete" => Delete(call.Key!),
                "CreateUpload" => CreateUpload(call.Key!, MetadataOf(request)),
                "UploadPart" => UploadPart(call.Key!, query, body),
                "CompleteUpload" => CompleteUpload(call.Key!, query, body),
                "AbortUpload" => _uploads.Remove($"{call.Key}\n{query["uploadId"]}") ? new Answer(204, []) : Refuse(404, "NoSuchUpload"),
                _ => Refuse(405, "MethodNotAllowed"),
            };
        }
    }

    private Answer Read(string key, HttpRequest request)
    {
        if (!_objects.TryGetValue(key, out var found))
        {
            return Refuse(404, "NoSuchKey");
        }

        if (request.Headers.IfMatch is [{ } wanted, ..] && wanted.Trim('"') != found.ETag)
        {
            return Refuse(412, "PreconditionFailed");
        }

        var answer = new Answer(200, found.Content) { Headers = HeadersOf(found), Length = found.Content.Length };
        if (request.GetTypedHeaders().Range?.Ranges.FirstOrDefault()?.From is not { } from)
        {
            return answer;
        }

        if (from >= found.Content.Length)
        {
            return Refuse(416, "InvalidRange");
        }

        answer.Headers["Content-Range"] = $"bytes {from}-{found.Content.Length - 1}/{found.Content.Length}";
        return answer with { Status = 206, Body = found.Content[(int)from..], Length = found.Content.Length - from };
    }

    private Answer Store(string key, byte[] body, IReadOnlyDictionary<string, string> metadata, string? etag)
    {
        var stored = new StoredObject(body, etag ?? ETagOf(body), metadata);
        _objects[key] = stored;
        _versions.Enqueue((key, Sha256(body)));
        return new Answer(200, []) { Headers = HeadersOf(stored) };
    }

    private Answer Delete(string key)
    {
        _objects.Remove(key);
        return new Answer(204, []);
    }

    private Answer List(Dictionary<string, string> query, Fault fault)
    {
        var prefix = query.GetValueOrDefault("prefix", "");
        var after = query.TryGetValue("continuation-token", out var token) ? Encoding.UTF8.GetString(Convert.FromBase64String(token)) : null;
        var rest = _objects.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Where(pair => after is null || StringComparer.Ordinal.Compare(pair.Key, after) > 0).ToList();
        var page = rest.Take(_options.PageSize).ToList();
        var more = rest.Count > page.Count || fault == Fault.NoNextPage;
        if (fault == Fault.HalfAnswer)
        {
            page = page.Take(page.Count / 2).ToList();
            more = false;
        }

        var count = page.Count;
        if (fault == Fault.MissingEntry)
        {
            page = page.Skip(1).ToList();
        }

        var xml = Document("ListBucketResult",
            new XElement("KeyCount", count),
            new XElement("IsTruncated", more ? "true" : "false"),
            more && fault != Fault.NoNextPage && page.Count > 0 ? new XElement("NextContinuationToken", Convert.ToBase64String(Encoding.UTF8.GetBytes(page[^1].Key))) : null,
            page.Select(pair => new XElement("Contents",
                new XElement("Key", UrlInXml(pair.Key)), new XElement("Size", pair.Value.Content.Length), new XElement("ETag", $"\"{pair.Value.ETag}\""))));
        return new Answer(200, Encoding.UTF8.GetBytes(xml)) { Xml = xml };
    }

    private Answer ListUploads(Dictionary<string, string> query)
    {
        var prefix = query.GetValueOrDefault("prefix", "");
        var after = query.TryGetValue("key-marker", out var marker) ? $"{marker}\n{query.GetValueOrDefault("upload-id-marker")}" : null;
        var rest = _uploads.Where(pair => _options.ListsUploadsByExactKey ? pair.Value.Key == prefix : pair.Value.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Where(pair => after is null || StringComparer.Ordinal.Compare(pair.Key, after) > 0).Select(pair => pair.Value).ToList();
        var page = rest.Take(_options.PageSize).ToList();
        var more = rest.Count > page.Count;
        var xml = Document("ListMultipartUploadsResult",
            new XElement("IsTruncated", more ? "true" : "false"),
            more ? new XElement("NextKeyMarker", UrlInXml(page[^1].Key)) : null,
            more ? new XElement("NextUploadIdMarker", page[^1].Id) : null,
            page.Select(upload => new XElement("Upload", new XElement("Key", UrlInXml(upload.Key)), new XElement("UploadId", upload.Id))));
        return new Answer(200, Encoding.UTF8.GetBytes(xml)) { Xml = xml };
    }

    private Answer CreateUpload(string key, Dictionary<string, string> metadata)
    {
        var id = NewId();
        _uploads[$"{key}\n{id}"] = new Upload(key, id, metadata);
        var xml = Document("InitiateMultipartUploadResult", new XElement("UploadId", id));
        return new Answer(200, Encoding.UTF8.GetBytes(xml)) { Xml = xml };
    }

    private Answer UploadPart(string key, Dictionary<string, string> query, byte[] body)
    {
        if (!_uploads.TryGetValue($"{key}\n{query["uploadId"]}", out var upload))
        {
            return Refuse(404, "NoSuchUpload");
        }

        var part = new StoredObject(body, ETagOf(body), upload.Metadata);
        upload.Parts[int.Parse(query["partNumber"], CultureInfo.InvariantCulture)] = part;
        return new Answer(200, []) { Headers = new Dictionary<string, string> { ["ETag"] = $"\"{part.ETag}\"" } };
    }

    private Answer CompleteUpload(string key, Dictionary<string, string> query, byte[] body)
    {
        if (!_uploads.TryGetValue($"{key}\n{query["uploadId"]}", out var upload))
        {
            return Refuse(404, "NoSuchUpload");
        }

        List<StoredObject> parts = [];
        var last = 0;
        foreach (var element in XElement.Parse(Encoding.UTF8.GetString(body)).Elements())
        {
            var values = element.Elements().ToDictionary(child => child.Name.LocalName, child => child.Value);
            var number = int.Parse(values["PartNumber"], CultureInfo.InvariantCulture);
            if (number <= last)
            {
                return Refuse(400, "InvalidPartOrder");
            }

            if (!upload.Parts.TryGetValue(number, out var part) || part.ETag != values["ETag"].Trim('"'))
            {
                return Refuse(400, "InvalidPart");
            }

            last = number;
            parts.Add(part);
        }

        if (parts.Count == 0 || parts.SkipLast(1).Any(part => part.Content.Length < _options.LeastPartBytes))
        {
            return Refuse(400, "EntityTooSmall");
        }

        var etag = $"{Md5(parts.SelectMany(part => MD5.HashData(part.Content)).ToArray())}-{parts.Count}";
        Store(key, Join(parts), upload.Metadata, etag);
        _uploads.Remove($"{key}\n{upload.Id}");
        var xml = Document("CompleteMultipartUploadResult", new XElement("Key", key), new XElement("ETag", $"\"{etag}\""));
        return new Answer(200, Encoding.UTF8.GetBytes(xml)) { Xml = xml };
    }

    private static byte[] Join(List<StoredObject> parts)
    {
        var whole = new byte[parts.Sum(part => part.Content.Length)];
        var position = 0;
        foreach (var part in parts)
        {
            part.Content.CopyTo(whole, position);
            position += part.Content.Length;
        }

        return whole;
    }

    private Dictionary<string, string> HeadersOf(StoredObject stored)
    {
        var headers = new Dictionary<string, string>(stored.Metadata) { ["ETag"] = $"\"{stored.ETag}\"" };
        if (_options.OpaqueETags)
        {
            headers["x-amz-server-side-encryption"] = "aws:kms";
        }

        return headers;
    }

    private static Dictionary<string, string> MetadataOf(HttpRequest request) => request.Headers
        .Where(header => header.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(header => header.Key.ToLowerInvariant(), header => header.Value.ToString());

    private string ETagOf(byte[] content) => _options.OpaqueETags ? NewId() : Md5(content);

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string Md5(byte[] content) => Convert.ToHexString(MD5.HashData(content)).ToLowerInvariant();

    private static string Sha256(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    /// <summary>S3 writes a space as a plus sign here.</summary>
    private static string UrlInXml(string key) => Escape(key, true).Replace("%20", "+", StringComparison.Ordinal);

    private static string Document(string name, params object?[] content) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + new XElement(name, content).ToString(SaveOptions.DisableFormatting);

    private static Answer Refuse(int status, string code)
    {
        // Like the real one, the answer repeats things that must not end up in a log.
        var xml = $"<Error><Code>{SecurityElement.Escape(code)}</Code><Message>Refused.</Message><AWSAccessKeyId>{AccessKeyId}</AWSAccessKeyId></Error>";
        return new Answer(status, Encoding.UTF8.GetBytes(xml)) { Xml = xml };
    }

    private sealed record Answer(int Status, byte[] Body)
    {
        public Dictionary<string, string> Headers { get; init; } = [];

        public long? Length { get; init; }

        public string? Xml { get; init; }

        public string? RetryAfter { get; init; }
    }

    private sealed record Upload(string Key, string Id, IReadOnlyDictionary<string, string> Metadata)
    {
        public Dictionary<int, StoredObject> Parts { get; } = [];
    }
}
