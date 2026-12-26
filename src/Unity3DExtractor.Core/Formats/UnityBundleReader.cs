using Unity3DExtractor.Core.Compression;
using Unity3DExtractor.Core.IO;

namespace Unity3DExtractor.Core.Formats;

public static class UnityBundleReader
{
    private const long MaxMemoryStreamSize = 256L * 1024L * 1024L;

    public static UnityArchive Read(Stream stream, string? wrapperCompression = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new BigEndianReader(stream, isBigEndian: true, leaveOpen: true);
        string signature = reader.ReadNullTerminatedString(64);
        uint formatVersion = reader.ReadUInt32();
        string unityVersion = reader.ReadNullTerminatedString(64);
        string unityRevision = reader.ReadNullTerminatedString(64);

        return signature switch
        {
            "UnityWeb" or "UnityRaw" when formatVersion < 6 =>
                ReadLegacyBundle(reader, signature, formatVersion, unityVersion, unityRevision, wrapperCompression),
            "UnityFS" or "UnityWeb" or "UnityRaw" =>
                ReadUnityFsBundle(reader, signature, formatVersion, unityVersion, unityRevision, wrapperCompression),
            _ => throw new NotSupportedException($"Unsupported Unity bundle signature: '{signature}'.")
        };
    }

    private static UnityArchive ReadLegacyBundle(
        BigEndianReader reader,
        string signature,
        uint formatVersion,
        string unityVersion,
        string unityRevision,
        string? wrapperCompression)
    {
        if (formatVersion >= 4)
        {
            _ = reader.ReadBytes(16); // hash
            _ = reader.ReadUInt32();  // crc
        }

        _ = reader.ReadUInt32(); // minimumStreamedBytes
        uint headerSize = reader.ReadUInt32();
        _ = reader.ReadUInt32(); // numberOfLevelsToDownloadBeforeStreaming
        int levelCount = reader.ReadInt32();

        uint compressedSize = 0;
        uint uncompressedSize = 0;
        for (int i = 0; i < levelCount; i++)
        {
            uint levelComp = reader.ReadUInt32();
            uint levelUncomp = reader.ReadUInt32();
            if (i == levelCount - 1)
            {
                compressedSize = levelComp;
                uncompressedSize = levelUncomp;
            }
        }

        if (formatVersion >= 2)
        {
            _ = reader.ReadUInt32(); // completeFileSize
        }
        if (formatVersion >= 3)
        {
            _ = reader.ReadUInt32(); // fileInfoHeaderSize
        }

        if (headerSize > reader.Length)
        {
            throw new InvalidDataException($"Legacy bundle headerSize {headerSize} exceeds stream length {reader.Length}.");
        }
        reader.Position = headerSize;

        long available = reader.Length - reader.Position;
        long compressedLen = compressedSize > 0 ? Math.Min(compressedSize, available) : available;
        bool isCompressed = signature == "UnityWeb";
        UnityCompressionType compType = isCompressed ? UnityCompressionType.Lzma : UnityCompressionType.None;
        var blockInfo = new StorageBlockInfo(
            UncompressedSize: uncompressedSize,
            CompressedSize: (uint)Math.Min(compressedLen, uint.MaxValue),
            Flags: (StorageBlockFlags)compType,
            CompressionType: compType);

        Stream blocksStream = CreateBackingStream(uncompressedSize);
        bool ownershipTransferred = false;
        try
        {
            if (isCompressed)
            {
                LzmaDecoder.DecompressStreamWithHeader(reader.BaseStream, blocksStream, compressedLen);
            }
            else
            {
                BigEndianReader.CopyExact(reader.BaseStream, blocksStream, compressedLen);
            }

            blocksStream.Position = 0;
            using var dirReader = new BigEndianReader(blocksStream, isBigEndian: true, leaveOpen: true);
            int nodeCount = dirReader.ReadInt32();
            if (nodeCount < 0)
            {
                throw new InvalidDataException($"Invalid node count {nodeCount} in legacy bundle.");
            }

            var rawNodes = new (string Path, long Offset, long Size, uint Flags)[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                string path = dirReader.ReadNullTerminatedString();
                uint offset = dirReader.ReadUInt32();
                uint size = dirReader.ReadUInt32();
                rawNodes[i] = (path, offset, size, 0u);
            }

            var entries = new List<ArchiveEntry>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                var node = rawNodes[i];
                EntryInspection inspection = EntryInspector.Inspect(blocksStream, node.Offset, node.Size, node.Flags);
                entries.Add(new ArchiveEntry(i, node.Path, node.Offset, node.Size, node.Flags, inspection));
            }

            var header = new BundleHeader(
                Signature: signature,
                FormatVersion: formatVersion,
                UnityVersion: unityVersion,
                UnityRevision: unityRevision,
                Size: headerSize,
                Flags: 0,
                BlocksInfoCompression: UnityCompressionType.None,
                Blocks: [blockInfo],
                ContainerKind: isCompressed ? UnityContainerKind.LegacyUnityWeb : UnityContainerKind.LegacyUnityRaw,
                WrapperCompression: wrapperCompression);

            ownershipTransferred = true;
            return new UnityArchive(header, entries, blocksStream);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                blocksStream.Dispose();
            }
        }
    }

    private static UnityArchive ReadUnityFsBundle(
        BigEndianReader reader,
        string signature,
        uint formatVersion,
        string unityVersion,
        string unityRevision,
        string? wrapperCompression)
    {
        long size = reader.ReadInt64();
        uint compressedBlocksInfoSize = reader.ReadUInt32();
        uint uncompressedBlocksInfoSize = reader.ReadUInt32();
        var flags = (ArchiveFlags)reader.ReadUInt32();

        if (signature != "UnityFS")
        {
            _ = reader.ReadByte();
        }

        if (formatVersion >= 7)
        {
            reader.Align(16);
        }

        byte[] compressedBlocksInfo;
        if (flags.HasFlag(ArchiveFlags.BlocksInfoAtTheEnd))
        {
            long savedPos = reader.Position;
            long blocksInfoPos = reader.Length - compressedBlocksInfoSize;
            if (blocksInfoPos < 0)
            {
                throw new InvalidDataException($"BlocksInfoAtTheEnd offset {blocksInfoPos} is negative.");
            }
            reader.Position = blocksInfoPos;
            compressedBlocksInfo = reader.ReadBytes(checked((int)compressedBlocksInfoSize));
            reader.Position = savedPos;
        }
        else
        {
            compressedBlocksInfo = reader.ReadBytes(checked((int)compressedBlocksInfoSize));
        }

        if (flags.HasFlag(ArchiveFlags.BlockInfoNeedPaddingAtStart))
        {
            reader.Align(16);
        }

        var infoCompression = (UnityCompressionType)(flags & ArchiveFlags.CompressionTypeMask);
        byte[] uncompressedBlocksInfo = DecompressBlocksInfo(compressedBlocksInfo, uncompressedBlocksInfoSize, infoCompression);

        StorageBlockInfo[] blocks;
        (long Offset, long Size, uint Flags, string Path)[] rawNodes;
        using (var infoStream = new MemoryStream(uncompressedBlocksInfo, writable: false))
        using (var infoReader = new BigEndianReader(infoStream, isBigEndian: true, leaveOpen: true))
        {
            _ = infoReader.ReadBytes(16); // uncompressedDataHash
            int blockCount = infoReader.ReadInt32();
            if (blockCount < 0)
            {
                throw new InvalidDataException($"Invalid block count {blockCount}.");
            }

            blocks = new StorageBlockInfo[blockCount];
            for (int i = 0; i < blockCount; i++)
            {
                uint bu = infoReader.ReadUInt32();
                uint bc = infoReader.ReadUInt32();
                var bf = (StorageBlockFlags)infoReader.ReadUInt16();
                var bComp = (UnityCompressionType)(bf & StorageBlockFlags.CompressionTypeMask);
                blocks[i] = new StorageBlockInfo(bu, bc, bf, bComp);
            }

            int nodeCount = infoReader.ReadInt32();
            if (nodeCount < 0)
            {
                throw new InvalidDataException($"Invalid node count {nodeCount}.");
            }

            rawNodes = new (long Offset, long Size, uint Flags, string Path)[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                long offset = infoReader.ReadInt64();
                long nodeSize = infoReader.ReadInt64();
                uint nodeFlags = infoReader.ReadUInt32();
                string path = infoReader.ReadNullTerminatedString();
                rawNodes[i] = (offset, nodeSize, nodeFlags, path);
            }
        }

        long totalUncompressed = 0;
        foreach (StorageBlockInfo block in blocks)
        {
            totalUncompressed += block.UncompressedSize;
        }

        Stream blocksStream = CreateBackingStream(totalUncompressed);
        bool ownershipTransferred = false;
        try
        {
            foreach (StorageBlockInfo block in blocks)
            {
                switch (block.CompressionType)
                {
                    case UnityCompressionType.None:
                        BigEndianReader.CopyExact(reader.BaseStream, blocksStream, block.CompressedSize);
                        break;
                    case UnityCompressionType.Lzma:
                        LzmaDecoder.DecompressRaw(reader.BaseStream, blocksStream, block.CompressedSize, block.UncompressedSize);
                        break;
                    case UnityCompressionType.Lz4:
                    case UnityCompressionType.Lz4HC:
                        byte[] comp = reader.ReadBytes(checked((int)block.CompressedSize));
                        byte[] uncomp = Lz4Decoder.DecodeBlock(comp, checked((int)block.UncompressedSize));
                        blocksStream.Write(uncomp, 0, uncomp.Length);
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported UnityFS storage block compression type: {block.CompressionType}.");
                }
            }

            var entries = new List<ArchiveEntry>(rawNodes.Length);
            for (int i = 0; i < rawNodes.Length; i++)
            {
                var node = rawNodes[i];
                EntryInspection inspection = EntryInspector.Inspect(blocksStream, node.Offset, node.Size, node.Flags);
                entries.Add(new ArchiveEntry(i, node.Path, node.Offset, node.Size, node.Flags, inspection));
            }

            blocksStream.Position = 0;

            var header = new BundleHeader(
                Signature: signature,
                FormatVersion: formatVersion,
                UnityVersion: unityVersion,
                UnityRevision: unityRevision,
                Size: size,
                Flags: flags,
                BlocksInfoCompression: infoCompression,
                Blocks: blocks,
                ContainerKind: UnityContainerKind.UnityFs,
                WrapperCompression: wrapperCompression);

            ownershipTransferred = true;
            return new UnityArchive(header, entries, blocksStream);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                blocksStream.Dispose();
            }
        }
    }

    private static byte[] DecompressBlocksInfo(byte[] compressed, uint uncompressedSize, UnityCompressionType compression)
    {
        return compression switch
        {
            UnityCompressionType.None => compressed,
            UnityCompressionType.Lzma => DecompressBlocksInfoLzma(compressed, uncompressedSize),
            UnityCompressionType.Lz4 or UnityCompressionType.Lz4HC => Lz4Decoder.DecodeBlock(compressed, checked((int)uncompressedSize)),
            _ => throw new NotSupportedException($"Unsupported blocksInfo compression type: {compression}.")
        };
    }

    private static byte[] DecompressBlocksInfoLzma(byte[] compressed, uint uncompressedSize)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var output = new MemoryStream(checked((int)uncompressedSize));
        LzmaDecoder.DecompressRaw(input, output, compressed.Length, uncompressedSize);
        return output.ToArray();
    }

    private static Stream CreateBackingStream(long estimatedSize)
    {
        if (estimatedSize <= MaxMemoryStreamSize)
        {
            int capacity = estimatedSize > 0 ? (int)estimatedSize : 0;
            return new MemoryStream(capacity);
        }

        string tempPath = Path.Combine(Path.GetTempPath(), $"unity3dextract_{Guid.NewGuid():N}.tmp");
        return new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
    }
}
