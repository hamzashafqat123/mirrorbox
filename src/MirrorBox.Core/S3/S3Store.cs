using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MirrorBox.Core.S3;

public sealed record S3StoreOptions
{
    /// <summary>Larger files are sent in parts of this size. S3 wants at least 5 MiB, except for the last part.</summary>
    public long PartBytes { get; init; } = 16 * 1024 * 1024;

    public int Parallel { get; init; } = 8;

    /// <summary>How long a run that has failed or was interrupted may still try to remove its unfinished upload.</summary>
    public TimeSpan CleanUpLimit { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>The objects of a bucket whose keys begin with a prefix.</summary>
public sealed class S3Store(S3Client client, string prefix, S3StoreOptions options) : IStore
{
    private const int MostParts = 10_000;

    /// <summary>Empty, or it ends with a slash: a mirror of "photos" must not touch "photos-old/a.jpg".</summary>
    private readonly string _prefix = prefix.Trim('/') is { Length: > 0 } name ? name + "/" : "";

    public string Description => $"s3://{client.Bucket}/{_prefix}";

    public bool HasFolders => false;

    public bool KeepsChecksums => true;

    public string? ReasonToRefuse(string key) => Names.ReasonToRefuseAsKey(_prefix + key);

    /// <summary>
    /// Reads all pages. Every sign that something is missing is an error, because a missing key means a deletion on one side
    /// or a wrong "new" on the other.
    /// </summary>
    public async Task<Listing> ListAsync(CancellationToken stop)
    {
        var items = new Dictionary<string, Item>(StringComparer.Ordinal);
        List<Note> notes = [];
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        for (string? token = null; ;)
        {
            List<(string, string)> query = [("list-type", "2"), ("encoding-type", "url"), ("prefix", _prefix)];
            if (token is not null)
            {
                query.Add(("continuation-token", token));
            }

            using var answer = await client.SendAsync(new S3Request(HttpMethod.Get, null) { Query = query }, stop);
            var page = answer.Xml;
            var entries = page.Named("Contents").ToList();
            if (page.Text("KeyCount") is not null && page.Number("KeyCount") != entries.Count)
            {
                throw Broken("a page has fewer entries than it says");
            }

            foreach (var entry in entries)
            {
                var full = Decode(entry.Text("Key") ?? throw Broken("an entry has no key"));
                if (!full.StartsWith(_prefix, StringComparison.Ordinal))
                {
                    throw Broken("it has a key from outside");
                }

                var key = full[_prefix.Length..];
                var size = entry.Number("Size");
                if (key.Length == 0)
                {
                    continue;
                }

                if (size == 0 && key.EndsWith('/'))
                {
                    notes.Add(new Note(key, "An empty object that some tools create to show a folder."));
                }

                if (!items.TryAdd(key, new Item(key, size, null, entry.Text("ETag")?.Trim('"'))))
                {
                    throw Broken("it has a key twice");
                }
            }

            switch (page.Text("IsTruncated"))
            {
                case "false":
                    return new Listing(items, StringComparer.Ordinal, notes, RootMissing: false);
                case "true":
                    token = page.Text("NextContinuationToken");
                    if (string.IsNullOrEmpty(token) || !tokens.Add(token))
                    {
                        throw Broken("there are more pages, but no way to the next one");
                    }

                    break;
                default:
                    throw Broken("a page does not say whether it is the last one");
            }
        }

        StoreException Broken(string what) => new($"The listing of {Description} cannot be trusted: {what}.");
    }

    public async Task<StoredFacts> GetFactsAsync(Item item, CancellationToken stop)
    {
        using var answer = await client.SendAsync(new S3Request(HttpMethod.Head, _prefix + item.Key), stop);
        return S3Metadata.Read(answer);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken stop)
    {
        // S3 has no longer keys, and a server may refuse the question.
        if (ReasonToRefuse(key) is not null)
        {
            return false;
        }

        try
        {
            using var answer = await client.SendAsync(new S3Request(HttpMethod.Head, _prefix + key), stop);
            return true;
        }
        catch (S3Exception e) when (e.Status == 404)
        {
            return false;
        }
    }

    public Task<IContent> OpenAsync(Item item, CancellationToken stop) => S3Content.OpenAsync(client, _prefix + item.Key, item, stop);

    public async Task<IStagedItem> StageAsync(string key, IContent content, bool commit, CancellationToken stop)
    {
        var partBytes = Math.Max(options.PartBytes, (content.Length + MostParts - 1) / MostParts);
        var (whole, parts) = await HashAsync(content, partBytes, stop);
        content.Confirm(null);
        var metadata = S3Metadata.For(whole, content.ModifiedUtc);
        if (content.Length > partBytes)
        {
            return new Stored(await SendInPartsAsync(_prefix + key, content, partBytes, whole, parts, metadata, stop));
        }

        using var answer = await client.SendAsync(new S3Request(HttpMethod.Put, _prefix + key)
        {
            Headers = metadata,
            Content = new S3Body(content, 0, content.Length, whole, Last: true),
        }, stop);
        return new Stored(new Written(content.Length, null, answer.ETag, whole));
    }

    public async Task DeleteAsync(Item item, CancellationToken stop)
    {
        using var answer = await client.SendAsync(new S3Request(HttpMethod.Delete, _prefix + item.Key), stop);
    }

    public Task FixCaseAsync(string key, CancellationToken stop) => Task.CompletedTask;

    public async Task<int> RemoveLeftoversAsync(CancellationToken stop)
    {
        try
        {
            return await AbortUploadsAsync(_prefix, _ => true, stop);
        }
        catch (S3Exception e) when (e.Status is 403 or 501)
        {
            client.Progress.Log($"Unfinished uploads could not be looked for: {e.Code ?? e.Status.ToString(CultureInfo.InvariantCulture)}.");
            return 0;
        }
    }

    /// <summary>One pass over the content gives the hash of the whole and of each part, so all parts belong to the same version.</summary>
    private static async Task<(string Whole, IReadOnlyList<string> Parts)> HashAsync(IContent content, long partBytes, CancellationToken stop)
    {
        List<string> parts = [];
        using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long inPart = 0;
        var whole = await Transfer.ReadAsync(content, chunk =>
        {
            while (!chunk.IsEmpty)
            {
                var piece = chunk[..(int)Math.Min(chunk.Length, partBytes - inPart)];
                part.AppendData(piece.Span);
                inPart += piece.Length;
                chunk = chunk[piece.Length..];
                if (inPart == partBytes)
                {
                    parts.Add(Transfer.Hex(part));
                    inPart = 0;
                }
            }

            return ValueTask.CompletedTask;
        }, stop);
        if (inPart > 0)
        {
            parts.Add(Transfer.Hex(part));
        }

        return (whole.Sha256, parts);
    }

    /// <summary>The object appears when the upload is completed, and not before. Until then the old one stays.</summary>
    private async Task<Written> SendInPartsAsync(
        string key, IContent content, long partBytes, string whole, IReadOnlyList<string> parts, IReadOnlyList<(string, string)> metadata, CancellationToken stop)
    {
        // Some servers list an unfinished upload only if they are asked for exactly its key.
        await AbortOthersAsync(key, null, stop);
        string upload;
        bool mayHaveTwin;
        using (var created = await client.SendAsync(new S3Request(HttpMethod.Post, key) { Query = [("uploads", "")], Headers = metadata }, stop))
        {
            upload = created.Xml.Text("UploadId") ?? throw new StoreException("The server started an upload without a name.");
            mayHaveTwin = created.Attempts > 1;
        }

        try
        {
            if (mayHaveTwin)
            {
                await AbortOthersAsync(key, upload, stop);
            }

            var etags = new ConcurrentDictionary<int, string>();
            await Parallel.ForEachAsync(Enumerable.Range(0, parts.Count), new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = stop }, async (index, stopParts) =>
            {
                var offset = index * partBytes;
                using var sent = await client.SendAsync(new S3Request(HttpMethod.Put, key)
                {
                    Query = [("partNumber", (index + 1).ToString(CultureInfo.InvariantCulture)), ("uploadId", upload)],
                    Content = new S3Body(content, offset, Math.Min(partBytes, content.Length - offset), parts[index], Last: false),
                }, stopParts);
                etags[index] = sent.ETag ?? throw new StoreException("The server did not confirm a part.");
            });
            content.Confirm(null);
            return new Written(content.Length, null, await CompleteAsync(key, upload, etags, whole, content.Length, stop), whole);
        }
        catch
        {
            await AbortQuietlyAsync(key, upload);
            throw;
        }
    }

    private async Task<string?> CompleteAsync(string key, string upload, ConcurrentDictionary<int, string> etags, string whole, long length, CancellationToken stop)
    {
        var xml = new StringBuilder("<CompleteMultipartUpload xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");
        foreach (var (index, etag) in etags.OrderBy(pair => pair.Key))
        {
            xml.Append(CultureInfo.InvariantCulture, $"<Part><PartNumber>{index + 1}</PartNumber><ETag>&quot;{System.Security.SecurityElement.Escape(etag)}&quot;</ETag></Part>");
        }

        xml.Append("</CompleteMultipartUpload>");
        try
        {
            using var answer = await client.SendAsync(new S3Request(HttpMethod.Post, key) { Query = [("uploadId", upload)], Xml = xml.ToString() }, stop);
            return answer.Xml.Text("ETag")?.Trim('"');
        }
        catch (S3Exception e) when (e.Code == "NoSuchUpload")
        {
            // The answer to an earlier attempt can have been lost after the upload was completed. The object itself tells.
            using var found = await client.SendAsync(new S3Request(HttpMethod.Head, key), stop);
            if (S3Metadata.Read(found).Sha256 != whole || found.Length != length)
            {
                throw;
            }

            return found.ETag;
        }
    }

    private async Task AbortOthersAsync(string key, string? ours, CancellationToken stop)
    {
        try
        {
            await AbortUploadsAsync(key, upload => upload.Key == key && upload.Id != ours, stop);
        }
        catch (S3Exception e) when (e.Status is 403 or 501)
        {
            // RemoveLeftoversAsync has already told the user.
        }
    }

    private async Task<int> AbortUploadsAsync(string prefixOfKeys, Func<(string Key, string Id), bool> which, CancellationToken stop)
    {
        List<(string Key, string Id)> found = [];
        var markers = new HashSet<(string, string)>();
        for ((string Key, string Id)? marker = null; ;)
        {
            List<(string, string)> query = [("uploads", ""), ("encoding-type", "url"), ("prefix", prefixOfKeys)];
            if (marker is { } from)
            {
                query.AddRange([("key-marker", from.Key), ("upload-id-marker", from.Id)]);
            }

            using var answer = await client.SendAsync(new S3Request(HttpMethod.Get, null) { Query = query }, stop);
            var page = answer.Xml;
            found.AddRange(page.Named("Upload").Select(upload => (Decode(upload.Text("Key") ?? ""), upload.Text("UploadId") ?? "")));
            if (page.Text("IsTruncated") != "true")
            {
                break;
            }

            marker = (Decode(page.Text("NextKeyMarker") ?? ""), page.Text("NextUploadIdMarker") ?? "");
            if (!markers.Add(marker.Value))
            {
                throw new StoreException("The list of unfinished uploads does not end.");
            }
        }

        // The prefix is checked again: an upload of somebody else must not be ended because of a server that ignores it.
        var ours = found.Where(upload => upload.Key.StartsWith(prefixOfKeys, StringComparison.Ordinal) && which(upload)).ToList();
        foreach (var (key, id) in ours)
        {
            await AbortAsync(key, id, stop);
        }

        return ours.Count;
    }

    private async Task AbortAsync(string key, string upload, CancellationToken stop)
    {
        try
        {
            using var answer = await client.SendAsync(new S3Request(HttpMethod.Delete, key) { Query = [("uploadId", upload)] }, stop);
        }
        catch (S3Exception e) when (e.Status == 404)
        {
            // Already gone.
        }
    }

    /// <summary>Also after Ctrl+C, but not for long. What this misses is found by the next run.</summary>
    private async Task AbortQuietlyAsync(string key, string upload)
    {
        using var limit = new CancellationTokenSource(options.CleanUpLimit);
        try
        {
            await AbortAsync(key, upload, limit.Token);
        }
        catch (Exception e)
        {
            client.Progress.Log($"The unfinished upload of {key} is still there ({e.Message}). The next run removes it.");
        }
    }

    /// <summary>S3 writes a space as '+' in listings with encoding-type=url, and a plus sign as %2B.</summary>
    private static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));

    private sealed class Stored(Written written) : IStagedItem
    {
        public Written Written { get; } = written;

        public Task CommitAsync(CancellationToken stop) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
