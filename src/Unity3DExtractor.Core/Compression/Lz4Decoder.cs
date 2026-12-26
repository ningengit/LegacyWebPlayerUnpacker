namespace Unity3DExtractor.Core.Compression;

public static class Lz4Decoder
{
    public static byte[] DecodeBlock(ReadOnlySpan<byte> source, int uncompressedSize)
    {
        if (uncompressedSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedSize), uncompressedSize, "Uncompressed size must be non-negative.");
        }

        byte[] destination = new byte[uncompressedSize];
        int written = DecodeBlock(source, destination);
        if (written != uncompressedSize)
        {
            throw new InvalidDataException($"LZ4 decompression size mismatch: wrote {written} bytes, expected {uncompressedSize} bytes.");
        }
        return destination;
    }

    public static int DecodeBlock(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int srcPos = 0;
        int dstPos = 0;

        while (srcPos < source.Length)
        {
            byte token = source[srcPos++];

            int literalLength = token >> 4;
            if (literalLength == 15)
            {
                byte extra;
                do
                {
                    if (srcPos >= source.Length)
                    {
                        throw new InvalidDataException("Truncated LZ4 literal length.");
                    }
                    extra = source[srcPos++];
                    literalLength += extra;
                } while (extra == 255);
            }

            if (literalLength < 0 || srcPos + literalLength > source.Length)
            {
                throw new InvalidDataException($"LZ4 literal length {literalLength} exceeds input bounds.");
            }
            if (dstPos + literalLength > destination.Length)
            {
                throw new InvalidDataException($"LZ4 literal length {literalLength} exceeds output bounds.");
            }

            source.Slice(srcPos, literalLength).CopyTo(destination.Slice(dstPos, literalLength));
            srcPos += literalLength;
            dstPos += literalLength;

            if (srcPos >= source.Length)
            {
                break;
            }

            if (srcPos + 2 > source.Length)
            {
                throw new InvalidDataException("Truncated LZ4 match offset.");
            }

            int offset = source[srcPos] | (source[srcPos + 1] << 8);
            srcPos += 2;
            if (offset <= 0 || offset > dstPos)
            {
                throw new InvalidDataException($"Invalid LZ4 match offset {offset} at output position {dstPos}.");
            }

            int matchLength = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte extra;
                do
                {
                    if (srcPos >= source.Length)
                    {
                        throw new InvalidDataException("Truncated LZ4 match length.");
                    }
                    extra = source[srcPos++];
                    matchLength += extra;
                } while (extra == 255);
            }

            if (matchLength < 0 || dstPos + matchLength > destination.Length)
            {
                throw new InvalidDataException($"LZ4 match length {matchLength} exceeds output bounds.");
            }

            int matchPos = dstPos - offset;
            if (offset >= matchLength)
            {
                destination.Slice(matchPos, matchLength).CopyTo(destination.Slice(dstPos, matchLength));
                dstPos += matchLength;
            }
            else
            {
                for (int i = 0; i < matchLength; i++)
                {
                    destination[dstPos++] = destination[matchPos++];
                }
            }
        }

        return dstPos;
    }
}
