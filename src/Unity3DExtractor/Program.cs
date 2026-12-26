using System.Text.Json;
using System.Text.Json.Serialization;
using Unity3DExtractor.Core.Formats;

namespace Unity3DExtractor;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static int Main(string[] args)
    {
        string? error = null;
        if (args.Length == 0 || !TryParseArgs(args, out CliOptions? options, out error))
        {
            if (!string.IsNullOrEmpty(error))
            {
                Console.Error.WriteLine($"Error: {error}");
                Console.Error.WriteLine();
            }
            PrintHelp();
            return string.IsNullOrEmpty(error) ? 0 : 1;
        }

        if (options!.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        string inputPath = Path.GetFullPath(options.InputPath);
        if (File.Exists(inputPath))
        {
            return ProcessSingleFile(inputPath, options);
        }
        if (Directory.Exists(inputPath))
        {
            return ProcessDirectory(inputPath, options);
        }

        Console.Error.WriteLine($"Error: Input path does not exist: '{inputPath}'.");
        return 1;
    }

    private static int ProcessSingleFile(string filePath, CliOptions options)
    {
        try
        {
            using UnityArchive archive = UnityArchiveExtractor.Open(filePath);
            if (options.ListOnly)
            {
                var filtered = archive.Entries
                    .Where(e => UnityArchiveExtractor.MatchesFilters(e.Path, options.Filters))
                    .ToList();

                if (options.Json)
                {
                    var payload = new
                    {
                        sourcePath = filePath,
                        header = archive.Header,
                        entries = filtered
                    };
                    Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
                }
                else
                {
                    PrintArchiveHeader(filePath, archive.Header);
                    PrintEntryTable(filtered);
                }
                return 0;
            }

            string outputDir = options.OutputDir is not null
                ? Path.GetFullPath(options.OutputDir)
                : Path.Combine(
                    Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory,
                    Path.GetFileNameWithoutExtension(filePath) + "_extracted");

            var extractOptions = new ExtractOptions
            {
                Filters = options.Filters,
                Flat = options.Flat,
                Overwrite = options.Overwrite,
                UnpackNested = options.UnpackNested
            };

            ExtractionReport report = UnityArchiveExtractor.Extract(archive, outputDir, extractOptions, filePath);
            if (options.Json)
            {
                Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
            }
            else
            {
                PrintArchiveHeader(filePath, report.Header);
                PrintEntryTable(report.Files.Select(f => f.Entry).ToList());
                Console.WriteLine();
                Console.WriteLine($"Extracted {report.ExtractedCount} file(s), skipped {report.SkippedCount} file(s) -> {outputDir}");
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error processing '{filePath}': {ex.Message}");
            return 1;
        }
    }

    private static int ProcessDirectory(string dirPath, CliOptions options)
    {
        SearchOption searchOption = options.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var candidates = Directory.EnumerateFiles(dirPath, "*", searchOption)
            .Where(UnityArchiveExtractor.CanOpen)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0)
        {
            if (options.Json)
            {
                Console.WriteLine("[]");
            }
            else
            {
                Console.WriteLine($"No supported Unity archive files found in '{dirPath}'.");
            }
            return 0;
        }

        string baseOutDir = options.OutputDir is not null
            ? Path.GetFullPath(options.OutputDir)
            : dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "_extracted";

        var jsonResults = new List<object>();
        int exitCode = 0;

        foreach (string file in candidates)
        {
            try
            {
                using UnityArchive archive = UnityArchiveExtractor.Open(file);
                if (options.ListOnly)
                {
                    var filtered = archive.Entries
                        .Where(e => UnityArchiveExtractor.MatchesFilters(e.Path, options.Filters))
                        .ToList();
                    if (options.Json)
                    {
                        jsonResults.Add(new { sourcePath = file, header = archive.Header, entries = filtered });
                    }
                    else
                    {
                        PrintArchiveHeader(file, archive.Header);
                        PrintEntryTable(filtered);
                        Console.WriteLine();
                    }
                    continue;
                }

                string relative = Path.GetRelativePath(dirPath, file);
                string relDir = Path.GetDirectoryName(relative) ?? string.Empty;
                string stem = Path.GetFileNameWithoutExtension(file);
                string targetOut = Path.Combine(baseOutDir, relDir, stem + "_extracted");

                var extractOptions = new ExtractOptions
                {
                    Filters = options.Filters,
                    Flat = options.Flat,
                    Overwrite = options.Overwrite,
                    UnpackNested = options.UnpackNested
                };

                ExtractionReport report = UnityArchiveExtractor.Extract(archive, targetOut, extractOptions, file);
                if (options.Json)
                {
                    jsonResults.Add(report);
                }
                else
                {
                    PrintArchiveHeader(file, report.Header);
                    Console.WriteLine($"Extracted {report.ExtractedCount} file(s), skipped {report.SkippedCount} file(s) -> {targetOut}");
                    Console.WriteLine();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Error processing '{file}': {ex.Message}");
                exitCode = 1;
            }
        }

        if (options.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(jsonResults, JsonOptions));
        }

        return exitCode;
    }

    private static void PrintArchiveHeader(string path, BundleHeader header)
    {
        Console.WriteLine($"Archive:        {path}");
        string wrapper = header.WrapperCompression is null ? string.Empty : $" (outer: {header.WrapperCompression})";
        Console.WriteLine($"Format:         {header.Signature} v{header.FormatVersion} [{header.ContainerKind}]{wrapper}");
        if (!string.IsNullOrEmpty(header.UnityVersion) || !string.IsNullOrEmpty(header.UnityRevision))
        {
            Console.WriteLine($"Unity Version:  {header.UnityVersion} / {header.UnityRevision}");
        }
        if (header.Flags != 0 || header.BlocksInfoCompression != UnityCompressionType.None)
        {
            Console.WriteLine($"Flags:          0x{(uint)header.Flags:X} ({header.Flags}) | BlocksInfo: {header.BlocksInfoCompression}");
        }
        if (header.Blocks.Count > 0)
        {
            long totalComp = header.Blocks.Sum(b => (long)b.CompressedSize);
            long totalUncomp = header.Blocks.Sum(b => (long)b.UncompressedSize);
            string compTypes = string.Join(", ", header.Blocks.Select(b => b.CompressionType).Distinct());
            Console.WriteLine($"Storage Blocks: {header.Blocks.Count} [{compTypes}] ({FormatSize(totalComp)} -> {FormatSize(totalUncomp)})");
        }
    }

    private static void PrintEntryTable(IReadOnlyList<ArchiveEntry> entries)
    {
        if (entries.Count == 0)
        {
            Console.WriteLine("(no matching entries)");
            return;
        }

        int pathWidth = Math.Clamp(entries.Max(e => e.Path.Length), 4, 48);
        int kindWidth = Math.Clamp(entries.Max(e => e.Inspection.Kind.ToString().Length), 4, 24);

        Console.WriteLine();
        Console.WriteLine($"{"#",3}  {"Path".PadRight(pathWidth)}  {"Size",12}  {"Type".PadRight(kindWidth)}  Details");
        Console.WriteLine($"{new string('-', 3)}  {new string('-', pathWidth)}  {new string('-', 12)}  {new string('-', kindWidth)}  {new string('-', 36)}");

        foreach (ArchiveEntry entry in entries)
        {
            string displayPath = entry.Path.Length > pathWidth
                ? "..." + entry.Path[^(pathWidth - 3)..]
                : entry.Path;
            string kind = entry.Inspection.Kind.ToString();
            Console.WriteLine(
                $"{entry.Index,3}  {displayPath.PadRight(pathWidth)}  {entry.Size,12:N0}  {kind.PadRight(kindWidth)}  {entry.Inspection.Summary}");
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes:N0} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:N1} KiB";
        return $"{bytes / (1024.0 * 1024.0):N2} MiB";
    }

    private static bool TryParseArgs(string[] args, out CliOptions? options, out string? error)
    {
        options = null;
        error = null;

        string? inputPath = null;
        string? outputDir = null;
        bool listOnly = false;
        bool recursive = false;
        bool unpackNested = false;
        bool flat = false;
        bool overwrite = true;
        bool json = false;
        bool showHelp = false;
        var filters = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                case "-l":
                case "--list":
                    listOnly = true;
                    break;
                case "-r":
                case "--recursive":
                    recursive = true;
                    break;
                case "--unpack-nested":
                    unpackNested = true;
                    break;
                case "--flat":
                    flat = true;
                    break;
                case "--no-overwrite":
                    overwrite = false;
                    break;
                case "--json":
                    json = true;
                    break;
                case "-o":
                case "--output":
                    if (i + 1 >= args.Length)
                    {
                        error = $"Missing value for '{arg}'.";
                        return false;
                    }
                    outputDir = args[++i];
                    break;
                case "-f":
                case "--filter":
                    if (i + 1 >= args.Length)
                    {
                        error = $"Missing value for '{arg}'.";
                        return false;
                    }
                    filters.Add(args[++i]);
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        error = $"Unknown option: '{arg}'.";
                        return false;
                    }
                    if (inputPath is not null)
                    {
                        error = $"Unexpected positional argument: '{arg}'.";
                        return false;
                    }
                    inputPath = arg;
                    break;
            }
        }

        if (showHelp)
        {
            options = new CliOptions(string.Empty, null, false, false, false, false, true, false, true, []);
            return true;
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            error = "Missing input file or directory.";
            return false;
        }

        options = new CliOptions(inputPath, outputDir, listOnly, recursive, unpackNested, flat, overwrite, json, false, filters);
        return true;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            Unity3DExtractor - Full file extractor for Unity 3/4/5 .unity3d bundles and WebData archives

            Usage:
              Unity3DExtractor <input-file-or-directory> [options]

            Options:
              -o, --output <dir>    Output directory (default: <input>_extracted)
              -l, --list            Inspect and list contents without extracting
              -f, --filter <glob>   Filter entries by glob pattern (repeatable, e.g. -f *.dll)
              -r, --recursive       Recursively search directories for Unity archives
              --unpack-nested       Recursively unpack nested Unity bundles/WebData files
              --flat                Extract all files directly into the output root folder
              --no-overwrite        Skip extracting files that already exist
              --json                Emit machine-readable JSON output
              -h, --help            Show this help text
            """);
    }

    private sealed record CliOptions(
        string InputPath,
        string? OutputDir,
        bool ListOnly,
        bool Recursive,
        bool UnpackNested,
        bool Flat,
        bool Overwrite,
        bool Json,
        bool ShowHelp,
        IReadOnlyList<string> Filters);
}
