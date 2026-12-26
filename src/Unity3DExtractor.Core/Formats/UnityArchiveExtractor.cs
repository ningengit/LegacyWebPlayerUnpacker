using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Unity3DExtractor.Core.Formats;

public sealed record ExtractOptions
{
    public IReadOnlyList<string>? Filters { get; init; }
    public bool Flat { get; init; }
    public bool Overwrite { get; init; } = true;
    public bool UnpackNested { get; init; }
}

public sealed record ExtractedEntryInfo(
    ArchiveEntry Entry,
    string OutputPath,
    bool Skipped);

public sealed record ExtractionReport(
    string SourcePath,
    BundleHeader Header,
    int ExtractedCount,
    int SkippedCount,
    IReadOnlyList<ExtractedEntryInfo> Files);

public static class UnityArchiveExtractor
{
    private static readonly byte[] GzipMagic = [0x1F, 0x8B];
    private static readonly byte[] BrotliUnityMagic = "brotli"u8.ToArray();
    private static readonly HashSet<char> InvalidFileChars = [.. Path.GetInvalidFileNameChars(), '<', '>', ':', '"', '|', '?', '*'];

    public static UnityArchive Open(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: '{fullPath}'.", fullPath);
        }

        Stream input = OpenPossiblySplitStream(fullPath);
        try
        {
            return Open(input, Path.GetExtension(fullPath));
        }
        finally
        {
            input.Dispose();
        }
    }

    public static UnityArchive Open(Stream stream, string? fileExtension = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        string? wrapper = null;
        Stream working = stream;
        bool ownsWorking = false;

        try
        {
            string sig = PeekAsciiNullTerminated(working, 20);
            if (sig is "UnityWeb" or "UnityRaw" or "UnityFS")
            {
                return UnityBundleReader.Read(working, wrapper);
            }
            if (sig == "UnityWebData1.0")
            {
                return UnityWebDataReader.Read(working, wrapper);
            }

            if (StartsWithMagic(working, 0, GzipMagic))
            {
                wrapper = "GZip";
                var decompressed = new MemoryStream();
                working.Position = 0;
                using (var gzip = new GZipStream(working, CompressionMode.Decompress, leaveOpen: true))
                {
                    gzip.CopyTo(decompressed);
                }
                decompressed.Position = 0;
                working = decompressed;
                ownsWorking = true;
            }
            else if (StartsWithMagic(working, 0x20, BrotliUnityMagic) ||
                     string.Equals(fileExtension, ".br", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(fileExtension, ".databr", StringComparison.OrdinalIgnoreCase))
            {
                wrapper = "Brotli";
                var decompressed = new MemoryStream();
                working.Position = 0;
                using (var brotli = new BrotliStream(working, CompressionMode.Decompress, leaveOpen: true))
                {
                    brotli.CopyTo(decompressed);
                }
                decompressed.Position = 0;
                working = decompressed;
                ownsWorking = true;
            }

            sig = PeekAsciiNullTerminated(working, 20);
            working.Position = 0;

            return sig switch
            {
                "UnityWeb" or "UnityRaw" or "UnityFS" => UnityBundleReader.Read(working, wrapper),
                "UnityWebData1.0" => UnityWebDataReader.Read(working, wrapper),
                _ => throw new NotSupportedException($"Unrecognized Unity archive format (signature: '{sig}').")
            };
        }
        finally
        {
            if (ownsWorking)
            {
                working.Dispose();
            }
        }
    }

    public static bool CanOpen(string filePath)
    {
        try
        {
            using FileStream fs = File.OpenRead(filePath);
            string sig = PeekAsciiNullTerminated(fs, 20);
            if (sig is "UnityWeb" or "UnityRaw" or "UnityFS" or "UnityWebData1.0")
            {
                return true;
            }
            if (StartsWithMagic(fs, 0x20, BrotliUnityMagic))
            {
                return true;
            }
            if (StartsWithMagic(fs, 0, GzipMagic))
            {
                fs.Position = 0;
                using var gzip = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
                Span<byte> buf = stackalloc byte[20];
                int read = ReadUpTo(gzip, buf);
                string innerSig = DecodeNullTerminated(buf[..read]);
                return innerSig is "UnityWeb" or "UnityRaw" or "UnityFS" or "UnityWebData1.0";
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static ExtractionReport Extract(
        UnityArchive archive,
        string outputDirectory,
        ExtractOptions? options = null,
        string sourcePath = "")
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        options ??= new ExtractOptions();
        string rootDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(rootDir);
        string rootPrefix = rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? rootDir
            : rootDir + Path.DirectorySeparatorChar;

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<ExtractedEntryInfo>();
        int extracted = 0;
        int skipped = 0;

        foreach (ArchiveEntry entry in archive.Entries)
        {
            if (!MatchesFilters(entry.Path, options.Filters))
            {
                continue;
            }

            string relativePath = SanitizeRelativePath(entry.Path, options.Flat, entry.Index);
            string candidatePath = Path.GetFullPath(Path.Combine(rootDir, relativePath));
            if (!candidatePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Refusing to extract entry '{entry.Path}' outside output directory.");
            }

            candidatePath = EnsureUniquePath(candidatePath, usedPaths);
            usedPaths.Add(candidatePath);

            string? parentDir = Path.GetDirectoryName(candidatePath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            if (File.Exists(candidatePath) && !options.Overwrite)
            {
                results.Add(new ExtractedEntryInfo(entry, candidatePath, Skipped: true));
                skipped++;
            }
            else
            {
                using (FileStream fs = File.Create(candidatePath))
                {
                    archive.CopyEntryTo(entry, fs);
                }
                results.Add(new ExtractedEntryInfo(entry, candidatePath, Skipped: false));
                extracted++;
            }

            if (options.UnpackNested && entry.Inspection.Kind is EntryKind.UnityBundle or EntryKind.UnityWebData)
            {
                using Stream nestedStream = archive.OpenEntryStream(entry);
                using UnityArchive nestedArchive = Open(nestedStream);
                string nestedOutDir = candidatePath + "_unpacked";
                var nestedOptions = options with { Filters = null };
                ExtractionReport nestedReport = Extract(nestedArchive, nestedOutDir, nestedOptions, $"{sourcePath}!{entry.Path}");
                extracted += nestedReport.ExtractedCount;
                skipped += nestedReport.SkippedCount;
                results.AddRange(nestedReport.Files);
            }
        }

        return new ExtractionReport(sourcePath, archive.Header, extracted, skipped, results);
    }

    public static bool MatchesFilters(string entryPath, IReadOnlyList<string>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return true;
        }

        string fileName = Path.GetFileName(entryPath.Replace('\\', '/'));
        foreach (string filter in filters)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                continue;
            }
            if (GlobMatch(entryPath.Replace('\\', '/'), filter) || GlobMatch(fileName, filter))
            {
                return true;
            }
        }
        return false;
    }

    private static bool GlobMatch(string input, string pattern)
    {
        string normalizedPattern = pattern.Replace('\\', '/');
        string regexPattern = "^" + Regex.Escape(normalizedPattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static string SanitizeRelativePath(string rawPath, bool flat, int fallbackIndex)
    {
        string normalized = rawPath.Replace('\\', '/').Trim();

        // Strip leading Windows drive prefix like "C:" or "D:/"
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/');

        string[] rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            if (segment is "." or "..")
            {
                continue;
            }
            string sanitized = SanitizeFileName(segment);
            if (!string.IsNullOrEmpty(sanitized))
            {
                cleanSegments.Add(sanitized);
            }
        }

        if (cleanSegments.Count == 0)
        {
            return $"entry_{fallbackIndex}";
        }

        if (flat)
        {
            return cleanSegments[^1];
        }

        return Path.Combine([.. cleanSegments]);
    }

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(InvalidFileChars.Contains(c) ? '_' : c);
        }
        return sb.ToString().TrimEnd('.', ' ');
    }

    private static string EnsureUniquePath(string path, HashSet<string> usedPaths)
    {
        if (!usedPaths.Contains(path))
        {
            return path;
        }

        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!usedPaths.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static Stream OpenPossiblySplitStream(string fullPath)
    {
        if (fullPath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
        {
            string basePath = fullPath[..^".split0".Length];
            var combined = new MemoryStream();
            for (int i = 0; ; i++)
            {
                string partPath = $"{basePath}.split{i}";
                if (!File.Exists(partPath))
                {
                    break;
                }
                using FileStream part = File.OpenRead(partPath);
                part.CopyTo(combined);
            }
            combined.Position = 0;
            return combined;
        }

        return File.OpenRead(fullPath);
    }

    private static string PeekAsciiNullTerminated(Stream stream, int maxLength)
    {
        long saved = stream.Position;
        try
        {
            Span<byte> buf = stackalloc byte[maxLength];
            int read = ReadUpTo(stream, buf);
            return DecodeNullTerminated(buf[..read]);
        }
        finally
        {
            stream.Position = saved;
        }
    }

    private static string DecodeNullTerminated(ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0);
        if (end >= 0)
        {
            data = data[..end];
        }
        return Encoding.UTF8.GetString(data);
    }

    private static bool StartsWithMagic(Stream stream, long offset, ReadOnlySpan<byte> magic)
    {
        if (stream.Length < offset + magic.Length)
        {
            return false;
        }
        long saved = stream.Position;
        try
        {
            stream.Position = offset;
            Span<byte> buf = stackalloc byte[magic.Length];
            stream.ReadExactly(buf);
            return buf.SequenceEqual(magic);
        }
        finally
        {
            stream.Position = saved;
        }
    }

    private static int ReadUpTo(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }
}
