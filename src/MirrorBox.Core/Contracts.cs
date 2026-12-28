namespace MirrorBox.Core;

public enum ItemKind
{
    File,

    /// <summary>A symbolic link or junction. Links are never followed and never copied.</summary>
    Link,
}

/// <summary>One object or file. The key is the path below the root, with '/' between the parts on every system.</summary>
/// <param name="ETag">What the store calls this version of the content. Folders have none.</param>
public sealed record Item(string Key, long Size, DateTime? ModifiedUtc = null, string? ETag = null, ItemKind Kind = ItemKind.File);

public sealed record Note(string Key, string Text);

/// <summary>All items of a store. It exists only if the listing was read to its end: an error on any page is an exception.</summary>
/// <param name="Names">How the store tells names apart: with or without regard to case.</param>
public sealed record Listing(
    IReadOnlyDictionary<string, Item> Items,
    StringComparer Names,
    IReadOnlyList<Note> Notes,
    bool RootMissing = false);

/// <summary>What a store remembers about an object besides its size.</summary>
public sealed record StoredFacts(string? Sha256, string? Md5, DateTime? ModifiedUtc);

/// <summary>What was written, to be compared with a later listing.</summary>
public sealed record Written(long Size, DateTime? ModifiedUtc, string? ETag, string? Sha256 = null);

/// <summary>The content of one item as it was when it was opened.</summary>
public interface IContent : IAsyncDisposable
{
    long Length { get; }

    DateTime? ModifiedUtc { get; }

    /// <summary>Returns 0 at the end. Content that comes over the network can only be read from front to back.</summary>
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken stop);

    /// <summary>Throws if the item changed while it was read, or if the bytes are not the ones the store has promised.</summary>
    /// <param name="read">Hashes of everything that was read, or null if the caller has compared them itself.</param>
    void Confirm(ContentHashes? read);
}

/// <summary>Content that is complete in the target store, but may still have to get its name.</summary>
public interface IStagedItem : IAsyncDisposable
{
    Written Written { get; }

    Task CommitAsync(CancellationToken stop);
}

/// <summary>A folder or a part of a bucket.</summary>
public interface IStore
{
    string Description { get; }

    /// <summary>True if a name cannot be a file and a folder at the same time.</summary>
    bool HasFolders { get; }

    /// <summary>True if the store itself remembers checksums. If not, they can only be found by reading.</summary>
    bool KeepsChecksums { get; }

    Task<Listing> ListAsync(CancellationToken stop);

    /// <summary>Why this name cannot be stored here, or null.</summary>
    string? ReasonToRefuse(string key);

    Task<StoredFacts> GetFactsAsync(Item item, CancellationToken stop);

    /// <summary>Asks about one key, without the help of a listing.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken stop);

    Task<IContent> OpenAsync(Item item, CancellationToken stop);

    /// <summary>Writes the content so that nobody can ever see a part of it under this key.</summary>
    /// <param name="commit">False if something is in the way of the name. The caller commits later.</param>
    Task<IStagedItem> StageAsync(string key, IContent content, bool commit, CancellationToken stop);

    Task DeleteAsync(Item item, CancellationToken stop);

    /// <summary>Gives a file the spelling of <paramref name="key"/> where only upper and lower case differ.</summary>
    Task FixCaseAsync(string key, CancellationToken stop);

    /// <summary>Removes what interrupted runs have left: temporary files or unfinished uploads. Returns how many.</summary>
    Task<int> RemoveLeftoversAsync(CancellationToken stop);
}

/// <summary>A problem with an explanation for the user.</summary>
public class StoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The item is not the same as when it was opened. Reading it again may help.</summary>
public sealed class SourceChangedException(string message) : StoreException(message);

/// <summary>A safety rule stopped the run before it changed anything.</summary>
public sealed class RefusedException(string message) : Exception(message);
