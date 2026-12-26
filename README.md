# LegacyWebPlayerUnpacker (Unity3DExtractor)

A zero-dependency .NET 11 extractor and inspector for older Unity 3/4/5 `.unity3d` bundles (`UnityWeb`, `UnityRaw`, `UnityFS`) and Unity WebGL `UnityWebData1.0` archives (including GZip- and Brotli-wrapped variants).

## Supported Formats

- **Legacy `UnityWeb` / `UnityRaw` (v1–v5)** — Unity 3, 4, and early 5.x WebPlayer bundles (including 13-byte header LZMA streams and EOS-terminated streams)
- **`UnityFS` / `UnityWeb` / `UnityRaw` (v6+)** — Unity 5.3+ bundles with `None`, `LZMA`, `LZ4`, and `LZ4HC` block/info compression, `BlocksInfoAtTheEnd`, `BlockInfoNeedPaddingAtStart`, and multi-block spanning files
- **Unity WebGL `UnityWebData1.0`** — Uncompressed, GZip (`.datagz`), and Brotli (`.databr` / `.br`) wrapped WebData archives
- **Split files** — Pass a `*.split0` file to automatically concatenate sequential parts

## Entry Inspection

Every entry is inspected in-place before extraction using built-in `System.Reflection.PortableExecutable` and `System.Reflection.Metadata` APIs:

- **`.NET` assemblies (`.dll`)**: Assembly name, version, CLR metadata version (e.g. `v2.0.50727`), and type definition count
- **Native PE binaries**: Architecture
- **Unity SerializedFiles**: Format version and embedded Unity engine version (when present)
- **Nested Unity bundles / WebData**: Detected automatically and optionally unpacked with `--unpack-nested`

## Build & Run

Requires the .NET 11 SDK (`net11.0`). No NuGet packages are required.

```powershell
# Build
dotnet build Unity3DExtractor.slnx

# Run tests (optional: set UNITY3D_TESTDATA_DIR to also run real-bundle integration tests)
dotnet run --project tests/Unity3DExtractor.Tests

# List contents and inspect .NET DLL metadata without extracting
dotnet run --project src/Unity3DExtractor -- path\to\webplayer.unity3d --list

# Extract everything
dotnet run --project src/Unity3DExtractor -- path\to\webplayer.unity3d -o out\webplayer

# Extract only .NET DLLs
dotnet run --project src/Unity3DExtractor -- path\to\webplayer.unity3d -f *.dll -o out\dlls
```

## CLI Options

| Option | Description |
| --- | --- |
| `-o, --output <dir>` | Output directory (default: `<input>_extracted`) |
| `-l, --list` | Inspect and list contents without extracting |
| `-f, --filter <glob>` | Filter entries by glob pattern (repeatable, e.g. `-f *.dll`) |
| `-r, --recursive` | Recursively search directories for Unity archives |
| `--unpack-nested` | Recursively unpack nested Unity bundles/WebData files |
| `--flat` | Extract all files directly into the output root folder |
| `--no-overwrite` | Skip extracting files that already exist |
| `--json` | Emit machine-readable JSON output |
| `-h, --help` | Show help text |
