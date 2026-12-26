using System.Text.Json.Serialization;

namespace Unity3DExtractor.Core.Formats;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UnityContainerKind
{
    LegacyUnityWeb,
    LegacyUnityRaw,
    UnityFs,
    UnityWebData
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UnityCompressionType
{
    None = 0,
    Lzma = 1,
    Lz4 = 2,
    Lz4HC = 3,
    Lzham = 4
}

[Flags]
public enum ArchiveFlags : uint
{
    CompressionTypeMask = 0x3F,
    BlocksAndDirectoryInfoCombined = 0x40,
    BlocksInfoAtTheEnd = 0x80,
    OldWebPluginCompatibility = 0x100,
    BlockInfoNeedPaddingAtStart = 0x200
}

[Flags]
public enum StorageBlockFlags : ushort
{
    CompressionTypeMask = 0x3F,
    Streamed = 0x40
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EntryKind
{
    DotNetAssembly,
    NativePE,
    UnitySerializedFile,
    UnityBundle,
    UnityWebData,
    ResourceOrData
}

public sealed record StorageBlockInfo(
    uint UncompressedSize,
    uint CompressedSize,
    StorageBlockFlags Flags,
    UnityCompressionType CompressionType);

public sealed record BundleHeader(
    string Signature,
    uint FormatVersion,
    string UnityVersion,
    string UnityRevision,
    long Size,
    ArchiveFlags Flags,
    UnityCompressionType BlocksInfoCompression,
    IReadOnlyList<StorageBlockInfo> Blocks,
    UnityContainerKind ContainerKind,
    string? WrapperCompression = null);

public sealed record DotNetAssemblyMetadata(
    string AssemblyName,
    string Version,
    string MetadataVersion,
    int TypeCount,
    bool Is64Bit);

public sealed record SerializedFileMetadata(
    uint FormatVersion,
    string? UnityVersion,
    long FileSize,
    long DataOffset,
    bool IsBigEndian);

public sealed record EntryInspection(
    EntryKind Kind,
    string Summary,
    DotNetAssemblyMetadata? DotNet = null,
    SerializedFileMetadata? SerializedFile = null);

public sealed record ArchiveEntry(
    int Index,
    string Path,
    long Offset,
    long Size,
    uint Flags,
    EntryInspection Inspection);

public sealed class UnityArchive : IDisposable
{
    private readonly Stream _backingStream;
    private bool _disposed;

    public UnityArchive(BundleHeader header, IReadOnlyList<ArchiveEntry> entries, Stream backingStream)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(backingStream);

        Header = header;
        Entries = entries;
        _backingStream = backingStream;
    }

    public BundleHeader Header { get; }

    public IReadOnlyList<ArchiveEntry> Entries { get; }

    public void CopyEntryTo(ArchiveEntry entry, Stream destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(destination);

        ValidateBounds(entry);
        _backingStream.Position = entry.Offset;
        IO.BigEndianReader.CopyExact(_backingStream, destination, entry.Size);
    }

    public Stream OpenEntryStream(ArchiveEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);

        ValidateBounds(entry);
        return new BoundedReadOnlyStream(_backingStream, entry.Offset, entry.Size);
    }

    private void ValidateBounds(ArchiveEntry entry)
    {
        if (entry.Offset < 0 || entry.Size < 0 || entry.Offset + entry.Size > _backingStream.Length)
        {
            throw new InvalidDataException(
                $"Entry '{entry.Path}' range [{entry.Offset}, {entry.Offset + entry.Size}) exceeds backing stream length {_backingStream.Length}.");
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _backingStream.Dispose();
        }
    }
}

internal sealed class BoundedReadOnlyStream : Stream
{
    private readonly Stream _inner;
    private readonly long _start;
    private readonly long _length;
    private long _position;

    public BoundedReadOnlyStream(Stream inner, long start, long length)
    {
        _inner = inner;
        _start = start;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > _length)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
            _position = value;
        }
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long remaining = _length - _position;
        if (remaining <= 0)
        {
            return 0;
        }

        int toRead = (int)Math.Min(count, remaining);
        _inner.Position = _start + _position;
        int read = _inner.Read(buffer, offset, toRead);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0 || target > _length)
        {
            throw new IOException("Attempted to seek outside the bounded entry stream.");
        }

        _position = target;
        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
