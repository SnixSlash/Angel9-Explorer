using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Naming;

namespace Angel9.Formats.World;

/// <summary>
/// The game's height map of the land ("MHIU" in common.rpf): a grid over the map, stored row by row
/// with only each row's run of land cells, one byte each, quantised between the map's lowest and
/// highest height. Cells outside the runs are open water. Checked on the full install (see
/// docs/format-notes.md, Height map).
/// </summary>
public sealed class HeightMap
{
    private const int HeaderSize = 44;
    private const string Extension = ".e9height";
    private const int CacheVersion = 1;
    private static ReadOnlySpan<byte> Magic => "MHIU"u8;

    /// <summary>Where the height map was on the full install (2026-12-01): looked at first.</summary>
    private const long KnownOffset = 0x16E000;

    private readonly (int Start, int Count, int Offset)[] _rows;
    private readonly byte[] _cells;

    private HeightMap(int width, int height, Vector3 min, Vector3 max, (int, int, int)[] rows, byte[] cells)
    {
        Width = width;
        Height = height;
        Min = min;
        Max = max;
        _rows = rows;
        _cells = cells;
    }

    /// <summary>Cells across (west to east).</summary>
    public int Width { get; }

    /// <summary>Cells down (rows, south to north).</summary>
    public int Height { get; }

    /// <summary>The south-west corner of the grid and the lowest height a cell can hold.</summary>
    public Vector3 Min { get; }

    /// <summary>The north-east corner of the grid and the highest height a cell can hold.</summary>
    public Vector3 Max { get; }

    /// <summary>Metres per cell, east-west and north-south.</summary>
    public Vector2 CellSize => new((Max.X - Min.X) / Width, (Max.Y - Min.Y) / Height);

    /// <summary>Cells that hold a height (land).</summary>
    public int LandCells => _cells.Length;

    /// <summary>The stored height of a cell (column, row from the south), or NaN where there is no land.</summary>
    public float Cell(int column, int row)
    {
        if ((uint)row >= (uint)Height)
        {
            return float.NaN;
        }

        (int start, int count, int offset) = _rows[row];
        if (column < start || column >= start + count)
        {
            return float.NaN;
        }

        return Min.Z + (_cells[offset + column] * (Max.Z - Min.Z) / 255f);
    }

    /// <summary>The height at a point in world metres, blended between cell centres; NaN over water or off the map.</summary>
    public float HeightAt(float x, float y)
    {
        Vector2 cell = CellSize;
        float u = ((x - Min.X) / cell.X) - 0.5f, v = ((y - Min.Y) / cell.Y) - 0.5f;
        int c = (int)MathF.Floor(u), r = (int)MathF.Floor(v);
        float fu = u - c, fv = v - r;
        float h00 = Cell(c, r), h10 = Cell(c + 1, r), h01 = Cell(c, r + 1), h11 = Cell(c + 1, r + 1);
        if (float.IsNaN(h00) || float.IsNaN(h10) || float.IsNaN(h01) || float.IsNaN(h11))
        {
            // At the shore: the nearest cell, if it is land.
            return Cell((int)MathF.Round(u), (int)MathF.Round(v));
        }

        return float.Lerp(float.Lerp(h00, h10, fu), float.Lerp(h01, h11, fu), fv);
    }

    /// <summary>Reads a decoded MHIU file.</summary>
    /// <exception cref="InvalidDataException">It is not one, or its rows do not fit its cells.</exception>
    public static HeightMap Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderSize || !file.StartsWith(Magic))
        {
            throw new InvalidDataException("Not an MHIU height map.");
        }

        int width = BinaryPrimitives.ReadUInt16LittleEndian(file[6..]), height = BinaryPrimitives.ReadUInt16LittleEndian(file[8..]);
        var min = new Vector3(F(file, 12), F(file, 16), F(file, 20));
        var max = new Vector3(F(file, 24), F(file, 28), F(file, 32));
        int length = BinaryPrimitives.ReadInt32LittleEndian(file[36..]);
        int table = HeaderSize, data = table + (height * 8);
        if (width is < 1 or > 16384 || height is < 1 or > 16384 || data > file.Length || length != file.Length - HeaderSize
            || !(max.X > min.X && max.Y > min.Y && max.Z > min.Z))
        {
            throw new InvalidDataException("The height map's header does not fit its size.");
        }

        int cells = file.Length - data;
        var rows = new (int, int, int)[height];
        for (int r = 0; r < height; r++)
        {
            ReadOnlySpan<byte> entry = file.Slice(table + (r * 8), 8);
            int start = BinaryPrimitives.ReadUInt16LittleEndian(entry), count = BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
            if (count > 0 && (start + count > width || offset + start < 0 || offset + start + count > cells))
            {
                throw new InvalidDataException($"Row {r} of the height map runs outside its cells.");
            }

            rows[r] = (start, count, offset);
        }

        return new HeightMap(width, height, min, max, rows, file[data..].ToArray());
    }

    /// <summary>The height map of a game's common.rpf: from the cache, or found and read, then cached; null if there is none.</summary>
    public static HeightMap? LoadOrFind(string commonArchive, string? cacheDirectory, ScanCache? scanCache, CancellationToken cancellationToken = default)
    {
        FileStamp stamp = FileStamp.Of(commonArchive);
        string? file = cacheDirectory is null ? null : Path.Combine(cacheDirectory, Key(commonArchive) + Extension);
        if (file is not null && TryLoad(file, stamp) is { } cached)
        {
            return cached;
        }

        byte[]? bytes = Find(commonArchive, scanCache, cancellationToken);
        if (bytes is null)
        {
            return null;
        }

        HeightMap map = Read(bytes);
        if (file is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                byte[] stored = new byte[24 + bytes.Length];
                "E9HM"u8.CopyTo(stored);
                BinaryPrimitives.WriteInt32LittleEndian(stored.AsSpan(4), CacheVersion);
                BinaryPrimitives.WriteInt64LittleEndian(stored.AsSpan(8), stamp.Length);
                BinaryPrimitives.WriteInt64LittleEndian(stored.AsSpan(16), stamp.LastWriteTimeUtc.Ticks);
                bytes.CopyTo(stored, 24);
                File.WriteAllBytes(file + ".tmp", stored);
                File.Move(file + ".tmp", file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Found again next time.
            }
        }

        return map;
    }

    /// <summary>The decoded bytes of the first entry of an archive that starts with the MHIU magic (where it was on the full install first).</summary>
    public static byte[]? Find(string archivePath, ScanCache? scanCache, CancellationToken cancellationToken = default)
    {
        using var source = new FileByteSource(archivePath);
        ArchiveIndex index = ArchiveIndexer.Load(source, scanCache, namer: new ContentNamer()).Index;
        var decoder = new EntryDecoder(source);
        foreach (ArchiveEntry entry in index.Entries.Where(e => e.Kind is FileKind.Unknown or FileKind.ZlibStream).OrderBy(e => e.Offset == KnownOffset ? 0 : 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (entry.Chunks.Length == 0 || !decoder.DecodeChunk(entry.Chunks[0]).StartsWith(Magic))
                {
                    continue;
                }

                using var bytes = new MemoryStream();
                decoder.CopyTo(entry, bytes, cancellationToken);
                return bytes.ToArray();
            }
            catch (InvalidDataException)
            {
                // Not this one.
            }
        }

        return null;
    }

    private static HeightMap? TryLoad(string file, FileStamp stamp)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            byte[] stored = File.ReadAllBytes(file);
            if (stored.Length < 24 + HeaderSize || !stored.AsSpan(0, 4).SequenceEqual("E9HM"u8) || BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(4)) != CacheVersion
                || BinaryPrimitives.ReadInt64LittleEndian(stored.AsSpan(8)) != stamp.Length || BinaryPrimitives.ReadInt64LittleEndian(stored.AsSpan(16)) != stamp.LastWriteTimeUtc.Ticks)
            {
                return null;
            }

            return Read(stored.AsSpan(24));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static string Key(string path)
    {
        string full = Path.GetFullPath(path);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static float F(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
}
