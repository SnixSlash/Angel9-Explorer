using System.Security.Cryptography;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.Compression;
using Angel9.Core.IO;

namespace Angel9.Formats.Textures;

/// <summary>
/// Saved <see cref="ArchiveTextureUsage"/> results, one file per archive, kept like the scan
/// cache: an entry is used only while the archive's path, size and modification time match, and
/// only if it was made by the same harvester, scanner and namer versions (entries are found by
/// their offsets, which a different scan could change). Failing to read or write is never an
/// error: the caller just harvests again.
/// </summary>
public sealed class TextureUsageCache(string directory)
{
    private const string Extension = ".e9use";
    private const int FormatVersion = 3;
    private static ReadOnlySpan<byte> Magic => "E9TU"u8;

    /// <summary>Where the cache is kept unless told otherwise.</summary>
    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "usage-cache");

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>
    /// The archive's cached usage, or a fresh harvest that is then cached if the archive did not
    /// change meanwhile. <paramref name="fromCache"/> says which.
    /// </summary>
    /// <param name="cache">Null to always harvest and keep nothing.</param>
    /// <param name="namerVersion">The version of the namer the index was labelled with (see <see cref="IEntryNamer.Version"/>).</param>
    public static ArchiveTextureUsage LoadOrHarvest(
        FileByteSource archive,
        ArchiveIndex index,
        TextureUsageCache? cache,
        int namerVersion,
        out bool fromCache,
        IProgress<UsageProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxThreads = 0)
    {
        FileStamp? before = TryStamp(archive);
        if (cache is not null && before is { } stamp && cache.TryLoad(archive.Path, stamp, namerVersion) is { } cached)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        ArchiveTextureUsage usage = ArchiveTextureUsage.Harvest(archive, index, Path.GetFullPath(archive.Path), before ?? default, progress, cancellationToken, maxThreads);
        if (cache is not null && before is { } start && index.IsComplete && TryStamp(archive) == start)
        {
            cache.TrySave(usage, namerVersion);
        }

        return usage;
    }

    /// <summary>The cached usage for this exact version of the archive, or null. A damaged file is deleted.</summary>
    public ArchiveTextureUsage? TryLoad(string archivePath, FileStamp stamp, int namerVersion)
    {
        string archive = Path.GetFullPath(archivePath);
        string file = FileFor(archive);
        byte[] data;
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            data = File.ReadAllBytes(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            ArchiveTextureUsage? usage = Parse(data, archive, stamp, namerVersion, out bool damaged);
            if (damaged)
            {
                TryDelete(file);
            }

            return usage;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException or IndexOutOfRangeException)
        {
            TryDelete(file);
            return null;
        }
    }

    /// <summary>Saves the usage of one archive; returns false if nothing was written.</summary>
    public bool TrySave(ArchiveTextureUsage usage, int namerVersion)
    {
        string file = FileFor(Path.GetFullPath(usage.ArchivePath));
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllBytes(partial, Serialize(usage, namerVersion));
            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    /// <summary>Deletes every cached file and returns how many there were.</summary>
    public int Clear()
    {
        int count = 0;
        try
        {
            if (System.IO.Directory.Exists(Directory))
            {
                foreach (string file in System.IO.Directory.GetFiles(Directory, "*" + Extension))
                {
                    count += TryDelete(file) ? 1 : 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Whatever could be deleted is gone.
        }

        return count;
    }

    private string FileFor(string fullArchivePath)
    {
        string key = OperatingSystem.IsWindows() ? fullArchivePath.ToUpperInvariant() : fullArchivePath;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

    private static byte[] Serialize(ArchiveTextureUsage usage, int namerVersion)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(ArchiveTextureUsage.Version);
            writer.Write(CarvingScanner.Version);
            writer.Write(namerVersion);
            writer.Write(Path.GetFullPath(usage.ArchivePath));
            writer.Write(usage.Stamp.Length);
            writer.Write(usage.Stamp.LastWriteTimeUtc.Ticks);
            writer.Write(usage.ResourcesRead);
            writer.Write(usage.ResourcesFailed);

            WriteStrings(writer, usage.Names);
            writer.Write7BitEncodedInt(usage.Parameters.Count);
            foreach (uint parameter in usage.Parameters)
            {
                writer.Write(parameter);
            }

            writer.Write7BitEncodedInt(usage.Keys.Count);
            for (int i = 0; i < usage.Keys.Count; i++)
            {
                writer.Write(usage.Keys[i]);
                writer.Write(usage.Hashes[i]);
                writer.Write7BitEncodedInt(usage.TextureNames[i] + 1);
                writer.Write7BitEncodedInt(usage.TextureParameters[i]);
            }

            WriteStrings(writer, usage.EmbeddedNames);
            WriteStrings(writer, usage.GuessedNames);
            writer.Write7BitEncodedInt(usage.Refs.Count);
            writer.Write7BitEncodedInt(usage.Models.Count);
            long previous = 0;
            foreach (UsageModel model in usage.Models)
            {
                // Models are in archive order, so offset deltas stay short.
                writer.Write7BitEncodedInt64(model.EntryOffset - previous);
                writer.Write7BitEncodedInt(model.Drawable);
                writer.Write(model.Name);
                writer.Write7BitEncodedInt(model.RefCount);
                previous = model.EntryOffset;
                foreach (UsageRef reference in usage.RefsOf(model))
                {
                    writer.Write7BitEncodedInt(reference.Texture);
                }
            }
        }

        uint checksum = Adler32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        stream.Write(BitConverter.GetBytes(checksum));
        return stream.ToArray();
    }

    private static ArchiveTextureUsage? Parse(byte[] data, string archive, FileStamp stamp, int namerVersion, out bool damaged)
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
        using var reader = new BinaryReader(new MemoryStream(data, Magic.Length, bodyLength - Magic.Length), Encoding.UTF8);
        if (reader.ReadInt32() != FormatVersion
            || reader.ReadInt32() != ArchiveTextureUsage.Version
            || reader.ReadInt32() != CarvingScanner.Version
            || reader.ReadInt32() != namerVersion
            || !SamePath(reader.ReadString(), archive)
            || reader.ReadInt64() != stamp.Length
            || reader.ReadInt64() != stamp.LastWriteTimeUtc.Ticks)
        {
            return null;
        }

        int resources = reader.ReadInt32();
        int failed = reader.ReadInt32();
        string[] names = ReadStrings(reader, bodyLength);
        uint[] parameters = new uint[Count(reader, bodyLength)];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = reader.ReadUInt32();
        }

        int textureCount = Count(reader, bodyLength);
        ulong[] keys = new ulong[textureCount];
        uint[] hashes = new uint[textureCount];
        int[] textureNames = new int[textureCount];
        int[] textureParameters = new int[textureCount];
        for (int i = 0; i < textureCount; i++)
        {
            keys[i] = reader.ReadUInt64();
            hashes[i] = reader.ReadUInt32();
            textureNames[i] = reader.Read7BitEncodedInt() - 1;
            textureParameters[i] = reader.Read7BitEncodedInt();
            if (textureNames[i] < -1 || textureNames[i] >= names.Length || (uint)textureParameters[i] >= parameters.Length)
            {
                throw new InvalidDataException("A cached texture is out of range.");
            }
        }

        string[] embedded = ReadStrings(reader, bodyLength);
        string[] guessed = ReadStrings(reader, bodyLength);
        // Sized up front: the full game's largest archive has ten million references.
        var refs = new UsageRef[Count(reader, bodyLength)];
        var models = new UsageModel[Count(reader, bodyLength)];
        int filled = 0;
        long offset = 0;
        for (int i = 0; i < models.Length; i++)
        {
            offset += reader.Read7BitEncodedInt64();
            int drawable = reader.Read7BitEncodedInt();
            string name = reader.ReadString();
            int count = Count(reader, bodyLength);
            if (count > refs.Length - filled)
            {
                throw new InvalidDataException("The cached models list more references than there are.");
            }

            models[i] = new UsageModel(offset, drawable, name, filled, count);
            for (int r = 0; r < count; r++)
            {
                var reference = new UsageRef(reader.Read7BitEncodedInt());
                if ((uint)reference.Texture >= textureCount)
                {
                    throw new InvalidDataException("A cached texture reference is out of range.");
                }

                refs[filled++] = reference;
            }
        }

        if (filled != refs.Length || reader.BaseStream.Position != reader.BaseStream.Length)
        {
            throw new InvalidDataException("The cached usage does not add up.");
        }

        return new ArchiveTextureUsage(archive, stamp, models, refs, keys, hashes, textureNames, textureParameters, names, parameters, embedded, guessed, resources, failed);
    }

    private static void WriteStrings(BinaryWriter writer, IReadOnlyList<string> strings)
    {
        writer.Write7BitEncodedInt(strings.Count);
        foreach (string text in strings)
        {
            writer.Write(text);
        }
    }

    private static string[] ReadStrings(BinaryReader reader, int limit)
    {
        string[] strings = new string[Count(reader, limit)];
        for (int i = 0; i < strings.Length; i++)
        {
            strings[i] = reader.ReadString();
        }

        return strings;
    }

    private static int Count(BinaryReader reader, int limit)
    {
        int count = reader.Read7BitEncodedInt();
        return count >= 0 && count <= limit ? count : throw new InvalidDataException("A cached count is out of range.");
    }

    private static FileStamp? TryStamp(FileByteSource archive)
    {
        try
        {
            FileStamp stamp = FileStamp.Of(archive.Path);
            return stamp.Length == archive.Length ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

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
}
