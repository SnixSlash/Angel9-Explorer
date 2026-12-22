#:property PublishAot=false

// Builds Angel9 for other people: a self-contained publish per platform, without debug symbols,
// packed the way each platform expects. Run from the repository root:
//
//   dotnet run packaging/package.cs -- win-x64 linux-x64 osx-arm64 osx-x64 [--installer]
//
// Writes artifacts/Angel9-<version>-<platform>.zip (Windows) or .tar.gz (Linux; the executables
// keep their executable bit). Needs only the .NET SDK; a platform whose runtime pack is not in the
// NuGet cache is downloaded by dotnet. --installer also builds
// artifacts/Angel9-<version>-<platform>-setup.exe for each Windows platform, from
// packaging/Angel9.iss; that needs Inno Setup 6 (ISCC.exe) on Windows.
//
// macOS gets a compile check, not a package: a framework-dependent build without the native
// launcher (it needs no macOS runtime or host pack), then a check that each native library is in
// the output for the right processor. Angel9 has never run on a Mac.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.RegularExpressions;

string[] known = ["win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64"];
string[] options = ["--installer"];
foreach (string unknown in args.Where(a => a.StartsWith("--", StringComparison.Ordinal) ? !options.Contains(a) : !known.Contains(a)))
{
    Console.Error.WriteLine($"Unknown platform or option {unknown}; use {string.Join(", ", known)} and {string.Join(", ", options)}.");
    return 1;
}

string[] platforms = args.Where(a => known.Contains(a)).ToArray() is { Length: > 0 } chosen ? chosen : ["win-x64"];
bool installer = args.Contains("--installer");
string? iscc = installer ? FindIscc() : null;
if (installer && iscc is null)
{
    Console.Error.WriteLine("--installer needs Inno Setup 6 on Windows (https://jrsoftware.org/isdl.php). Install it, put ISCC.exe on PATH, or set ISCC to its path.");
    return 1;
}

// The native libraries Angel9 needs on macOS: the GPU renderer, sound, drawing, text, and Avalonia's host.
string[] macNatives = ["libwgpu_native.dylib", "libopenal.dylib", "libSkiaSharp.dylib", "libHarfBuzzSharp.dylib", "libAvaloniaNative.dylib"];

string root = FindRoot();
string version = Regex.Match(File.ReadAllText(Path.Combine(root, "Directory.Build.props")), "<Version>([^<]+)</Version>").Groups[1].Value;
string artifacts = Path.Combine(root, "artifacts");
Directory.CreateDirectory(artifacts);

foreach (string platform in platforms)
{
    string staging = Path.Combine(artifacts, platform);
    string app = Path.Combine(staging, "Angel9");
    if (Directory.Exists(staging))
    {
        Directory.Delete(staging, recursive: true);
    }

    bool mac = platform.StartsWith("osx", StringComparison.Ordinal);
    string[] deployment = mac ? ["--self-contained", "false", "-p:UseAppHost=false"] : ["--self-contained"];
    Console.WriteLine(mac ? $"Compiling {platform} (a check only, no package)…" : $"Publishing {platform}…");
    int code = Run("dotnet", ["publish", Path.Combine(root, "src", "Angel9.App"), "-c", "Release", "-r", platform, .. deployment, "-p:DebugType=none", "-o", app]);
    if (code != 0)
    {
        Console.Error.WriteLine($"dotnet publish failed for {platform} (exit code {code}).");
        return code;
    }

    // The natives' debug symbols (Skia and HarfBuzz) are about half the size and of no use to anyone running it.
    foreach (string symbols in Directory.EnumerateFiles(app, "*.pdb", SearchOption.AllDirectories))
    {
        File.Delete(symbols);
    }

    if (mac)
    {
        string processor = platform == "osx-arm64" ? "arm64" : "x86_64";
        bool complete = true;
        foreach (string native in macNatives)
        {
            string path = Path.Combine(app, native);
            string[] found = File.Exists(path) ? MachOProcessors(path) : [];
            Console.WriteLine($"  {native}: {(found.Length == 0 ? "missing" : string.Join(" + ", found))}");
            complete &= found.Contains(processor);
        }

        if (!complete)
        {
            Console.Error.WriteLine($"The {platform} build lacks a native library for {processor}.");
            return 1;
        }

        Console.WriteLine($"{platform} compiles and carries its native libraries for {processor} ({app}). No package is written for macOS; Angel9 has never run on a Mac.");
        continue;
    }

    string name = $"Angel9-{version}-{platform}";
    if (platform.StartsWith("win", StringComparison.Ordinal))
    {
        string zip = Path.Combine(artifacts, name + ".zip");
        File.Delete(zip);
        ZipFile.CreateFromDirectory(app, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
        Console.WriteLine($"Wrote {zip} ({Size(zip)}).");
        if (iscc is not null)
        {
            string setup = name + "-setup";
            string arch = platform == "win-arm64" ? "arm64" : "x64compatible";
            Console.WriteLine($"Building {setup}.exe…");
            code = Run(iscc, ["/Qp", $"/DAppVersion={version}", $"/DPublishDir={app}", $"/DOutDir={artifacts}", $"/DOutName={setup}", $"/DArch={arch}", Path.Combine(root, "packaging", "Angel9.iss")]);
            Console.WriteLine(); // ISCC's progress line ends without one.
            if (code != 0)
            {
                Console.Error.WriteLine($"Inno Setup failed for {platform} (exit code {code}).");
                return code;
            }

            Console.WriteLine($"Wrote {Path.Combine(artifacts, setup + ".exe")} ({Size(Path.Combine(artifacts, setup + ".exe"))}).");
        }

        continue;
    }

    string archive = Path.Combine(artifacts, name + ".tar.gz");
    WriteTarGz(app, archive);
    Console.WriteLine($"Wrote {archive} ({Size(archive)}).");
}

return 0;

// The repository root: the folder holding Angel9.slnx, from here or above.
static string FindRoot()
{
    for (string? folder = Directory.GetCurrentDirectory(); folder is not null; folder = Path.GetDirectoryName(folder))
    {
        if (File.Exists(Path.Combine(folder, "Angel9.slnx")))
        {
            return folder;
        }
    }

    throw new InvalidOperationException("Run this from the Angel9 repository.");
}

// Inno Setup 6's command-line compiler: ISCC if set, else on PATH, else where its installer puts it
// (per user or for all users).
static string? FindIscc()
{
    if (!OperatingSystem.IsWindows())
    {
        return null;
    }

    if (Environment.GetEnvironmentVariable("ISCC") is { Length: > 0 } given)
    {
        return File.Exists(given) ? given : null;
    }

    string[] installed =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Inno Setup 6"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Inno Setup 6"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Inno Setup 6"),
    ];
    return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Concat(installed)
        .Select(folder => Path.Combine(folder, "ISCC.exe"))
        .FirstOrDefault(File.Exists);
}

static int Run(string file, IEnumerable<string> arguments)
{
    var start = new ProcessStartInfo(file) { UseShellExecute = false };
    foreach (string argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    using Process process = Process.Start(start)!;
    process.WaitForExit();
    return process.ExitCode;
}

static string Size(string file) => $"{new FileInfo(file).Length / (1024.0 * 1024):0.0} MiB";

// The processors a Mach-O library is built for: one for a thin 64-bit file, several for a
// universal one (its header is big-endian, a thin file's little-endian).
static string[] MachOProcessors(string path)
{
    using FileStream file = File.OpenRead(path);
    byte[] header = new byte[8];
    if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
    {
        return [];
    }

    uint magic = BinaryPrimitives.ReadUInt32BigEndian(header);
    if (magic == 0xCFFAEDFE)
    {
        return [Processor(BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)))];
    }

    if (magic is not (0xCAFEBABE or 0xCAFEBABF))
    {
        return [];
    }

    uint count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
    byte[] entry = new byte[magic == 0xCAFEBABE ? 20 : 32];
    var processors = new List<string>();
    for (uint i = 0; i < Math.Min(count, 16u) && file.ReadAtLeast(entry, entry.Length, throwOnEndOfStream: false) == entry.Length; i++)
    {
        processors.Add(Processor(BinaryPrimitives.ReadUInt32BigEndian(entry)));
    }

    return [.. processors];

    static string Processor(uint type) => type switch { 0x0100000C => "arm64", 0x01000007 => "x86_64", _ => $"cpu 0x{type:X8}" };
}

// A .tar.gz of a folder (kept as its top folder), with the executables marked executable: a
// .tar.gz made on Windows by other tools loses that, and the app would not start without chmod.
static void WriteTarGz(string folder, string archive)
{
    string parent = Path.GetDirectoryName(folder)!;
    using FileStream file = File.Create(archive);
    using var gzip = new GZipStream(file, CompressionLevel.Optimal);
    using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false);
    const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    foreach (string path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Prepend(folder).Order(StringComparer.Ordinal))
    {
        string name = Path.GetRelativePath(parent, path).Replace('\\', '/');
        if (Directory.Exists(path))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name + "/") { Mode = Executable, ModificationTime = Directory.GetLastWriteTimeUtc(path) });
            continue;
        }

        // The app itself and the native libraries are executable; everything else is read and write.
        string fileName = Path.GetFileName(path);
        bool executable = fileName is "Angel9.App" or "createdump" || fileName.EndsWith(".so", StringComparison.Ordinal) || fileName.EndsWith(".dylib", StringComparison.Ordinal);
        using FileStream content = File.OpenRead(path);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = executable ? Executable : Readable, ModificationTime = File.GetLastWriteTimeUtc(path), DataStream = content });
    }
}
