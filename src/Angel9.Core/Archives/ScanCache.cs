using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Angel9.Core.Compression;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>The size and modification time that identify one version of a file.</summary>
public readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc)
{
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static FileStamp Of(string path)
    {
        var info = new FileInfo(path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc);
    }
}

/// <summary>An index read back from the cache.</summary>
public sealed record CachedIndex(ArchiveIndex Index, DateTime ScannedAtUtc);

/// <summary>
/// Saved scan results, one file per archive, so an archive is only scanned again when it
/// changes. An entry is keyed by the archive's <see cref="ArchiveIdentity"/> (size, modification
/// time and a fingerprint of sampled blocks, not its path, so a moved game folder keeps its
/// scans) and by the options and scanner version that produced it; if any differ it is ignored.
/// Files from before (format 4, keyed by path) are taken over the first time their archive is
/// looked up, at its old path or under the same file name elsewhere, and rewritten.
/// The cache lives outside the repository, under local application data by default.
/// Failing to read or write it is never an error: the caller just scans.
/// </summary>
public sealed class ScanCache
{
    /// <summary>Once the cache folder holds more than this, the least recently used entries go.</summary>
    public const long DefaultMaxBytes = 1L << 30;

    private const string Extension = ".rpf9idx";

    /// <summary>5: keyed by identity (the fingerprint in the header). 4 was keyed by path.</summary>
    private const int FormatVersion = 5;

    /// <summary>The format before identities, still read once to take its scans over.</summary>
    private const int PathKeyedVersion = 4;

    private const byte HasNameFlag = 1;
    private const byte HasLabelFlag = 2;

    /// <summary>The entry's chunks are stored bytes, not zlib streams (audio and video).</summary>
    private const byte StoredFlag = 4;
    private static ReadOnlySpan<byte> Magic => "R9IX"u8;

    private readonly long _maxBytes;
    private readonly Lock _gate = new();

    // The path-keyed files of format 4 still in the folder, read once when first needed.
    private List<PathKeyed>? _pathKeyed;

    private sealed record PathKeyed(string File, string ArchivePath, long Length, long Ticks);

    public ScanCache(string directory, long maxBytes = DefaultMaxBytes)
    {
        Directory = Path.GetFullPath(directory);
        _maxBytes = maxBytes;
    }

    /// <summary>Where the cache is kept unless told otherwise.</summary>
    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "scan-cache");

    public string Directory { get; }

    /// <summary>
    /// Returns the cached index for this exact version of the archive, wherever it was when it
    /// was scanned, or null if there is none. A damaged cache file is deleted.
    /// </summary>
    /// <param name="namerVersion">The <see cref="IEntryNamer.Version"/> the index must have been labelled with; 0 for none.</param>
    /// <param name="archivePath">Where the archive is now: lets a scan saved by an older Edge9 or Angel9 (keyed by path) be taken over.</param>
    public CachedIndex? TryLoad(ArchiveIdentity identity, CarveOptions options, int namerVersion = 0, string? archivePath = null)
    {
        string file = FileFor(identity);
        CachedIndex? cached = File.Exists(file)
            ? Read(file, data =>
            {
                CachedIndex? index = Parse(data, identity, options, namerVersion, out bool damaged);
                return damaged ? throw new InvalidDataException("The cached index is damaged.") : index;
            })
            : null;
        if (cached is not null)
        {
            // Marks the entry as recently used, which is what trimming goes by.
            TryTouch(file);
            return cached;
        }

        return archivePath is null ? null : TryTakeOver(identity, Path.GetFullPath(archivePath), options, namerVersion);
    }

    /// <summary>
    /// Saves a complete index. <paramref name="identity"/> must describe the archive as it was
    /// when the scan began; incomplete indexes are not saved. Returns false if nothing was written.
    /// </summary>
    /// <param name="archivePath">Where the archive is; kept for reference only, it is not part of the key.</param>
    public bool TrySave(ArchiveIdentity identity, string archivePath, CarveOptions options, ArchiveIndex index, int namerVersion = 0) =>
        TrySave(identity, archivePath, options, index, namerVersion, DateTime.UtcNow);

    private bool TrySave(ArchiveIdentity identity, string archivePath, CarveOptions options, ArchiveIndex index, int namerVersion, DateTime scannedAtUtc)
    {
        if (!index.IsComplete)
        {
            return false;
        }

        string file = FileFor(identity);
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllBytes(partial, Serialize(identity, Path.GetFullPath(archivePath), options, index, namerVersion, scannedAtUtc));
            File.Move(partial, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }

        Trim(keep: file);
        return true;
    }

    /// <summary>Forgets the cached index of one version of an archive, if there is one.</summary>
    public void Remove(ArchiveIdentity identity) => TryDelete(FileFor(identity));

    /// <summary>Reads and parses a cache file; a damaged one is deleted. Null if it is missing, unreadable or stale.</summary>
    private static CachedIndex? Read(string file, Func<byte[], CachedIndex?> parse)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            return parse(data);
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException)
        {
            TryDelete(file);
            return null;
        }
    }

    /// <summary>
    /// Takes over a scan saved in the path-keyed format of before: the archive's own (same path,
    /// size and time), or failing that one of the same file name, size and time from another
    /// folder (the game was moved). It is rewritten under the identity, keeping when it was
    /// scanned, and the old file goes.
    /// </summary>
    private CachedIndex? TryTakeOver(ArchiveIdentity identity, string archivePath, CarveOptions options, int namerVersion)
    {
        PathKeyed? pick;
        List<PathKeyed> copies;
        lock (_gate)
        {
            _pathKeyed ??= FindPathKeyed();
            List<PathKeyed> same = [.. _pathKeyed.Where(p => p.Length == identity.Length && p.Ticks == identity.LastWriteTimeUtc.Ticks)];
            pick = same.FirstOrDefault(p => SamePath(p.ArchivePath, archivePath))
                ?? same.FirstOrDefault(p => SamePath(Path.GetFileName(p.ArchivePath), Path.GetFileName(archivePath)));

            // The same archive scanned in folders it has since left: the same name, size and time.
            copies = pick is null ? [] : [.. same.Where(p => p != pick && SamePath(Path.GetFileName(p.ArchivePath), Path.GetFileName(archivePath)))];
            if (pick is not null)
            {
                _pathKeyed.Remove(pick);
            }
        }

        if (pick is null)
        {
            return null;
        }

        CachedIndex? cached = Read(pick.File, data => ParsePathKeyed(data, options, namerVersion));
        if (cached is null)
        {
            return null; // stale (another scanner or namer version): left for trimming
        }

        if (TrySave(identity, archivePath, options, cached.Index, namerVersion, cached.ScannedAtUtc))
        {
            TryDelete(pick.File);
            lock (_gate)
            {
                foreach (PathKeyed copy in copies)
                {
                    // Only a copy made by this scanner and namer is the same scan; an older one is left for trimming.
                    if (Read(copy.File, data => ParsePathKeyed(data, options, namerVersion)) is not null && TryDelete(copy.File))
                    {
                        _pathKeyed.Remove(copy);
                    }
                }
            }
        }

        return cached;
    }

    /// <summary>The path-keyed files of format 4 in the folder, from their headers alone.</summary>
    private List<PathKeyed> FindPathKeyed()
    {
        var found = new List<PathKeyed>();
        foreach (FileInfo file in CacheFiles())
        {
            try
            {
                using FileStream stream = File.OpenRead(file.FullName);
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != PathKeyedVersion)
                {
                    continue;
                }

                reader.ReadInt32(); // scanner version
                reader.ReadInt32(); // namer version
                string path = reader.ReadString();
                found.Add(new PathKeyed(file.FullName, path, reader.ReadInt64(), reader.ReadInt64()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or FormatException)
            {
                // Not one of ours, or damaged: trimming will see to it.
            }
        }

        return found;
    }

    /// <summary>Deletes every cached index and returns how many there were.</summary>
    public int Clear()
    {
        int count = 0;
        foreach (FileInfo file in CacheFiles())
        {
            if (TryDelete(file.FullName))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>How many archives are cached and how much space that takes.</summary>
    public (int Count, long Bytes) Measure()
    {
        int count = 0;
        long bytes = 0;
        foreach (FileInfo file in CacheFiles())
        {
            count++;
            bytes += file.Length;
        }

        return (count, bytes);
    }

    /// <summary>The cache file of one version of an archive: named by its identity, so the same archive finds it in any folder.</summary>
    private string FileFor(ArchiveIdentity identity)
    {
        Span<byte> key = stackalloc byte[24];
        BitConverter.TryWriteBytes(key, identity.Length);
        BitConverter.TryWriteBytes(key[8..], identity.LastWriteTimeUtc.Ticks);
        BitConverter.TryWriteBytes(key[16..], identity.Fingerprint);
        byte[] hash = SHA256.HashData(key);
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static byte[] Serialize(ArchiveIdentity identity, string archive, CarveOptions options, ArchiveIndex index, int namerVersion, DateTime scannedAtUtc)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(CarvingScanner.Version);
            writer.Write(namerVersion);
            writer.Write(archive);
            writer.Write(identity.Length);
            writer.Write(identity.LastWriteTimeUtc.Ticks);
            writer.Write(identity.Fingerprint);
            writer.Write(options.Alignment);
            writer.Write(options.ChunkSize);
            writer.Write(options.MaxStreamDecodedSize);
            writer.Write(scannedAtUtc.Ticks);
            writer.Write((byte)index.Source);
            writer.Write(index.Entries.Count);

            foreach (ArchiveEntry entry in index.Entries)
            {
                // Carved names are rebuilt from offset and kind, which saves most of the space.
                bool hasName = entry.Name != CarvingScanner.DefaultName(entry.Offset, entry.Kind);
                writer.Write((byte)entry.Kind);
                writer.Write((byte)((hasName ? HasNameFlag : 0) | (entry.Label is null ? 0 : HasLabelFlag) | (entry.Chunks[0].Stored ? StoredFlag : 0)));
                writer.Write((byte)entry.Content);
                if (hasName)
                {
                    writer.Write(entry.Name);
                }

                if (entry.Label is not null)
                {
                    writer.Write(entry.Label);
                }

                writer.Write7BitEncodedInt(entry.Chunks.Length);
                long previous = 0;
                foreach (EntryChunk chunk in entry.Chunks)
                {
                    // Offsets rise within an entry, so deltas keep them short.
                    writer.Write7BitEncodedInt64(chunk.Offset - previous);
                    writer.Write7BitEncodedInt(chunk.StoredSize);
                    writer.Write7BitEncodedInt(chunk.DecodedSize);
                    previous = chunk.Offset;
                }
            }
        }

        uint checksum = Adler32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        stream.Write(BitConverter.GetBytes(checksum));
        return stream.ToArray();
    }

    /// <summary>
    /// Returns the index if the file is intact and was made for this version of the archive,
    /// the scanner and the options. <paramref name="damaged"/> is set when the file is unreadable
    /// rather than stale.
    /// </summary>
    private static CachedIndex? Parse(byte[] data, ArchiveIdentity identity, CarveOptions options, int namerVersion, out bool damaged)
    {
        if (Open(data, out damaged) is not { } reader)
        {
            return null;
        }

        using (reader)
        {
            if (reader.ReadInt32() != FormatVersion
                || reader.ReadInt32() != CarvingScanner.Version
                || reader.ReadInt32() != namerVersion)
            {
                return null;
            }

            reader.ReadString(); // where it was scanned; not part of the key
            if (reader.ReadInt64() != identity.Length
                || reader.ReadInt64() != identity.LastWriteTimeUtc.Ticks
                || reader.ReadUInt64() != identity.Fingerprint
                || !SameOptions(reader, options))
            {
                return null;
            }

            return ReadIndex(reader, data.Length);
        }
    }

    /// <summary>A file of the path-keyed format 4, made by this scanner and namer with these options; its size and time were matched from the header.</summary>
    private static CachedIndex? ParsePathKeyed(byte[] data, CarveOptions options, int namerVersion)
    {
        if (Open(data, out bool damaged) is not { } reader)
        {
            return damaged ? throw new InvalidDataException("The cached index is damaged.") : null;
        }

        using (reader)
        {
            if (reader.ReadInt32() != PathKeyedVersion
                || reader.ReadInt32() != CarvingScanner.Version
                || reader.ReadInt32() != namerVersion)
            {
                return null;
            }

            reader.ReadString();
            reader.ReadInt64();
            reader.ReadInt64();
            return SameOptions(reader, options) ? ReadIndex(reader, data.Length) : null;
        }
    }

    /// <summary>A reader past the magic, if the file has it and its checksum holds; <paramref name="damaged"/> otherwise.</summary>
    private static BinaryReader? Open(byte[] data, out bool damaged)
    {
        damaged = true;
        if (data.Length < Magic.Length + sizeof(uint) || !data.AsSpan().StartsWith(Magic))
        {
            return null;
        }

        int bodyLength = data.Length - sizeof(uint);
        if (Adler32.Compute(data.AsSpan(0, bodyLength)) != BitConverter.ToUInt32(data, bodyLength))
        {
            return null;
        }

        damaged = false;
        return new BinaryReader(new MemoryStream(data, Magic.Length, bodyLength - Magic.Length), Encoding.UTF8);
    }

    private static bool SameOptions(BinaryReader reader, CarveOptions options) =>
        reader.ReadInt32() == options.Alignment
        && reader.ReadInt32() == options.ChunkSize
        && reader.ReadInt64() == options.MaxStreamDecodedSize;

    /// <summary>The scan time and the entries, after the header.</summary>
    private static CachedIndex ReadIndex(BinaryReader reader, int dataLength)
    {
        int bodyLength = dataLength - sizeof(uint);
        var scannedAt = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
        var source = (IndexSource)reader.ReadByte();
        int count = reader.ReadInt32();
        if (!Enum.IsDefined(source) || count < 0 || count > bodyLength)
        {
            throw new InvalidDataException("The cached index header is out of range.");
        }

        var entries = new ArchiveEntry[count];
        var chunks = ImmutableArray.CreateBuilder<EntryChunk>();
        for (int i = 0; i < count; i++)
        {
            var kind = (FileKind)reader.ReadByte();
            byte flags = reader.ReadByte();
            var content = (ContentKind)reader.ReadByte();
            bool hasName = (flags & HasNameFlag) != 0;
            bool stored = (flags & StoredFlag) != 0;
            string? name = hasName ? reader.ReadString() : null;
            string? label = (flags & HasLabelFlag) != 0 ? reader.ReadString() : null;
            int chunkCount = reader.Read7BitEncodedInt();
            if (!Enum.IsDefined(kind) || !Enum.IsDefined(content) || chunkCount <= 0 || chunkCount > bodyLength)
            {
                throw new InvalidDataException("A cached entry is out of range.");
            }

            chunks.Clear();
            chunks.Capacity = chunkCount;
            long offset = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                offset += reader.Read7BitEncodedInt64();
                chunks.Add(new EntryChunk(offset, reader.Read7BitEncodedInt(), reader.Read7BitEncodedInt(), stored));
            }

            name ??= CarvingScanner.DefaultName(chunks[0].Offset, kind);
            entries[i] = new ArchiveEntry(name, kind, chunks.MoveToImmutable(), label, content);
        }

        if (reader.BaseStream.Position != reader.BaseStream.Length)
        {
            throw new InvalidDataException("The cached index has trailing data.");
        }

        return new CachedIndex(new ArchiveIndex(entries, source, IsComplete: true), scannedAt);
    }

    private IEnumerable<FileInfo> CacheFiles()
    {
        try
        {
            return new DirectoryInfo(Directory).Exists
                ? new DirectoryInfo(Directory).GetFiles("*" + Extension)
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Deletes the least recently used entries until the cache fits its budget.</summary>
    private void Trim(string keep)
    {
        List<FileInfo> files = [.. CacheFiles().OrderBy(file => file.LastWriteTimeUtc)];
        long total = files.Sum(file => file.Length);
        foreach (FileInfo file in files)
        {
            if (total <= _maxBytes)
            {
                break;
            }

            if (!SamePath(file.FullName, keep) && TryDelete(file.FullName))
            {
                total -= file.Length;
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryTouch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only affects which entries are trimmed first.
        }
    }
}
