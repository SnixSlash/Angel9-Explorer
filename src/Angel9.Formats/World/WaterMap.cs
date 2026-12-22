using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;

namespace Angel9.Formats.World;

/// <summary>Which part of its box a water quad covers.</summary>
public enum WaterQuadShape : byte
{
    /// <summary>The whole rectangle.</summary>
    Rectangle = 0,

    /// <summary>The right triangle with its right angle at the south-west corner (min X, min Y).</summary>
    SouthWest = 1,

    /// <summary>The right angle at the north-west corner (min X, max Y).</summary>
    NorthWest = 2,

    /// <summary>The right angle at the north-east corner (max X, max Y).</summary>
    NorthEast = 3,

    /// <summary>The right angle at the south-east corner (max X, min Y).</summary>
    SouthEast = 4,
}

/// <summary>
/// One flat piece of open water (<c>WaterQuad</c>): an axis-aligned box in world metres, or a
/// right triangle cut from it, at height <see cref="Z"/>. 24 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct WaterQuad(float MinX, float MinY, float MaxX, float MaxY, float Z, WaterQuadShape Shape, byte Reserved1 = 0, ushort Reserved2 = 0)
{
    public const int Size = 24;

    /// <summary>The sea's height: every sea quad lies at it.</summary>
    public const float SeaLevel = 0.3f;

    /// <summary>Whether a point (in world metres) is on this water, seen from above.</summary>
    public bool Contains(float x, float y)
    {
        if (x < MinX || x > MaxX || y < MinY || y > MaxY)
        {
            return false;
        }

        float u = (x - MinX) / Math.Max(MaxX - MinX, 1e-6f), v = (y - MinY) / Math.Max(MaxY - MinY, 1e-6f);
        return Shape switch
        {
            WaterQuadShape.SouthWest => u + v <= 1,
            WaterQuadShape.NorthWest => u <= v,
            WaterQuadShape.NorthEast => u + v >= 1,
            WaterQuadShape.SouthEast => u >= v,
            _ => true,
        };
    }

    /// <summary>The corners it covers, counter-clockwise seen from above: four for a rectangle, three for a triangle.</summary>
    public Vector2[] Corners()
    {
        Vector2 sw = new(MinX, MinY), se = new(MaxX, MinY), ne = new(MaxX, MaxY), nw = new(MinX, MaxY);
        return Shape switch
        {
            WaterQuadShape.SouthWest => [sw, se, nw],
            WaterQuadShape.NorthWest => [sw, ne, nw],
            WaterQuadShape.NorthEast => [se, ne, nw],
            WaterQuadShape.SouthEast => [sw, se, ne],
            _ => [sw, se, ne, nw],
        };
    }
}

/// <summary>
/// The game's open water: the sea, lakes and ponds as flat quads (<c>WaterData</c> in one PSIN
/// file in levels.rpf; checked on the full install, see docs/format-notes.md). Rivers, canals and
/// pools are not here: they are map models drawn with the water render bucket.
/// </summary>
public sealed class WaterMap(WaterQuad[] quads)
{
    private const string Extension = ".e9water";
    private const int FormatVersion = 1;
    private static ReadOnlySpan<byte> Magic => "E9WA"u8;

    /// <summary>Where the water file was on the full install (2026-11-27): looked at first.</summary>
    private const long KnownOffset = 0x11BB2FE000;

    public static readonly uint WaterDataStruct = H("WaterData");
    public static readonly uint WaterQuadStruct = H("WaterQuad");

    public static WaterMap Empty { get; } = new([]);

    public WaterQuad[] Quads { get; } = quads;

    /// <summary>The water height at a point, if it is on open water (the highest quad there).</summary>
    public float? HeightAt(float x, float y)
    {
        float? best = null;
        foreach (WaterQuad quad in Quads)
        {
            if (quad.Contains(x, y) && (best is null || quad.Z > best))
            {
                best = quad.Z;
            }
        }

        return best;
    }

    /// <summary>Reads the quads of a decoded PSIN water file, by the field names in its own schema.</summary>
    /// <exception cref="InvalidDataException">It is not a water file.</exception>
    public static WaterMap Read(ReadOnlyMemory<byte> psin)
    {
        MetaDocument document = PsinFile.Read(psin).Document ?? throw new InvalidDataException("The PSIN file has no schema.");
        if (!document.Structs.TryGetValue(WaterQuadStruct, out MetaStruct? layout) || document.Blocks.FirstOrDefault(b => b.Type == WaterQuadStruct) is not { } block)
        {
            throw new InvalidDataException("The PSIN file holds no water quads.");
        }

        int Offset(string name, int fallback) => layout.Fields.FirstOrDefault(f => f.NameHash == H(name)) is { } field ? (int)field.Offset : fallback;
        int minX = Offset("minX", 0), minY = Offset("minY", 2), maxX = Offset("maxX", 4), maxY = Offset("maxY", 6), z = Offset("z", 0x18), type = Offset("Type", 0x1C);
        int size = (int)layout.Size;
        ReadOnlySpan<byte> data = block.Data.Span;
        var quads = new List<WaterQuad>(data.Length / Math.Max(1, size));
        for (int at = 0; size > 0 && at + size <= data.Length; at += size)
        {
            ReadOnlySpan<byte> r = data.Slice(at, size);
            short x0 = BinaryPrimitives.ReadInt16LittleEndian(r[minX..]), y0 = BinaryPrimitives.ReadInt16LittleEndian(r[minY..]);
            short x1 = BinaryPrimitives.ReadInt16LittleEndian(r[maxX..]), y1 = BinaryPrimitives.ReadInt16LittleEndian(r[maxY..]);
            if (x1 <= x0 || y1 <= y0)
            {
                continue;
            }

            quads.Add(new WaterQuad(x0, y0, x1, y1, BinaryPrimitives.ReadSingleLittleEndian(r[z..]), (WaterQuadShape)Math.Min(r[type], (byte)4)));
        }

        return new WaterMap([.. quads]);
    }

    /// <summary>The water of a game's levels archive: from the cache, or found and read, then cached. Empty if there is none.</summary>
    public static WaterMap LoadOrFind(string levelsArchive, string? cacheDirectory, ScanCache? scanCache, CancellationToken cancellationToken = default)
    {
        FileStamp stamp = FileStamp.Of(levelsArchive);
        string? file = cacheDirectory is null ? null : Path.Combine(cacheDirectory, Key(levelsArchive) + Extension);
        if (file is not null && TryLoad(file, stamp) is { } cached)
        {
            return cached;
        }

        WaterMap water = Find(levelsArchive, scanCache, cancellationToken) ?? Empty;
        if (file is not null)
        {
            try
            {
                Save(water, file, stamp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Found again next time.
            }
        }

        return water;
    }

    /// <summary>
    /// Finds the water file among an archive's PSIN entries (where it was on the full install
    /// first, then any whose first block names the water quad struct) and reads it.
    /// </summary>
    public static WaterMap? Find(string archivePath, ScanCache? scanCache, CancellationToken cancellationToken = default)
    {
        using var source = new FileByteSource(archivePath);
        ArchiveIndex index = ArchiveIndexer.Load(source, scanCache, namer: new ContentNamer()).Index;
        var decoder = new EntryDecoder(source);
        Span<byte> marker = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(marker, WaterQuadStruct);
        foreach (ArchiveEntry entry in index.Entries.Where(e => e.Kind == FileKind.Psin).OrderBy(e => e.Offset == KnownOffset ? 0 : 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (entry.Chunks.Length == 0 || (entry.Offset != KnownOffset && decoder.DecodeChunk(entry.Chunks[0]).IndexOf(marker) < 0))
                {
                    continue;
                }

                using var bytes = new MemoryStream();
                decoder.CopyTo(entry, bytes, cancellationToken);
                if (Read(bytes.ToArray()) is { Quads.Length: > 0 } water)
                {
                    return water;
                }
            }
            catch (InvalidDataException)
            {
                // Not this one.
            }
        }

        return null;
    }

    private static string Key(string path)
    {
        string full = Path.GetFullPath(path);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static WaterMap? TryLoad(string file, FileStamp stamp)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            byte[] bytes = File.ReadAllBytes(file);
            if (bytes.Length < 28 || !bytes.AsSpan(0, 4).SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) != FormatVersion
                || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) != stamp.Length || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16)) != stamp.LastWriteTimeUtc.Ticks)
            {
                return null;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24));
            if (count < 0 || 28 + ((long)count * WaterQuad.Size) != bytes.Length)
            {
                return null;
            }

            return new WaterMap(MemoryMarshal.Cast<byte, WaterQuad>(bytes.AsSpan(28)).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Save(WaterMap water, string file, FileStamp stamp)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        byte[] bytes = new byte[28 + (water.Quads.Length * WaterQuad.Size)];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), FormatVersion);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), stamp.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), stamp.LastWriteTimeUtc.Ticks);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), water.Quads.Length);
        MemoryMarshal.AsBytes(water.Quads.AsSpan()).CopyTo(bytes.AsSpan(28));
        string temporary = file + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, file, overwrite: true);
    }

    private static uint H(string name) => Joaat.Hash(Encoding.UTF8.GetBytes(name));
}
