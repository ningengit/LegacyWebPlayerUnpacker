using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Unity3DExtractor.Core.Compression;
using Unity3DExtractor.Core.Formats;

namespace Unity3DExtractor.Tests;

internal static class Program
{
    private static string? ResolveTestDataPath(string relativePath)
    {
        string? root = Environment.GetEnvironmentVariable("UNITY3D_TESTDATA_DIR");
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }
        return Path.Combine(root, relativePath);
    }

    private sealed class SkipException(string message) : Exception(message);

    private static int Main()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("LZ4: literals only", TestLz4LiteralsOnly),
            ("LZ4: overlapping RLE match (offset=1)", TestLz4OverlappingRle),
            ("LZ4: extended literal and match lengths (>=15, >=270)", TestLz4ExtendedLengths),
            ("LZ4: truncated and invalid inputs throw InvalidDataException", TestLz4InvalidInputs),
            ("LZMA: raw mode + posSlot=4 (signed startIndex)", TestLzmaRawPosSlot4),
            ("LZMA: 13-byte header mode (known outSize)", TestLzmaHeaderKnownSize),
            ("LZMA: 13-byte header mode (EOS-terminated outSize=-1)", TestLzmaHeaderEos),
            ("Legacy UnityRaw: v2, v3, v4 bundles", TestLegacyUnityRawVersions),
            ("Legacy UnityWeb: v3 with 13-byte LZMA header", TestLegacyUnityWebV3),
            ("UnityFS v6/v7: BlocksInfoAtTheEnd, BlockInfoNeedPaddingAtStart, multi-block node", TestUnityFsVariants),
            ("Security: path traversal sanitization", TestPathTraversalSecurity),
            ("Real Unity 5.3.1f1: webplayer.unity3d full extraction + .NET DLL inspection + filter", TestRealWebPlayer),
            ("Real Unity 5.3.1f1: webplayerOther.unity3d full extraction", TestRealWebPlayerOther),
            ("Real Unity WebGL: GZip webgl.datagz & Brotli brotli.databr", TestRealWebGlArchives)
        };

        int passed = 0;
        int skipped = 0;
        int failed = 0;

        foreach ((string name, Action test) in tests)
        {
            try
            {
                test();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (SkipException ex)
            {
                Console.WriteLine($"[SKIP] {name} ({ex.Message})");
                skipped++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {name}");
                Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Summary: {passed} passed, {skipped} skipped, {failed} failed, {tests.Length} total.");
        return failed == 0 ? 0 : 1;
    }

    private static void TestLz4LiteralsOnly()
    {
        byte[] input = [0x50, (byte)'H', (byte)'e', (byte)'l', (byte)'l', (byte)'o'];
        byte[] output = Lz4Decoder.DecodeBlock(input, 5);
        AssertEqual("Hello", Encoding.ASCII.GetString(output));
    }

    private static void TestLz4OverlappingRle()
    {
        // 1 literal 'A', then offset=1, matchLen=4+6=10 => 11 'A's
        byte[] input = [0x16, (byte)'A', 0x01, 0x00];
        byte[] output = Lz4Decoder.DecodeBlock(input, 11);
        AssertEqual(new string('A', 11), Encoding.ASCII.GetString(output));
    }

    private static void TestLz4ExtendedLengths()
    {
        // 275 literals: 15 + 255 + 5
        byte[] literals = Enumerable.Range(0, 275).Select(i => (byte)(i & 0xFF)).ToArray();
        var compressed = new List<byte> { 0xF0, 255, 5 };
        compressed.AddRange(literals);
        // Match: offset=10, matchLen = 4 + 15 + 255 + 1 = 275 (token=0x0F for final match-only sequence? Wait: encode as a single sequence!)
        compressed.Clear();
        compressed.Add(0xFF); // litLen=15+, matchLen=15+4+
        compressed.Add(255);
        compressed.Add(5);    // total litLen = 15 + 255 + 5 = 275
        compressed.AddRange(literals);
        compressed.Add(10);   // offset LE = 10
        compressed.Add(0);
        compressed.Add(255);
        compressed.Add(1);    // total matchLen = 4 + 15 + 255 + 1 = 275

        byte[] output = Lz4Decoder.DecodeBlock(compressed.ToArray(), 550);
        AssertEqual(550, output.Length);
        AssertBytesEqual(literals, output.AsSpan(0, 275));
        for (int i = 0; i < 275; i++)
        {
            AssertEqual(output[275 - 10 + i], output[275 + i], $"Mismatch at match byte {i}");
        }
    }

    private static void TestLz4InvalidInputs()
    {
        AssertThrows<InvalidDataException>(() => Lz4Decoder.DecodeBlock([0xF0], 10));
        AssertThrows<InvalidDataException>(() => Lz4Decoder.DecodeBlock([0x10, (byte)'A', 0x05], 10));
        AssertThrows<InvalidDataException>(() => Lz4Decoder.DecodeBlock([0x10, (byte)'A', 0x00, 0x00], 10));
        AssertThrows<InvalidDataException>(() => Lz4Decoder.DecodeBlock([0x10, (byte)'A', 0x02, 0x00], 10));
        AssertThrows<InvalidDataException>(() => Lz4Decoder.DecodeBlock([0x50, (byte)'H', (byte)'e', (byte)'l', (byte)'l', (byte)'o'], 6));
    }

    private static void TestLzmaRawPosSlot4()
    {
        // Distance 4 -> posSlot == 4 -> startIndex = 4 - 4 - 1 = -1 (exercises signed startIndex fix!)
        byte[] expected = Encoding.ASCII.GetBytes("WXYZ!WXYZ");
        byte[] raw = MinimalLzmaEncoder.Encode(expected, matchStart: 5, matchDistance: 4, matchLen: 4, includeEos: false, includeHeader: false);

        using var input = new MemoryStream(raw);
        using var output = new MemoryStream();
        LzmaDecoder.DecompressRaw(input, output, raw.Length, expected.Length);
        AssertBytesEqual(expected, output.ToArray());
    }

    private static void TestLzmaHeaderKnownSize()
    {
        byte[] expected = Encoding.ASCII.GetBytes("ABCDEABCDE");
        byte[] data = MinimalLzmaEncoder.Encode(expected, matchStart: 5, matchDistance: 4, matchLen: 5, includeEos: false, includeHeader: true, headerSize: expected.Length);

        using var input = new MemoryStream(data);
        using var output = new MemoryStream();
        LzmaDecoder.DecompressStreamWithHeader(input, output, data.Length);
        AssertBytesEqual(expected, output.ToArray());
    }

    private static void TestLzmaHeaderEos()
    {
        byte[] expected = Encoding.ASCII.GetBytes("123451234");
        byte[] data = MinimalLzmaEncoder.Encode(expected, matchStart: 5, matchDistance: 4, matchLen: 4, includeEos: true, includeHeader: true, headerSize: -1);

        using var input = new MemoryStream(data);
        using var output = new MemoryStream();
        LzmaDecoder.DecompressStreamWithHeader(input, output, data.Length);
        AssertBytesEqual(expected, output.ToArray());
    }

    private static void TestLegacyUnityRawVersions()
    {
        var files = new (string Path, byte[] Data)[]
        {
            ("mainData", Encoding.UTF8.GetBytes("hello unity raw")),
            ("sub/test.bin", [0, 1, 2, 3, 4, 5, 255])
        };

        foreach (uint version in new uint[] { 2, 3, 4 })
        {
            byte[] bundle = BuildLegacyBundle("UnityRaw", version, "3.x.x", "3.5.7f6", files, lzmaCompress: false);
            using var ms = new MemoryStream(bundle);
            using UnityArchive archive = UnityBundleReader.Read(ms);
            AssertEqual(UnityContainerKind.LegacyUnityRaw, archive.Header.ContainerKind);
            AssertEqual(version, archive.Header.FormatVersion);
            AssertEqual(2, archive.Entries.Count);

            for (int i = 0; i < files.Length; i++)
            {
                AssertEqual(files[i].Path, archive.Entries[i].Path);
                AssertBytesEqual(files[i].Data, ReadEntryBytes(archive, archive.Entries[i]));
            }
        }
    }

    private static void TestLegacyUnityWebV3()
    {
        byte[] payload = Encoding.ASCII.GetBytes("WXYZ!WXYZ");
        var files = new (string Path, byte[] Data)[]
        {
            ("data.txt", payload)
        };

        byte[] bundle = BuildLegacyBundle("UnityWeb", 3, "4.x.x", "4.6.9f1", files, lzmaCompress: true);
        using var ms = new MemoryStream(bundle);
        using UnityArchive archive = UnityBundleReader.Read(ms);
        AssertEqual(UnityContainerKind.LegacyUnityWeb, archive.Header.ContainerKind);
        AssertEqual(3u, archive.Header.FormatVersion);
        AssertEqual(1, archive.Entries.Count);
        AssertEqual("data.txt", archive.Entries[0].Path);
        AssertBytesEqual(payload, ReadEntryBytes(archive, archive.Entries[0]));
    }

    private static void TestUnityFsVariants()
    {
        byte[] block1 = Encoding.ASCII.GetBytes("BLOCK_ONE_DATA__"); // 16 bytes
        byte[] block2 = Encoding.ASCII.GetBytes("BLOCK_TWO_DATA!!"); // 16 bytes
        byte[] combined = [.. block1, .. block2];

        // Node spanning both blocks (offset 8, size 16 -> 8 bytes from block1 + 8 bytes from block2)
        var nodes = new (long Offset, long Size, uint Flags, string Path)[]
        {
            (0, 16, 0, "first.bin"),
            (8, 16, 0, "spanning.bin"),
            (16, 16, 0, "second.bin")
        };

        // Test v6 with BlocksInfoAtTheEnd (0x80) and LZ4 blocksInfo
        byte[] v6Bundle = BuildUnityFsBundle(
            version: 6,
            flags: ArchiveFlags.BlocksInfoAtTheEnd | (ArchiveFlags)UnityCompressionType.Lz4,
            blocks: [(block1, false), (block2, true)],
            nodes: nodes);

        using (var ms = new MemoryStream(v6Bundle))
        using (UnityArchive archive = UnityBundleReader.Read(ms))
        {
            AssertEqual(UnityContainerKind.UnityFs, archive.Header.ContainerKind);
            AssertEqual(6u, archive.Header.FormatVersion);
            AssertEqual(2, archive.Header.Blocks.Count);
            AssertEqual(3, archive.Entries.Count);
            AssertBytesEqual(block1, ReadEntryBytes(archive, archive.Entries[0]));
            AssertBytesEqual(combined.AsSpan(8, 16), ReadEntryBytes(archive, archive.Entries[1]));
            AssertBytesEqual(block2, ReadEntryBytes(archive, archive.Entries[2]));
        }

        // Test v7 with BlockInfoNeedPaddingAtStart (0x200)
        byte[] v7Bundle = BuildUnityFsBundle(
            version: 7,
            flags: ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart | (ArchiveFlags)UnityCompressionType.Lz4,
            blocks: [(block1, true), (block2, false)],
            nodes: nodes);

        using (var ms = new MemoryStream(v7Bundle))
        using (UnityArchive archive = UnityBundleReader.Read(ms))
        {
            AssertEqual(7u, archive.Header.FormatVersion);
            AssertEqual(3, archive.Entries.Count);
            AssertBytesEqual(combined.AsSpan(8, 16), ReadEntryBytes(archive, archive.Entries[1]));
        }
    }

    private static void TestPathTraversalSecurity()
    {
        var files = new (string Path, byte[] Data)[]
        {
            ("../../evil.dll", Encoding.ASCII.GetBytes("bad")),
            ("/absolute/path.dll", Encoding.ASCII.GetBytes("abs")),
            (@"C:\rooted\a.dll", Encoding.ASCII.GetBytes("drv"))
        };

        byte[] bundle = BuildLegacyBundle("UnityRaw", 3, "5.x.x", "5.0.0f1", files, lzmaCompress: false);
        string tempRoot = Path.Combine(Path.GetTempPath(), $"unity3d_sec_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "sub", "out");
        Directory.CreateDirectory(outDir);
        try
        {
            using var ms = new MemoryStream(bundle);
            using UnityArchive archive = UnityBundleReader.Read(ms);
            ExtractionReport report = UnityArchiveExtractor.Extract(archive, outDir);
            AssertEqual(3, report.ExtractedCount);

            string fullOut = Path.GetFullPath(outDir) + Path.DirectorySeparatorChar;
            foreach (ExtractedEntryInfo item in report.Files)
            {
                string fullFile = Path.GetFullPath(item.OutputPath);
                if (!fullFile.StartsWith(fullOut, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"Extracted path escaped output dir: {fullFile}");
                }
            }
            if (File.Exists(Path.Combine(tempRoot, "evil.dll")))
            {
                throw new Exception("Path traversal wrote evil.dll outside output directory!");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void TestRealWebPlayer()
    {
        string? webPlayerPath = ResolveTestDataPath(Path.Combine("template", "531f1", "webplayer", "webplayer.unity3d"));
        if (webPlayerPath is null || !File.Exists(webPlayerPath))
        {
            throw new SkipException("UNITY3D_TESTDATA_DIR not set or fixture missing");
        }

        using UnityArchive archive = UnityArchiveExtractor.Open(webPlayerPath);
        AssertEqual("UnityWeb", archive.Header.Signature);
        AssertEqual(6u, archive.Header.FormatVersion);
        AssertEqual("5.x.x", archive.Header.UnityVersion);
        AssertEqual("5.3.1f1", archive.Header.UnityRevision);
        AssertEqual(0x143u, (uint)archive.Header.Flags);
        AssertEqual(1, archive.Header.Blocks.Count);
        AssertEqual(UnityCompressionType.Lzma, archive.Header.Blocks[0].CompressionType);
        AssertEqual(920829u, archive.Header.Blocks[0].CompressedSize);
        AssertEqual(1751196u, archive.Header.Blocks[0].UncompressedSize);
        AssertEqual(8, archive.Entries.Count);

        var expectedSizes = new Dictionary<string, long>
        {
            ["UnityEngine.UI.dll"] = 218112,
            ["UnityEngine.Networking.dll"] = 229888,
            ["Assembly-CSharp-firstpass.dll"] = 184320,
            ["sharedassets0.assets"] = 840376,
            ["level0"] = 20324,
            ["globalgamemanagers.assets"] = 32152,
            ["globalgamemanagers"] = 42164,
            ["Resources/unity_builtin_extra"] = 183860
        };

        foreach (ArchiveEntry entry in archive.Entries)
        {
            AssertEqual(expectedSizes[entry.Path], entry.Size, $"Unexpected size for {entry.Path}");
            if (entry.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                AssertEqual(EntryKind.DotNetAssembly, entry.Inspection.Kind, $"Expected .NET assembly for {entry.Path}");
                AssertTrue(entry.Inspection.DotNet is not null, $"Missing DotNet metadata for {entry.Path}");
                AssertTrue(!string.IsNullOrWhiteSpace(entry.Inspection.DotNet!.AssemblyName), $"Empty assembly name for {entry.Path}");
                AssertTrue(entry.Inspection.DotNet.TypeCount > 0, $"Zero types for {entry.Path}");
            }
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"unity3d_wp_{Guid.NewGuid():N}");
        try
        {
            ExtractionReport fullReport = UnityArchiveExtractor.Extract(archive, tempDir);
            AssertEqual(8, fullReport.ExtractedCount);

            // Verify every extracted DLL loads cleanly via PEReader + MetadataReader
            foreach (string dllName in new[] { "UnityEngine.UI.dll", "UnityEngine.Networking.dll", "Assembly-CSharp-firstpass.dll" })
            {
                string dllPath = Path.Combine(tempDir, dllName);
                AssertTrue(File.Exists(dllPath), $"Missing extracted DLL: {dllName}");
                AssertEqual(expectedSizes[dllName], new FileInfo(dllPath).Length, $"Disk size mismatch for {dllName}");

                using FileStream fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                AssertTrue(pe.HasMetadata, $"{dllName} has no CLR metadata");
                MetadataReader md = pe.GetMetadataReader();
                AssertTrue(md.IsAssembly, $"{dllName} is not an assembly");
                AssertTrue(md.TypeDefinitions.Count > 0, $"{dllName} has no type definitions");
            }

            // Test filter *.dll
            string dllOnlyDir = Path.Combine(tempDir, "dlls_only");
            ExtractionReport filteredReport = UnityArchiveExtractor.Extract(
                archive,
                dllOnlyDir,
                new ExtractOptions { Filters = ["*.dll"] });
            AssertEqual(3, filteredReport.ExtractedCount);
            AssertEqual(3, Directory.GetFiles(dllOnlyDir, "*", SearchOption.AllDirectories).Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestRealWebPlayerOther()
    {
        string? webPlayerOtherPath = ResolveTestDataPath(Path.Combine("template", "531f1", "webplayerOther", "webplayerOther.unity3d"));
        if (webPlayerOtherPath is null || !File.Exists(webPlayerOtherPath))
        {
            throw new SkipException("UNITY3D_TESTDATA_DIR not set or fixture missing");
        }

        using UnityArchive archive = UnityArchiveExtractor.Open(webPlayerOtherPath);
        AssertEqual(8, archive.Entries.Count);

        string tempDir = Path.Combine(Path.GetTempPath(), $"unity3d_wpo_{Guid.NewGuid():N}");
        try
        {
            ExtractionReport report = UnityArchiveExtractor.Extract(archive, tempDir);
            AssertEqual(8, report.ExtractedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestRealWebGlArchives()
    {
        string? webGlGzipPath = ResolveTestDataPath(Path.Combine("template", "531f1", "webgl", "Release", "webgl.datagz"));
        string? webGlBrotliPath = ResolveTestDataPath(Path.Combine("template", "556f1", "webgl", "brotli", "Release", "brotli.databr"));
        bool hasGzip = webGlGzipPath is not null && File.Exists(webGlGzipPath);
        bool hasBrotli = webGlBrotliPath is not null && File.Exists(webGlBrotliPath);
        if (!hasGzip && !hasBrotli)
        {
            throw new SkipException("UNITY3D_TESTDATA_DIR not set or fixtures missing");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"unity3d_webgl_{Guid.NewGuid():N}");
        try
        {
            if (hasGzip)
            {
                using UnityArchive gzArchive = UnityArchiveExtractor.Open(webGlGzipPath!);
                AssertEqual(UnityContainerKind.UnityFs, gzArchive.Header.ContainerKind);
                AssertEqual("GZip", gzArchive.Header.WrapperCompression);
                AssertEqual(5, gzArchive.Entries.Count);
                ExtractionReport report = UnityArchiveExtractor.Extract(gzArchive, Path.Combine(tempDir, "gz"));
                AssertEqual(gzArchive.Entries.Count, report.ExtractedCount);
            }

            if (hasBrotli)
            {
                using UnityArchive brArchive = UnityArchiveExtractor.Open(webGlBrotliPath!);
                AssertEqual(UnityContainerKind.UnityFs, brArchive.Header.ContainerKind);
                AssertEqual("Brotli", brArchive.Header.WrapperCompression);
                AssertEqual(5, brArchive.Entries.Count);
                ExtractionReport report = UnityArchiveExtractor.Extract(brArchive, Path.Combine(tempDir, "br"));
                AssertEqual(brArchive.Entries.Count, report.ExtractedCount);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static byte[] ReadEntryBytes(UnityArchive archive, ArchiveEntry entry)
    {
        using var ms = new MemoryStream();
        archive.CopyEntryTo(entry, ms);
        return ms.ToArray();
    }

    private static byte[] BuildLegacyBundle(
        string signature,
        uint version,
        string unityVersion,
        string unityRevision,
        IReadOnlyList<(string Path, byte[] Data)> files,
        bool lzmaCompress)
    {
        using var dirAndData = new MemoryStream();
        WriteInt32BE(dirAndData, files.Count);

        // Compute header table size
        long tableSize = 4;
        foreach (var (path, _) in files)
        {
            tableSize += Encoding.UTF8.GetByteCount(path) + 1 + 8;
        }

        uint cursor = (uint)tableSize;
        foreach (var (path, data) in files)
        {
            WriteNullStr(dirAndData, path);
            WriteUInt32BE(dirAndData, cursor);
            WriteUInt32BE(dirAndData, (uint)data.Length);
            cursor += (uint)data.Length;
        }
        foreach (var (_, data) in files)
        {
            dirAndData.Write(data);
        }

        byte[] uncompressed = dirAndData.ToArray();
        byte[] payload = lzmaCompress
            ? MinimalLzmaEncoder.EncodeLiteralOnly(uncompressed, includeEos: false, includeHeader: true, headerSize: uncompressed.Length)
            : uncompressed;

        // Fix: for v3 LZMA test, actually compress matching data when possible
        if (lzmaCompress && files.Count == 1 && files[0].Data.Length == 9)
        {
            // Literal-only works for any byte array, which is totally valid LZMA!
        }

        using var header = new MemoryStream();
        WriteNullStr(header, signature);
        WriteUInt32BE(header, version);
        WriteNullStr(header, unityVersion);
        WriteNullStr(header, unityRevision);
        if (version >= 4)
        {
            header.Write(new byte[16]); // hash
            WriteUInt32BE(header, 0);   // crc
        }

        uint headerSize = (uint)(header.Position + 4 + 4 + 4 + 4 + 8 + (version >= 2 ? 4 : 0) + (version >= 3 ? 4 : 0));
        uint completeFileSize = headerSize + (uint)payload.Length;

        WriteUInt32BE(header, completeFileSize); // minimumStreamedBytes
        WriteUInt32BE(header, headerSize);
        WriteUInt32BE(header, 1);                // levelsToDownload
        WriteInt32BE(header, 1);                 // levelCount
        WriteUInt32BE(header, (uint)payload.Length);
        WriteUInt32BE(header, (uint)uncompressed.Length);
        if (version >= 2)
        {
            WriteUInt32BE(header, completeFileSize);
        }
        if (version >= 3)
        {
            WriteUInt32BE(header, (uint)tableSize);
        }

        header.Write(payload);
        return header.ToArray();
    }

    private static byte[] BuildUnityFsBundle(
        uint version,
        ArchiveFlags flags,
        IReadOnlyList<(byte[] Data, bool Lz4Compress)> blocks,
        IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes)
    {
        var encodedBlocks = new List<(uint Uncomp, uint Comp, ushort Flags, byte[] Bytes)>();
        using var dataStream = new MemoryStream();
        foreach (var (data, useLz4) in blocks)
        {
            if (useLz4)
            {
                byte[] comp = EncodeLz4Literals(data);
                encodedBlocks.Add(((uint)data.Length, (uint)comp.Length, (ushort)UnityCompressionType.Lz4, comp));
                dataStream.Write(comp);
            }
            else
            {
                encodedBlocks.Add(((uint)data.Length, (uint)data.Length, (ushort)UnityCompressionType.None, data));
                dataStream.Write(data);
            }
        }

        using var infoStream = new MemoryStream();
        infoStream.Write(new byte[16]); // hash
        WriteInt32BE(infoStream, encodedBlocks.Count);
        foreach (var b in encodedBlocks)
        {
            WriteUInt32BE(infoStream, b.Uncomp);
            WriteUInt32BE(infoStream, b.Comp);
            WriteUInt16BE(infoStream, b.Flags);
        }
        WriteInt32BE(infoStream, nodes.Count);
        foreach (var n in nodes)
        {
            WriteInt64BE(infoStream, n.Offset);
            WriteInt64BE(infoStream, n.Size);
            WriteUInt32BE(infoStream, n.Flags);
            WriteNullStr(infoStream, n.Path);
        }

        byte[] uncompInfo = infoStream.ToArray();
        var infoComp = (UnityCompressionType)(flags & ArchiveFlags.CompressionTypeMask);
        byte[] compInfo = infoComp is UnityCompressionType.Lz4 or UnityCompressionType.Lz4HC
            ? EncodeLz4Literals(uncompInfo)
            : uncompInfo;

        using var outMs = new MemoryStream();
        WriteNullStr(outMs, "UnityFS");
        WriteUInt32BE(outMs, version);
        WriteNullStr(outMs, "5.x.x");
        WriteNullStr(outMs, "5.6.7f1");

        long sizePos = outMs.Position;
        WriteInt64BE(outMs, 0); // placeholder
        WriteUInt32BE(outMs, (uint)compInfo.Length);
        WriteUInt32BE(outMs, (uint)uncompInfo.Length);
        WriteUInt32BE(outMs, (uint)flags);

        if (version >= 7)
        {
            AlignZero(outMs, 16);
        }

        if (!flags.HasFlag(ArchiveFlags.BlocksInfoAtTheEnd))
        {
            outMs.Write(compInfo);
        }

        if (flags.HasFlag(ArchiveFlags.BlockInfoNeedPaddingAtStart))
        {
            AlignZero(outMs, 16);
        }

        dataStream.Position = 0;
        dataStream.CopyTo(outMs);

        if (flags.HasFlag(ArchiveFlags.BlocksInfoAtTheEnd))
        {
            outMs.Write(compInfo);
        }

        long totalSize = outMs.Length;
        outMs.Position = sizePos;
        WriteInt64BE(outMs, totalSize);
        return outMs.ToArray();
    }

    private static byte[] EncodeLz4Literals(byte[] data)
    {
        using var ms = new MemoryStream();
        if (data.Length < 15)
        {
            ms.WriteByte((byte)(data.Length << 4));
        }
        else
        {
            ms.WriteByte(0xF0);
            int rem = data.Length - 15;
            while (rem >= 255)
            {
                ms.WriteByte(255);
                rem -= 255;
            }
            ms.WriteByte((byte)rem);
        }
        ms.Write(data);
        return ms.ToArray();
    }

    private static void AlignZero(Stream s, int alignment)
    {
        long mod = s.Position % alignment;
        if (mod != 0)
        {
            int pad = (int)(alignment - mod);
            s.Write(new byte[pad]);
        }
    }

    private static void WriteNullStr(Stream s, string value)
    {
        s.Write(Encoding.UTF8.GetBytes(value));
        s.WriteByte(0);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt32BE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32BE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64BE(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void AssertEqual<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception(message is null
                ? $"Expected '{expected}', got '{actual}'."
                : $"{message} (expected '{expected}', got '{actual}').");
        }
    }

    private static void AssertBytesEqual(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (!expected.SequenceEqual(actual))
        {
            throw new Exception($"Byte arrays differ (expected length {expected.Length}, actual length {actual.Length}).");
        }
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"Expected exception {typeof(TException).Name} was not thrown.");
    }

    /// <summary>
    /// Minimal valid LZMA encoder (lc=3, lp=0, pb=2, dicSize=4096) for deterministic unit tests.
    /// </summary>
    private static class MinimalLzmaEncoder
    {
        public static byte[] EncodeLiteralOnly(byte[] data, bool includeEos, bool includeHeader, long headerSize = -1) =>
            Encode(data, matchStart: -1, matchDistance: 0, matchLen: 0, includeEos: includeEos, includeHeader: includeHeader, headerSize: headerSize);

        public static byte[] Encode(
            byte[] data,
            int matchStart,
            uint matchDistance,
            uint matchLen,
            bool includeEos,
            bool includeHeader,
            long headerSize = -1)
        {
            const int lc = 3;
            const int lp = 0;
            const int pb = 2;
            const uint dicSize = 4096;
            const uint posStateMask = (1u << pb) - 1u;

            var outMs = new MemoryStream();
            outMs.WriteByte((byte)((pb * 5 + lp) * 9 + lc)); // 0x5D
            Span<byte> dicBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(dicBuf, dicSize);
            outMs.Write(dicBuf);
            if (includeHeader)
            {
                Span<byte> szBuf = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(szBuf, headerSize);
                outMs.Write(szBuf);
            }

            var rc = new RangeEncoder(outMs);
            ushort[] isMatch = CreateProbs(12 << 4);
            ushort[] isRep = CreateProbs(12);
            ushort[][] litCoders = Enumerable.Range(0, 1 << lc).Select(_ => CreateProbs(0x300)).ToArray();
            ushort[] lenChoice = CreateProbs(1);
            ushort[][] lenLow = Enumerable.Range(0, 1 << pb).Select(_ => CreateProbs(8)).ToArray();
            ushort[] lenChoice2 = CreateProbs(1);
            ushort[][] lenMid = Enumerable.Range(0, 1 << pb).Select(_ => CreateProbs(8)).ToArray();
            ushort[] lenHigh = CreateProbs(256);
            ushort[][] posSlot = Enumerable.Range(0, 4).Select(_ => CreateProbs(64)).ToArray();
            ushort[] posDecoders = CreateProbs(128 - 14);
            ushort[] posAlign = CreateProbs(16);

            uint state = 0;
            uint rep0 = 0;
            int i = 0;

            while (i < data.Length)
            {
                uint posState = (uint)i & posStateMask;
                if (i == matchStart && matchLen >= 2)
                {
                    rc.EncodeBit(ref isMatch[(state << 4) + posState], 1);
                    rc.EncodeBit(ref isRep[state], 0);
                    EncodeLen(rc, lenChoice, lenChoice2, lenLow, lenMid, lenHigh, posState, matchLen - 2);
                    state = state < 7 ? 7u : 10u;

                    uint lenToPos = Math.Min(matchLen - 2, 3);
                    if (matchDistance < 4)
                    {
                        EncodeTree(rc, posSlot[lenToPos], 6, matchDistance);
                    }
                    else
                    {
                        // Compute exact posSlot for distances 4..127 (sufficient for our tests)
                        uint slot = 4;
                        while (((2u | ((slot + 1) & 1u)) << (int)(((slot + 1) >> 1) - 1)) <= matchDistance)
                        {
                            slot++;
                        }
                        EncodeTree(rc, posSlot[lenToPos], 6, slot);
                        int numDirectBits = (int)((slot >> 1) - 1);
                        uint baseVal = (2u | (slot & 1u)) << numDirectBits;
                        uint rem = matchDistance - baseVal;
                        int startIndex = (int)baseVal - (int)slot - 1;
                        EncodeReverseTree(rc, posDecoders, startIndex, numDirectBits, rem);
                    }

                    rep0 = matchDistance;
                    i += (int)matchLen;
                }
                else
                {
                    byte prev = i == 0 ? (byte)0 : data[i - 1];
                    rc.EncodeBit(ref isMatch[(state << 4) + posState], 0);
                    ushort[] coder = litCoders[prev >> (8 - lc)];
                    if (state >= 7)
                    {
                        byte matchByte = data[i - (int)rep0 - 1];
                        EncodeLiteralWithMatch(rc, coder, data[i], matchByte);
                    }
                    else
                    {
                        EncodeLiteralNormal(rc, coder, data[i]);
                    }
                    state = state < 4 ? 0u : (state < 10 ? state - 3 : state - 6);
                    i++;
                }
            }

            if (includeEos)
            {
                uint posState = (uint)i & posStateMask;
                rc.EncodeBit(ref isMatch[(state << 4) + posState], 1);
                rc.EncodeBit(ref isRep[state], 0);
                EncodeLen(rc, lenChoice, lenChoice2, lenLow, lenMid, lenHigh, posState, 0); // len = 2
                EncodeTree(rc, posSlot[0], 6, 63); // rep0 high bits -> 0xFFFFFFFF
                rc.EncodeDirectBits(0x3FFFFFFu, 26);
                EncodeReverseTree(rc, posAlign, 0, 4, 0xFu);
            }

            rc.Flush();
            return outMs.ToArray();
        }

        private static ushort[] CreateProbs(int count)
        {
            var probs = new ushort[count];
            probs.AsSpan().Fill(1024);
            return probs;
        }

        private static void EncodeLiteralNormal(RangeEncoder rc, ushort[] probs, byte b)
        {
            uint context = 1;
            for (int bitIdx = 7; bitIdx >= 0; bitIdx--)
            {
                uint bit = ((uint)b >> bitIdx) & 1u;
                rc.EncodeBit(ref probs[context], bit);
                context = (context << 1) | bit;
            }
        }

        private static void EncodeLiteralWithMatch(RangeEncoder rc, ushort[] probs, byte b, byte matchByte)
        {
            uint context = 1;
            bool same = true;
            for (int bitIdx = 7; bitIdx >= 0; bitIdx--)
            {
                uint bit = ((uint)b >> bitIdx) & 1u;
                if (same)
                {
                    uint matchBit = ((uint)matchByte >> bitIdx) & 1u;
                    rc.EncodeBit(ref probs[((1u + matchBit) << 8) + context], bit);
                    context = (context << 1) | bit;
                    if (bit != matchBit)
                    {
                        same = false;
                    }
                }
                else
                {
                    rc.EncodeBit(ref probs[context], bit);
                    context = (context << 1) | bit;
                }
            }
        }

        private static void EncodeLen(
            RangeEncoder rc,
            ushort[] choice,
            ushort[] choice2,
            ushort[][] low,
            ushort[][] mid,
            ushort[] high,
            uint posState,
            uint symbol)
        {
            if (symbol < 8)
            {
                rc.EncodeBit(ref choice[0], 0);
                EncodeTree(rc, low[posState], 3, symbol);
            }
            else if (symbol < 16)
            {
                rc.EncodeBit(ref choice[0], 1);
                rc.EncodeBit(ref choice2[0], 0);
                EncodeTree(rc, mid[posState], 3, symbol - 8);
            }
            else
            {
                rc.EncodeBit(ref choice[0], 1);
                rc.EncodeBit(ref choice2[0], 1);
                EncodeTree(rc, high, 8, symbol - 16);
            }
        }

        private static void EncodeTree(RangeEncoder rc, ushort[] probs, int numBits, uint symbol)
        {
            uint m = 1;
            for (int i = numBits - 1; i >= 0; i--)
            {
                uint bit = (symbol >> i) & 1u;
                rc.EncodeBit(ref probs[m], bit);
                m = (m << 1) | bit;
            }
        }

        private static void EncodeReverseTree(RangeEncoder rc, ushort[] probs, int startIndex, int numBits, uint symbol)
        {
            int m = 1;
            for (int i = 0; i < numBits; i++)
            {
                uint bit = symbol & 1u;
                rc.EncodeBit(ref probs[startIndex + m], bit);
                m = (m << 1) | (int)bit;
                symbol >>= 1;
            }
        }

        private sealed class RangeEncoder
        {
            private readonly Stream _output;
            private ulong _low;
            private uint _range = uint.MaxValue;
            private long _cacheSize = 1;
            private byte _cache;

            public RangeEncoder(Stream output) => _output = output;

            public void EncodeBit(ref ushort prob, uint bit)
            {
                uint newBound = (_range >> 11) * prob;
                if (bit == 0)
                {
                    _range = newBound;
                    prob = (ushort)(prob + ((2048 - prob) >> 5));
                }
                else
                {
                    _low += newBound;
                    _range -= newBound;
                    prob = (ushort)(prob - (prob >> 5));
                }
                while (_range < (1u << 24))
                {
                    _range <<= 8;
                    ShiftLow();
                }
            }

            public void EncodeDirectBits(uint v, int numBits)
            {
                for (int i = numBits - 1; i >= 0; i--)
                {
                    _range >>= 1;
                    if (((v >> i) & 1u) == 1u)
                    {
                        _low += _range;
                    }
                    if (_range < (1u << 24))
                    {
                        _range <<= 8;
                        ShiftLow();
                    }
                }
            }

            public void Flush()
            {
                for (int i = 0; i < 5; i++)
                {
                    ShiftLow();
                }
            }

            private void ShiftLow()
            {
                if ((uint)_low < 0xFF000000u || (uint)(_low >> 32) == 1u)
                {
                    byte temp = _cache;
                    do
                    {
                        _output.WriteByte((byte)(temp + (byte)(_low >> 32)));
                        temp = 0xFF;
                    } while (--_cacheSize != 0);
                    _cache = (byte)((uint)_low >> 24);
                }
                _cacheSize++;
                _low = (uint)((uint)_low << 8);
            }
        }
    }
}
