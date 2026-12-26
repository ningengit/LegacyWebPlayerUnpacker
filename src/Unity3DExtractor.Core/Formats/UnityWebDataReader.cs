using System.Text;
using Unity3DExtractor.Core.IO;

namespace Unity3DExtractor.Core.Formats;

public static class UnityWebDataReader
{
    public static UnityArchive Read(Stream stream, string? wrapperCompression = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        MemoryStream backingStream;
        if (stream is MemoryStream ms)
        {
            backingStream = new MemoryStream(ms.ToArray(), writable: false);
        }
        else
        {
            backingStream = new MemoryStream();
            stream.CopyTo(backingStream);
            backingStream.Position = 0;
        }

        bool ownershipTransferred = false;
        try
        {
            using var reader = new BigEndianReader(backingStream, isBigEndian: false, leaveOpen: true);
            string signature = reader.ReadNullTerminatedString(64);
            if (signature != "UnityWebData1.0")
            {
                throw new NotSupportedException($"Unsupported WebData signature: '{signature}'.");
            }

            int headLength = reader.ReadInt32();
            if (headLength < reader.Position || headLength > reader.Length)
            {
                throw new InvalidDataException($"Invalid UnityWebData header length: {headLength}.");
            }

            var rawNodes = new List<(long Offset, long Size, string Path)>();
            while (reader.Position < headLength)
            {
                int dataOffset = reader.ReadInt32();
                int dataLength = reader.ReadInt32();
                int pathLength = reader.ReadInt32();
                if (pathLength < 0 || reader.Position + pathLength > headLength)
                {
                    throw new InvalidDataException($"Invalid entry path length {pathLength} in UnityWebData.");
                }
                byte[] pathBytes = reader.ReadBytes(pathLength);
                string path = Encoding.UTF8.GetString(pathBytes);
                rawNodes.Add((dataOffset, dataLength, path));
            }

            var entries = new List<ArchiveEntry>(rawNodes.Count);
            for (int i = 0; i < rawNodes.Count; i++)
            {
                var node = rawNodes[i];
                EntryInspection inspection = EntryInspector.Inspect(backingStream, node.Offset, node.Size, 0u);
                entries.Add(new ArchiveEntry(i, node.Path, node.Offset, node.Size, 0u, inspection));
            }

            var header = new BundleHeader(
                Signature: signature,
                FormatVersion: 1,
                UnityVersion: string.Empty,
                UnityRevision: string.Empty,
                Size: backingStream.Length,
                Flags: 0,
                BlocksInfoCompression: UnityCompressionType.None,
                Blocks: [],
                ContainerKind: UnityContainerKind.UnityWebData,
                WrapperCompression: wrapperCompression);

            ownershipTransferred = true;
            return new UnityArchive(header, entries, backingStream);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                backingStream.Dispose();
            }
        }
    }
}
