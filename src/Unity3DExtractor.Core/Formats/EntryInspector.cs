using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Unity3DExtractor.Core.Formats;

public static class EntryInspector
{
    public static EntryInspection Inspect(Stream backingStream, long offset, long size, uint nodeFlags)
    {
        ArgumentNullException.ThrowIfNull(backingStream);

        if (offset < 0 || size < 0 || offset + size > backingStream.Length)
        {
            return new EntryInspection(EntryKind.ResourceOrData, "Out-of-bounds entry");
        }

        long savedPos = backingStream.Position;
        try
        {
            if (size >= 2)
            {
                backingStream.Position = offset;
                int peekLen = (int)Math.Min(size, 64);
                Span<byte> head = stackalloc byte[peekLen];
                backingStream.ReadExactly(head);

                // PE / .NET Assembly check
                if (size >= 64 && head[0] == 0x4D && head[1] == 0x5A)
                {
                    var peInspection = TryInspectPE(backingStream, offset, size);
                    if (peInspection is not null)
                    {
                        return peInspection;
                    }
                }

                // Nested Unity Bundle / WebData check
                string sig = ReadAsciiNullTerminated(head, 20);
                if (sig is "UnityWeb" or "UnityRaw" or "UnityFS")
                {
                    return new EntryInspection(EntryKind.UnityBundle, $"Unity Bundle ({sig})");
                }
                if (sig == "UnityWebData1.0")
                {
                    return new EntryInspection(EntryKind.UnityWebData, "Unity WebData (UnityWebData1.0)");
                }

                // Unity SerializedFile check
                var serialized = TryInspectSerializedFile(backingStream, offset, size, head, nodeFlags);
                if (serialized is not null)
                {
                    string versionPart = string.IsNullOrEmpty(serialized.UnityVersion)
                        ? string.Empty
                        : $" ({serialized.UnityVersion})";
                    return new EntryInspection(
                        EntryKind.UnitySerializedFile,
                        $"SerializedFile v{serialized.FormatVersion}{versionPart}",
                        SerializedFile: serialized);
                }
            }

            return new EntryInspection(
                EntryKind.ResourceOrData,
                (nodeFlags & 0x4) != 0 ? "Serialized/Resource data" : "Raw data");
        }
        finally
        {
            backingStream.Position = savedPos;
        }
    }

    private static EntryInspection? TryInspectPE(Stream backingStream, long offset, long size)
    {
        try
        {
            using var slice = new BoundedReadOnlyStream(backingStream, offset, size);
            using var peReader = new PEReader(slice, PEStreamOptions.LeaveOpen);

            bool is64Bit = peReader.PEHeaders.PEHeader?.Magic == PEMagic.PE32Plus;
            if (peReader.HasMetadata)
            {
                MetadataReader md = peReader.GetMetadataReader();
                string metaVersion = md.MetadataVersion;
                int typeCount = md.TypeDefinitions.Count;

                string assemblyName;
                string version;
                if (md.IsAssembly)
                {
                    AssemblyDefinition asm = md.GetAssemblyDefinition();
                    assemblyName = md.GetString(asm.Name);
                    version = asm.Version.ToString();
                }
                else
                {
                    assemblyName = md.GetString(md.GetModuleDefinition().Name);
                    version = "0.0.0.0";
                }

                var dotnet = new DotNetAssemblyMetadata(assemblyName, version, metaVersion, typeCount, is64Bit);
                return new EntryInspection(
                    EntryKind.DotNetAssembly,
                    $"{assemblyName} v{version} ({metaVersion}, {typeCount} types)",
                    DotNet: dotnet);
            }

            string arch = peReader.PEHeaders.CoffHeader.Machine.ToString();
            return new EntryInspection(EntryKind.NativePE, $"Native PE ({arch})");
        }
        catch (BadImageFormatException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static SerializedFileMetadata? TryInspectSerializedFile(
        Stream backingStream,
        long offset,
        long size,
        ReadOnlySpan<byte> head,
        uint nodeFlags)
    {
        if (size < 20 || head.Length < 20)
        {
            return null;
        }

        uint metadataSize = BinaryPrimitives.ReadUInt32BigEndian(head[0..4]);
        long fileSize = BinaryPrimitives.ReadUInt32BigEndian(head[4..8]);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(head[8..12]);
        long dataOffset = BinaryPrimitives.ReadUInt32BigEndian(head[12..16]);
        bool isBigEndian = head[16] != 0;

        int unityVersionOffset = 20;
        if (version >= 22)
        {
            if (size < 48 || head.Length < 48)
            {
                return null;
            }
            metadataSize = BinaryPrimitives.ReadUInt32BigEndian(head[20..24]);
            fileSize = BinaryPrimitives.ReadInt64BigEndian(head[24..32]);
            dataOffset = BinaryPrimitives.ReadInt64BigEndian(head[32..40]);
            unityVersionOffset = 48;
        }

        bool looksValid = fileSize == size && dataOffset <= size && version >= 5 && version <= 30 && metadataSize <= size;
        if (!looksValid)
        {
            if ((nodeFlags & 0x4) != 0 && fileSize == size && dataOffset <= size)
            {
                return new SerializedFileMetadata(version, null, fileSize, dataOffset, isBigEndian);
            }
            return null;
        }

        string? unityVersion = null;
        if (version >= 7 && unityVersionOffset < size)
        {
            backingStream.Position = offset + unityVersionOffset;
            int maxLen = (int)Math.Min(64, size - unityVersionOffset);
            Span<byte> verBuf = stackalloc byte[maxLen];
            backingStream.ReadExactly(verBuf);
            string candidate = ReadAsciiNullTerminated(verBuf, maxLen);
            if (candidate.Length > 0 && candidate.All(static c => c is >= ' ' and <= '~'))
            {
                unityVersion = candidate;
            }
        }

        return new SerializedFileMetadata(version, unityVersion, fileSize, dataOffset, isBigEndian);
    }

    private static string ReadAsciiNullTerminated(ReadOnlySpan<byte> bytes, int maxLength)
    {
        int len = Math.Min(bytes.Length, maxLength);
        int end = bytes[..len].IndexOf((byte)0);
        if (end < 0)
        {
            end = len;
        }
        return Encoding.UTF8.GetString(bytes[..end]);
    }
}
