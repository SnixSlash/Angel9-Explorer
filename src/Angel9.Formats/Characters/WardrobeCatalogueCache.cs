using System.Security.Cryptography;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Characters;

/// <summary>
/// Keeps each archive's wardrobe catalogue on disk (its names and indexes, 2.4 MB for
/// packs.rpf), so the next session has it at once without reading 2,715 wardrobes. A file is used
/// only while the archive's path, size and time match.
/// </summary>
public sealed class WardrobeCatalogueCache(string directory)
{
    private const string Extension = ".a9wardrobe";
    private const int FormatVersion = 1;
    private static ReadOnlySpan<byte> Magic => "A9WD"u8;

    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "wardrobe-cache");

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>The cached catalogue, or one read from the archive and then cached if the archive did not change meanwhile.</summary>
    public static WardrobeCatalogue LoadOrBuild(FileByteSource archive, ArchiveIndex index, WardrobeCatalogueCache? cache, CancellationToken cancellationToken = default)
    {
        string path = Path.GetFullPath(archive.Path);
        FileStamp? before = TryStamp(path);
        if (cache is not null && before is { } stamp && cache.TryLoad(archive, index, path, stamp) is { } cached)
        {
            return cached;
        }

        WardrobeCatalogue catalogue = WardrobeCatalogue.Read(archive, index, cancellationToken: cancellationToken);
        if (cache is not null && before is { } start && index.IsComplete && TryStamp(path) == start)
        {
            cache.TrySave(path, start, catalogue);
        }

        return catalogue;
    }

    /// <summary>The catalogue kept for this version of the archive, or null.</summary>
    public WardrobeCatalogue? TryLoad(IByteSource archive, ArchiveIndex index, string archivePath, FileStamp stamp)
    {
        string file = FileFor(archivePath);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            using var reader = new BinaryReader(new MemoryStream(File.ReadAllBytes(file)), Encoding.UTF8);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion || reader.ReadInt32() != CarvingScanner.Version
                || !string.Equals(reader.ReadString(), archivePath, StringComparison.OrdinalIgnoreCase)
                || reader.ReadInt64() != stamp.Length || reader.ReadInt64() != stamp.LastWriteTimeUtc.Ticks)
            {
                return null; // another archive, another version of it, or an older format
            }

            int count = reader.Read7BitEncodedInt();
            var offsets = new long[count];
            var characters = new CharacterInfo[count];
            for (int i = 0; i < count; i++)
            {
                offsets[i] = reader.ReadInt64();
                string name = reader.ReadString();
                string? body = reader.ReadBoolean() ? reader.ReadString() : null;
                characters[i] = new CharacterInfo(offsets[i], name, body, reader.ReadBoolean());
            }

            ulong[] items = ReadArray(reader), outfits = ReadArray(reader), wornKeys = ReadArray(reader);
            var wornSlots = new int[reader.Read7BitEncodedInt()];
            for (int i = 0; i < wornSlots.Length; i++)
            {
                wornSlots[i] = reader.Read7BitEncodedInt();
            }

            if (wornSlots.Length != wornKeys.Length || wornSlots.Any(s => (uint)s >= (uint)count))
            {
                throw new InvalidDataException("The cached indexes do not fit together.");
            }

            return WardrobeCatalogue.FromIndexes(archive, index, offsets, characters, items, outfits, wornKeys, wornSlots);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException or OverflowException)
        {
            TryDelete(file);
            return null;
        }
    }

    public bool TrySave(string archivePath, FileStamp stamp, WardrobeCatalogue catalogue)
    {
        string file = FileFor(archivePath);
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(CarvingScanner.Version);
                writer.Write(archivePath);
                writer.Write(stamp.Length);
                writer.Write(stamp.LastWriteTimeUtc.Ticks);
                writer.Write7BitEncodedInt(catalogue.BySlot.Length);
                foreach (CharacterInfo character in catalogue.BySlot)
                {
                    writer.Write(character.EntryOffset);
                    writer.Write(character.Name);
                    writer.Write(character.Body is not null);
                    if (character.Body is { } body)
                    {
                        writer.Write(body);
                    }

                    writer.Write(character.Named);
                }

                WriteArray(writer, catalogue.ItemIndex);
                WriteArray(writer, catalogue.OutfitIndex);
                WriteArray(writer, catalogue.WornKeys);
                writer.Write7BitEncodedInt(catalogue.WornSlots.Length);
                foreach (int slot in catalogue.WornSlots)
                {
                    writer.Write7BitEncodedInt(slot);
                }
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

    /// <summary>Deletes every cached catalogue.</summary>
    public void Clear()
    {
        if (System.IO.Directory.Exists(Directory))
        {
            foreach (string file in System.IO.Directory.GetFiles(Directory, "*" + Extension))
            {
                TryDelete(file);
            }
        }
    }

    private static ulong[] ReadArray(BinaryReader reader)
    {
        var values = new ulong[reader.Read7BitEncodedInt()];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = reader.ReadUInt64();
        }

        return values;
    }

    private static void WriteArray(BinaryWriter writer, ulong[] values)
    {
        writer.Write7BitEncodedInt(values.Length);
        foreach (ulong value in values)
        {
            writer.Write(value);
        }
    }

    private string FileFor(string fullArchivePath)
    {
        string key = OperatingSystem.IsWindows() ? fullArchivePath.ToUpperInvariant() : fullArchivePath;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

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

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for next time.
        }
    }
}
