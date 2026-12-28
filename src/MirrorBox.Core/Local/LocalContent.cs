using Microsoft.Win32.SafeHandles;

namespace MirrorBox.Core.Local;

/// <summary>An open file. Other programs may write to it at the same time, which <see cref="Confirm"/> notices.</summary>
internal sealed class LocalContent : IContent
{
    private readonly SafeFileHandle _file;
    private readonly DateTime _modified;

    public LocalContent(string path)
    {
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Length = RandomAccess.GetLength(_file);
        _modified = File.GetLastWriteTimeUtc(_file);
    }

    public long Length { get; }

    public DateTime? ModifiedUtc => _modified;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken stop) => RandomAccess.ReadAsync(_file, buffer, offset, stop);

    public void Confirm(ContentHashes? read)
    {
        if (RandomAccess.GetLength(_file) != Length || File.GetLastWriteTimeUtc(_file) != _modified)
        {
            throw new SourceChangedException("It changed while it was read.");
        }
    }

    public ValueTask DisposeAsync()
    {
        _file.Dispose();
        return ValueTask.CompletedTask;
    }
}
