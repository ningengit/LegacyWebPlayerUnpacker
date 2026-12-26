using System.Buffers.Binary;
using System.Text;

namespace Unity3DExtractor.Core.IO;

public sealed class BigEndianReader : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _buffer = new byte[8];
    private bool _disposed;

    public BigEndianReader(Stream stream, bool isBigEndian = true, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        IsBigEndian = isBigEndian;
        _leaveOpen = leaveOpen;
    }

    public Stream BaseStream => _stream;

    public bool IsBigEndian { get; set; }

    public long Position
    {
        get => _stream.Position;
        set => _stream.Position = value;
    }

    public long Length => _stream.Length;

    public byte ReadByte()
    {
        int value = _stream.ReadByte();
        if (value < 0)
        {
            throw new EndOfStreamException("Unexpected end of stream while reading byte.");
        }
        return (byte)value;
    }

    public byte[] ReadBytes(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Byte count must be non-negative.");
        }
        if (count == 0)
        {
            return [];
        }
        byte[] result = new byte[count];
        _stream.ReadExactly(result);
        return result;
    }

    public short ReadInt16()
    {
        Span<byte> span = _buffer.AsSpan(0, 2);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadInt16BigEndian(span)
            : BinaryPrimitives.ReadInt16LittleEndian(span);
    }

    public ushort ReadUInt16()
    {
        Span<byte> span = _buffer.AsSpan(0, 2);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(span)
            : BinaryPrimitives.ReadUInt16LittleEndian(span);
    }

    public int ReadInt32()
    {
        Span<byte> span = _buffer.AsSpan(0, 4);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadInt32BigEndian(span)
            : BinaryPrimitives.ReadInt32LittleEndian(span);
    }

    public uint ReadUInt32()
    {
        Span<byte> span = _buffer.AsSpan(0, 4);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(span)
            : BinaryPrimitives.ReadUInt32LittleEndian(span);
    }

    public long ReadInt64()
    {
        Span<byte> span = _buffer.AsSpan(0, 8);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadInt64BigEndian(span)
            : BinaryPrimitives.ReadInt64LittleEndian(span);
    }

    public ulong ReadUInt64()
    {
        Span<byte> span = _buffer.AsSpan(0, 8);
        _stream.ReadExactly(span);
        return IsBigEndian
            ? BinaryPrimitives.ReadUInt64BigEndian(span)
            : BinaryPrimitives.ReadUInt64LittleEndian(span);
    }

    public string ReadNullTerminatedString(int maxLength = 32767)
    {
        if (maxLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "maxLength must be non-negative.");
        }

        using var ms = new MemoryStream();
        for (int i = 0; i < maxLength; i++)
        {
            int b = _stream.ReadByte();
            if (b <= 0)
            {
                break;
            }
            ms.WriteByte((byte)b);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Align(int alignment)
    {
        if (alignment <= 1)
        {
            return;
        }
        long mod = _stream.Position % alignment;
        if (mod != 0)
        {
            _stream.Position += alignment - mod;
        }
    }

    public static void CopyExact(Stream source, Stream destination, long count)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be non-negative.");
        }

        byte[] buffer = new byte[Math.Min(81920, (int)Math.Max(count, 1))];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                throw new EndOfStreamException($"Unexpected end of stream while copying data ({remaining} bytes remaining).");
            }
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }
    }
}
