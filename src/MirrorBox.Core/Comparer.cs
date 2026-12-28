namespace MirrorBox.Core;

/// <summary>
/// Decides whether two items of the same name have the same content: by size, then by a checksum that the store remembers,
/// then by modification time. Whatever cannot be shown to be equal counts as different and is copied.
/// </summary>
public static class Comparer
{
    /// <param name="full">Reads both sides completely and believes no checksum or time that a store has written down.</param>
    public static async Task<bool> SameAsync(IStore source, IStore target, Pair pair, bool full, CancellationToken stop)
    {
        if (pair.Target.Kind == ItemKind.Link || pair.Source.Size != pair.Target.Size)
        {
            return false;
        }

        if (full)
        {
            var ours = await ReadAsync(source, pair.Source, stop);
            return ours is not null && ours.Sha256 == (await ReadAsync(target, pair.Target, stop))?.Sha256;
        }

        return target.KeepsChecksums ? await SameAsStoredAsync(source, pair.Source, target, pair.Target, stop)
            : source.KeepsChecksums ? await SameAsStoredAsync(target, pair.Target, source, pair.Source, stop)
            : pair.Source.ModifiedUtc is { } time && time == pair.Target.ModifiedUtc;
    }

    private static async Task<bool> SameAsStoredAsync(IStore folder, Item file, IStore bucket, Item stored, CancellationToken stop)
    {
        ContentHashes? hashes = null;
        if (ETags.MayBeMd5(stored.ETag))
        {
            hashes = await ReadAsync(folder, file, stop);
            if (hashes?.Md5 == stored.ETag)
            {
                return true;
            }
        }

        // The ETag of a multipart upload or of an encrypted object is not the MD5 of its content, so a difference proves nothing yet.
        var facts = await bucket.GetFactsAsync(stored, stop);
        if (facts.Sha256 is not null)
        {
            hashes ??= await ReadAsync(folder, file, stop);
            return hashes?.Sha256 == facts.Sha256;
        }

        return facts.Md5 is null && facts.ModifiedUtc is { } time && time == file.ModifiedUtc;
    }

    /// <summary>Null if the file is changing right now. It is then copied, and that will look more closely.</summary>
    private static async Task<ContentHashes?> ReadAsync(IStore store, Item item, CancellationToken stop)
    {
        try
        {
            await using var content = await store.OpenAsync(item, stop);
            var hashes = await Transfer.ReadAsync(content, null, stop);
            content.Confirm(null);
            return hashes;
        }
        catch (SourceChangedException)
        {
            return null;
        }
    }
}

public static class ETags
{
    /// <summary>32 hex digits can be an MD5. A multipart upload has a dash and the number of its parts at the end.</summary>
    public static bool MayBeMd5(string? etag) => etag is { Length: 32 } && etag.All(char.IsAsciiHexDigitLower);
}
