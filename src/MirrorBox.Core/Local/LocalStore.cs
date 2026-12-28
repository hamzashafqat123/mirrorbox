using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace MirrorBox.Core.Local;

/// <summary>Moments at which a test can stop the process.</summary>
public enum LocalStep
{
    HalfWritten,
    BeforeRename,
    AfterRename,
    BeforeDelete,
    AfterDelete,
}

/// <summary>
/// A folder. A file is written under a temporary name in the folder where it belongs, flushed, and renamed. Whoever opens the
/// final name finds the old file or the new one, also after a crash.
/// </summary>
public sealed class LocalStore : IStore
{
    private const int SharingViolation = unchecked((int)0x80070020);

    private readonly string _root;
    private readonly Throttle _throttle;
    private readonly RunProgress _progress;
    private readonly Func<LocalStep, string, Task> _onStep;
    private readonly ConcurrentQueue<string> _leftovers = new();

    public LocalStore(string folder, Throttle throttle, RunProgress progress, Func<LocalStep, string, Task>? onStep = null)
    {
        Description = folder;
        _root = Verbatim(RealPath.Resolve(folder));
        _throttle = throttle;
        _progress = progress;
        _onStep = onStep ?? ((_, _) => Task.CompletedTask);
    }

    public string Description { get; }

    public bool HasFolders => true;

    public bool KeepsChecksums => false;

    public Task<Listing> ListAsync(CancellationToken stop) => Task.Run(() => List(stop), stop);

    public string? ReasonToRefuse(string key) => Names.ReasonToRefuseAsPath(key, OperatingSystem.IsWindows());

    public Task<StoredFacts> GetFactsAsync(Item item, CancellationToken stop) => Task.FromResult(new StoredFacts(null, null, item.ModifiedUtc));

    /// <summary>Goes down from the root by the exact names, so that "Readme" is not found where only "README" exists.</summary>
    public Task<bool> ExistsAsync(string key, CancellationToken stop)
    {
        var folder = new DirectoryInfo(_root);
        if (!folder.Exists)
        {
            return Task.FromResult(false);
        }

        var parts = key.Split('/');
        foreach (var part in parts[..^1])
        {
            folder = Entries(folder).OfType<DirectoryInfo>().FirstOrDefault(entry => entry.Name == part && !IsLink(entry));
            if (folder is null)
            {
                return Task.FromResult(false);
            }
        }

        return Task.FromResult(Entries(folder).Any(entry => entry is FileInfo && entry.Name == parts[^1] && !IsLink(entry) && !SpecialFiles.IsSpecial(entry.FullName)));
    }

    public Task<IContent> OpenAsync(Item item, CancellationToken stop) => Task.FromResult<IContent>(new LocalContent(PathOf(item.Key)));

    public async Task<IStagedItem> StageAsync(string key, IContent content, bool commit, CancellationToken stop)
    {
        Directory.CreateDirectory(_root);
        var temporary = Path.Combine(WalkTowards(key, create: commit), Names.NewTemporary());
        var staged = new StagedFile(this, key, temporary);
        try
        {
            using (var file = File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                staged.Written = await FillAsync(file, key, content, stop);
            }

            if (commit)
            {
                await staged.CommitAsync(stop);
            }

            return staged;
        }
        catch
        {
            await staged.DisposeAsync();
            throw;
        }
    }

    public async Task DeleteAsync(Item item, CancellationToken stop)
    {
        var path = PathOf(item.Key);
        FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        await _onStep(LocalStep.BeforeDelete, item.Key);
        if (IsLink(entry) != (item.Kind == ItemKind.Link) || entry is DirectoryInfo && !IsLink(entry))
        {
            throw new StoreException("It changed into something else during this run and was not deleted.");
        }

        MakeWritable(entry);
        if (OperatingSystem.IsWindows())
        {
            await PatientlyAsync(entry.Delete, stop);
        }
        else
        {
            File.Delete(path);
        }

        for (var folder = Path.GetDirectoryName(path)!; folder.Length > _root.Length; folder = Path.GetDirectoryName(folder)!)
        {
            try
            {
                Directory.Delete(folder);
            }
            catch (IOException)
            {
                break;
            }
        }

        await _onStep(LocalStep.AfterDelete, item.Key);
    }

    public Task FixCaseAsync(string key, CancellationToken stop)
    {
        var folder = _root;
        foreach (var part in key.Split('/'))
        {
            var entries = Entries(new DirectoryInfo(folder)).Where(entry => entry.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).ToList();
            var wanted = Path.Combine(folder, part);
            if (entries is [var entry] && entry.Name != part)
            {
                if (entry is DirectoryInfo)
                {
                    Directory.Move(entry.FullName, wanted);
                }
                else
                {
                    File.Move(entry.FullName, wanted);
                }
            }

            folder = wanted;
        }

        return Task.CompletedTask;
    }

    public async Task<int> RemoveLeftoversAsync(CancellationToken stop)
    {
        var removed = 0;
        while (_leftovers.TryDequeue(out var path))
        {
            await PatientlyAsync(() => File.Delete(path), stop);
            removed++;
        }

        return removed;
    }

    private Listing List(CancellationToken stop)
    {
        _leftovers.Clear();
        List<Item> items = [];
        List<Note> notes = [];
        var root = new DirectoryInfo(_root);
        if (!root.Exists)
        {
            if (File.Exists(_root))
            {
                throw new StoreException($"{Description} is a file, not a folder.");
            }

            return new Listing(new Dictionary<string, Item>(), StringComparer.Ordinal, [], RootMissing: true);
        }

        // Any folder that cannot be read ends this with an exception. A listing with a hole would look like deleted files.
        var folders = new Stack<(DirectoryInfo Folder, string Prefix)>([(root, "")]);
        while (folders.TryPop(out var next))
        {
            foreach (var entry in Entries(next.Folder))
            {
                stop.ThrowIfCancellationRequested();
                var key = next.Prefix + entry.Name;
                if (IsLink(entry))
                {
                    items.Add(new Item(key, 0, null, null, ItemKind.Link));
                }
                else if (entry is DirectoryInfo folder)
                {
                    folders.Push((folder, key + "/"));
                }
                else if (Names.IsTemporary(entry.Name))
                {
                    _leftovers.Enqueue(entry.FullName);
                    notes.Add(new Note(key, "A temporary file of an interrupted run."));
                }
                else if (SpecialFiles.IsSpecial(entry.FullName))
                {
                    notes.Add(new Note(key, "A pipe, socket or device. It is ignored."));
                }
                else
                {
                    var file = (FileInfo)entry;
                    items.Add(new Item(key, file.Length, file.LastWriteTimeUtc));
                }
            }
        }

        var names = IgnoresCase(items) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return new Listing(items.ToDictionary(item => item.Key, names), names, notes);
    }

    private async Task<Written> FillAsync(SafeFileHandle file, string key, IContent content, CancellationToken stop)
    {
        long position = 0;
        var hashes = await Transfer.ReadAsync(content, async chunk =>
        {
            await _throttle.TakeAsync(chunk.Length, stop);
            await RandomAccess.WriteAsync(file, chunk, position, stop);
            if (position == 0)
            {
                await _onStep(LocalStep.HalfWritten, key);
            }

            position += chunk.Length;
            _progress.AddBytes(chunk.Length);
        }, stop);
        content.Confirm(hashes);
        RandomAccess.FlushToDisk(file);
        if (content.ModifiedUtc is { } modified)
        {
            File.SetLastWriteTimeUtc(file, modified);
        }

        // Read back, because some file systems keep times less exactly.
        return new Written(position, File.GetLastWriteTimeUtc(file), null);
    }

    /// <summary>
    /// The deepest real folder on the way to a key. Links on the way are not followed: they could lead out of the root.
    /// </summary>
    /// <param name="create">Create what is missing. If something is in the way, that is an error.</param>
    private string WalkTowards(string key, bool create)
    {
        if (ReasonToRefuse(key) is { } reason)
        {
            throw new StoreException(reason);
        }

        var folder = _root;
        foreach (var part in key.Split('/')[..^1])
        {
            var next = new DirectoryInfo(Path.Combine(folder, part));
            if (IsLink(next) || !next.Exists)
            {
                if (!create)
                {
                    break;
                }

                if (IsLink(next))
                {
                    throw new StoreException("There is a link on the way to this name, and links are not followed.");
                }

                next.Create();
            }

            folder = next.FullName;
        }

        return folder;
    }

    private async Task PublishAsync(string temporary, string key, CancellationToken stop)
    {
        var path = Path.Combine(WalkTowards(key, create: true), key[(key.LastIndexOf('/') + 1)..]);
        var folder = new DirectoryInfo(path);
        if (folder.Exists && !IsLink(folder))
        {
            RemoveEmptyFolders(folder);
        }

        await _onStep(LocalStep.BeforeRename, key);
        await PatientlyAsync(() =>
        {
            MakeWritable(new FileInfo(path));
            File.Move(temporary, path, overwrite: true);
        }, stop);
        await _onStep(LocalStep.AfterRename, key);
    }

    /// <summary>On Windows a virus scanner, an indexer or a process that is just ending may hold a file for a moment.</summary>
    private static async Task PatientlyAsync(Action change, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception e) when (attempt < 20 && OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException { HResult: SharingViolation })
            {
                await Task.Delay(10 * attempt, stop);
            }
        }
    }

    private static void RemoveEmptyFolders(DirectoryInfo folder)
    {
        foreach (var inner in Entries(folder))
        {
            if (inner is not DirectoryInfo directory || IsLink(inner))
            {
                throw new StoreException("There is a folder with this name, and it is not empty.");
            }

            RemoveEmptyFolders(directory);
        }

        folder.Delete();
    }

    private static void MakeWritable(FileSystemInfo entry)
    {
        if (OperatingSystem.IsWindows() && entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReadOnly) && !IsLink(entry))
        {
            entry.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null;

    private static IEnumerable<FileSystemInfo> Entries(DirectoryInfo folder) =>
        folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Simple });

    /// <summary>
    /// Tries, without writing anything, whether the folder finds a name in the wrong case. Case is a property of a folder or disk,
    /// not of the operating system.
    /// </summary>
    private bool IgnoresCase(List<Item> items)
    {
        var spellings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (items.Any(item => !spellings.Add(item.Key)))
        {
            return false;
        }

        foreach (var name in Entries(new DirectoryInfo(_root)).Where(entry => !IsLink(entry)).Select(entry => entry.Name).Append(null))
        {
            var path = name is null ? _root : Path.Combine(_root, name);
            var parent = Path.GetDirectoryName(path);
            var other = OtherCase(Path.GetFileName(path));
            if (parent is null || other is null)
            {
                continue;
            }

            return Path.Exists(Path.Combine(parent, other))
                && (name is null || !Entries(new DirectoryInfo(parent)).Any(entry => entry.Name == other));
        }

        return OperatingSystem.IsWindows();
    }

    private static string? OtherCase(string name)
    {
        var upper = name.ToUpperInvariant();
        var other = upper == name ? name.ToLowerInvariant() : upper;
        return other == name ? null : other;
    }

    private string PathOf(string key)
    {
        var folder = WalkTowardsExisting(key);
        return Path.Combine(folder, key[(key.LastIndexOf('/') + 1)..]);
    }

    /// <summary>For names that came out of a listing of this folder. They may be ones that would be refused as new names.</summary>
    private string WalkTowardsExisting(string key)
    {
        var folder = _root;
        foreach (var part in key.Split('/')[..^1])
        {
            folder = Path.Combine(folder, part);
            if (IsLink(new DirectoryInfo(folder)))
            {
                throw new StoreException("There is a link on the way to this name, and links are not followed.");
            }
        }

        return folder;
    }

    /// <summary>Paths of this form are not changed by Windows: no limit of 260 characters, and "name." stays "name.".</summary>
    private static string Verbatim(string path) =>
        !OperatingSystem.IsWindows() || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    private sealed class StagedFile(LocalStore store, string key, string temporary) : IStagedItem
    {
        public Written Written { get; set; } = new(0, null, null);

        public Task CommitAsync(CancellationToken stop) => store.PublishAsync(temporary, key, stop);

        /// <summary>After a commit there is nothing left under the temporary name.</summary>
        public ValueTask DisposeAsync()
        {
            File.Delete(temporary);
            return ValueTask.CompletedTask;
        }
    }
}
