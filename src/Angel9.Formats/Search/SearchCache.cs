using System.Security.Cryptography;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.World;

namespace Angel9.Formats.Search;

/// <summary>
/// Keeps what the search index cannot take from other caches: each archive's dictionary
/// textures and text-table strings (<see cref="ArchiveSearchContent"/>), and the world's
/// placed models and map files (<see cref="WorldSummary"/>), so placements can be searched
/// without loading the world. One file each in <c>%LOCALAPPDATA%\Angel9\search-cache</c>, used
/// only while the archives' sizes and times match and the versions are the same. Failing to
/// read or write is never an error.
/// </summary>
public sealed class SearchCache(string directory)
{
    private const int FormatVersion = 2;
    private static ReadOnlySpan<byte> Magic => "E9SC"u8;

    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "search-cache");

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>The archive's content from the cache, or read and then cached if the archive did not change meanwhile.</summary>
    public static ArchiveSearchContent LoadOrRead(FileByteSource archive, ArchiveIndex index, SearchCache? cache, int namerVersion, out bool fromCache, IProgress<ContentProgress>? progress = null, CancellationToken cancellationToken = default, int maxThreads = 0)
    {
        string path = Path.GetFullPath(archive.Path);
        FileStamp? before = TryStamp(path);
        if (cache is not null && before is { } stamp && cache.TryLoadContent(path, stamp, namerVersion) is { } cached)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        ArchiveSearchContent content = ArchiveSearchContent.Read(archive, path, before ?? default, index, progress, cancellationToken, maxThreads);
        if (cache is not null && before is { } start && index.IsComplete && TryStamp(path) == start)
        {
            cache.TrySaveContent(content, namerVersion);
        }

        return content;
    }

    public ArchiveSearchContent? TryLoadContent(string archivePath, FileStamp stamp, int namerVersion)
    {
        string path = Path.GetFullPath(archivePath);
        return TryRead(FileFor("content", Key(path)), reader =>
        {
            if (!ReadHeader(reader, ArchiveSearchContent.Version, namerVersion) || reader.ReadString() != path || ReadStamp(reader) != stamp)
            {
                return null;
            }

            int dictionaries = reader.ReadInt32(), tables = reader.ReadInt32(), failed = reader.ReadInt32();
            SearchSegment textures = SearchSegment.Read(reader);
            SearchSegment strings = SearchSegment.Read(reader);
            return new ArchiveSearchContent(path, stamp, textures, strings, dictionaries, tables, failed);
        });
    }

    public bool TrySaveContent(ArchiveSearchContent content, int namerVersion) =>
        TryWrite(FileFor("content", Key(content.ArchivePath)), writer =>
        {
            WriteHeader(writer, ArchiveSearchContent.Version, namerVersion);
            writer.Write(content.ArchivePath);
            WriteStamp(writer, content.Stamp);
            writer.Write(content.Dictionaries);
            writer.Write(content.Tables);
            writer.Write(content.Failed);
            content.Textures.Write(writer);
            content.Strings.Write(writer);
        });

    /// <summary>The world summary for these archives, if cached while each still has the stamp given.</summary>
    public WorldSummary? TryLoadWorld(IReadOnlyList<WorldArchive> archives) =>
        TryRead(FileFor("world", WorldKey(archives.Select(a => a.Path))), reader =>
        {
            if (!ReadHeader(reader, WorldIndexBuilder.Version, 0))
            {
                return null;
            }

            var stored = new WorldArchive[reader.ReadInt32()];
            for (int i = 0; i < stored.Length; i++)
            {
                stored[i] = new WorldArchive(reader.ReadString(), ReadStamp(reader));
            }

            static WorldArchive Full(WorldArchive a) => a with { Path = Path.GetFullPath(a.Path).ToUpperInvariant() };
            if (!stored.Select(Full).SequenceEqual(archives.Select(Full)))
            {
                return null;
            }

            var models = new WorldSummary.Model[reader.ReadInt32()];
            for (int i = 0; i < models.Length; i++)
            {
                models[i] = new WorldSummary.Model(reader.ReadUInt32(), ReadName(reader), reader.ReadInt32(), reader.ReadInt64());
            }

            var files = new WorldSummary.File[reader.ReadInt32()];
            for (int i = 0; i < files.Length; i++)
            {
                files[i] = new WorldSummary.File(reader.ReadUInt32(), ReadName(reader), reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32());
            }

            return new WorldSummary(stored, models, files);
        });

    public bool TrySaveWorld(WorldSummary world) =>
        TryWrite(FileFor("world", WorldKey(world.Stamps.Select(a => a.Path))), writer =>
        {
            WriteHeader(writer, WorldIndexBuilder.Version, 0);
            writer.Write(world.Stamps.Count);
            foreach (WorldArchive archive in world.Stamps)
            {
                writer.Write(archive.Path);
                WriteStamp(writer, archive.Stamp);
            }

            writer.Write(world.Models.Count);
            foreach (WorldSummary.Model model in world.Models)
            {
                writer.Write(model.Hash);
                WriteName(writer, model.Name);
                writer.Write(model.Entities);
                writer.Write(model.Props);
            }

            writer.Write(world.MapFiles.Count);
            foreach (WorldSummary.File file in world.MapFiles)
            {
                writer.Write(file.Hash);
                WriteName(writer, file.Name);
                writer.Write(file.Archive);
                writer.Write(file.EntryOffset);
                writer.Write(file.Entities);
            }
        });

    /// <summary>Deletes every cached file; returns how many.</summary>
    public int Clear()
    {
        int count = 0;
        try
        {
            foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension))
            {
                if (TryDelete(file))
                {
                    count++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing cached.
        }

        return count;
    }

    private const string Extension = ".e9search";

    private static void WriteHeader(BinaryWriter writer, int version, int namerVersion)
    {
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(version);
        writer.Write(CarvingScanner.Version);
        writer.Write(namerVersion);
    }

    private static bool ReadHeader(BinaryReader reader, int version, int namerVersion) =>
        reader.ReadBytes(4).AsSpan().SequenceEqual(Magic)
        && reader.ReadInt32() == FormatVersion
        && reader.ReadInt32() == version
        && reader.ReadInt32() == CarvingScanner.Version
        && reader.ReadInt32() == namerVersion;

    private static void WriteStamp(BinaryWriter writer, FileStamp stamp)
    {
        writer.Write(stamp.Length);
        writer.Write(stamp.LastWriteTimeUtc.Ticks);
    }

    private static FileStamp ReadStamp(BinaryReader reader) => new(reader.ReadInt64(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc));

    private static void WriteName(BinaryWriter writer, string? name)
    {
        writer.Write(name is not null);
        if (name is not null)
        {
            writer.Write(name);
        }
    }

    private static string? ReadName(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

    private T? TryRead<T>(string file, Func<BinaryReader, T?> read)
        where T : class
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            T? result;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                result = read(reader);
            }

            return result;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException or IndexOutOfRangeException or OverflowException)
        {
            // Damaged (EndOfStreamException is an IOException, so it is caught first).
            TryDelete(file);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool TryWrite(string file, Action<BinaryWriter> write)
    {
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                write(writer);
            }

            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    private string FileFor(string what, string key) => Path.Combine(Directory, $"{what}-{key}{Extension}");

    private static string Key(string path) => Hash(OperatingSystem.IsWindows() ? Path.GetFullPath(path).ToUpperInvariant() : Path.GetFullPath(path));

    private static string WorldKey(IEnumerable<string> paths) => Hash(string.Join('\n', paths.Select(p => OperatingSystem.IsWindows() ? Path.GetFullPath(p).ToUpperInvariant() : Path.GetFullPath(p))));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    private static FileStamp? TryStamp(string path)
    {
        try
        {
            return FileStamp.Of(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
