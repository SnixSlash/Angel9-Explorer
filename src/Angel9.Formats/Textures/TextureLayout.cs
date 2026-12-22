// The tiling patterns, mip placement and mip-tail rules are ported from OpenRPF9
// (https://github.com/shrewbrewsh/OpenRPF9, TextureTools.cs and TtpfReader.cs), MIT licence,
// Copyright (c) 2026 ShrewBrew. See THIRD-PARTY-NOTICES.md. OpenRPF9 derives them from
// AMD's address library. Checked against the full game here (docs/format-notes.md, Textures).

namespace Angel9.Formats.Textures;

/// <summary>Where one mip level sits inside a tiled allocation.</summary>
/// <param name="ElementsWide">Width of the level in elements (texels, or 4x4 blocks).</param>
/// <param name="PaddedWidth">Width in elements rounded up to whole tiles.</param>
/// <param name="Offset">Byte offset of the level inside one slice's allocation.</param>
/// <param name="TailX">Element offset of the level inside the shared mip-tail tile.</param>
public sealed record MipLevel(
    int Index,
    int Width,
    int Height,
    int ElementsWide,
    int ElementsHigh,
    int PaddedWidth,
    long Offset,
    bool InTail,
    int TailX,
    int TailY);

/// <summary>
/// The memory layout of a texture tiled the way the Xbox Series GPU (AMD RDNA 2) stores it:
/// square-ish tiles of 4 KiB or 64 KiB in which element addresses interleave x and y bits.
/// The largest mips come last; small mips share one "tail" tile at the start.
/// </summary>
public sealed class TextureLayout
{
    public const int SmallTile = 4096;
    public const int LargeTile = 65536;

    private readonly sbyte[] _pattern;

    private TextureLayout(DxgiFormatInfo format, int tileBytes, bool volume, TilingRules rules, sbyte[] pattern)
    {
        Format = format;
        TileBytes = tileBytes;
        IsVolume = volume;
        Rules = rules;
        _pattern = pattern;
    }

    public DxgiFormatInfo Format { get; }

    public TilingRules Rules { get; }

    public int TileBytes { get; }

    public bool IsVolume { get; }

    /// <summary>Tile size in elements.</summary>
    public int TileWidth { get; private set; }

    public int TileHeight { get; private set; }

    /// <summary>Slices per tile; 1 unless this is a volume.</summary>
    public int TileDepth { get; private set; } = 1;

    /// <summary>
    /// Bytes of one array slice or cube face with all its mips; for a volume, of the whole volume.
    /// </summary>
    public long SliceBytes { get; private set; }

    public IReadOnlyList<MipLevel> Mips { get; private set; } = [];

    /// <summary>Bytes from one group of <see cref="TileDepth"/> volume slices to the next.</summary>
    private long VolumeStride { get; set; }

    /// <summary>
    /// Works out the layout. Throws <see cref="InvalidDataException"/> for sizes, mip counts or
    /// element sizes that the tiling rules do not cover.
    /// </summary>
    /// <param name="tileBytes"><see cref="SmallTile"/> or <see cref="LargeTile"/>.</param>
    /// <param name="depth">Slices of a volume; ignored otherwise.</param>
    /// <param name="rules">Which tiling patterns to assume; <see cref="TilingRules.Default"/> if null.</param>
    public static TextureLayout Compute(
        DxgiFormatInfo format,
        int width,
        int height,
        int mipCount,
        int tileBytes,
        int depth = 1,
        bool volume = false,
        TilingRules? rules = null)
    {
        rules ??= TilingRules.Default;
        int log = format.ElementBytes switch
        {
            1 => 0,
            2 => 1,
            4 => 2,
            8 => 3,
            16 => 4,
            _ => throw new InvalidDataException($"{format.Name} has an element size the tiling rules do not cover."),
        };

        if (tileBytes is not (SmallTile or LargeTile))
        {
            throw new InvalidDataException($"Tiles of {tileBytes} bytes are not supported.");
        }

        if (volume && tileBytes != SmallTile)
        {
            throw new InvalidDataException("Only volumes in 4 KiB tiles are supported.");
        }

        if (width is < 1 or > 16384 || height is < 1 or > 16384 || depth is < 1 or > 2048)
        {
            throw new InvalidDataException($"A {width}x{height}x{depth} texture is out of range.");
        }

        int largest = Math.Max(Math.Max(width, height), volume ? depth : 1);
        int maxMips = 1;
        for (int size = largest; size > 1; size >>= 1)
        {
            maxMips++;
        }

        if (mipCount < 1 || mipCount > maxMips)
        {
            throw new InvalidDataException($"{mipCount} mips is invalid for a {width}x{height} texture.");
        }

        sbyte[] pattern = volume ? TilingRules.Volume[log] : (tileBytes == SmallTile ? rules.Small : rules.Large)[log];
        var layout = new TextureLayout(format, tileBytes, volume, rules, pattern);

        int tailWidth, tailHeight, maxTail, originX, originY;
        if (volume)
        {
            (layout.TileWidth, layout.TileHeight, layout.TileDepth) = log switch
            {
                0 => (16, 16, 16),
                1 => (8, 16, 16),
                2 => (8, 16, 8),
                3 => (8, 8, 8),
                _ => (4, 8, 8),
            };
            (originX, originY) = log switch
            {
                0 => (8, 4),
                1 or 2 => (4, 4),
                3 => (4, 2),
                _ => (2, 2),
            };
            tailWidth = layout.TileWidth;
            tailHeight = layout.TileHeight / 2;
            maxTail = 5;
        }
        else
        {
            int halfBits = tileBytes == SmallTile ? 6 : 8;
            layout.TileWidth = 1 << (halfBits - (log / 2));
            layout.TileHeight = 1 << (halfBits - ((log + 1) / 2));
            (originX, originY) = log switch
            {
                0 => (16, 16),
                1 => (16, 8),
                2 => (8, 8),
                3 => (8, 4),
                _ => (4, 4),
            };
            tailWidth = layout.TileWidth / 2;
            tailHeight = layout.TileHeight;
            maxTail = tileBytes == SmallTile ? 8 : 12;
        }

        int block = format.BlockSize;
        int elementsWide = (width + block - 1) / block;
        int elementsHigh = (height + block - 1) / block;

        // Levels too small for a tile of their own share the tail, from the first one on.
        int firstTail = mipCount;
        var sizes = new long[mipCount];
        var padded = new int[mipCount];
        for (int m = 0; m < mipCount; m++)
        {
            int across = Math.Max(1, (elementsWide + (1 << m) - 1) >> m);
            int down = Math.Max(1, (elementsHigh + (1 << m) - 1) >> m);
            if (mipCount > 1 && across <= tailWidth && down <= tailHeight && mipCount - m <= maxTail)
            {
                firstTail = m;
                break;
            }

            padded[m] = RoundUp(across, layout.TileWidth);
            sizes[m] = (long)padded[m] * RoundUp(down, layout.TileHeight) * format.ElementBytes;
        }

        // The tail tile comes first, then the levels from the smallest to the largest.
        var offsets = new long[mipCount];
        long offset = firstTail < mipCount ? layout.TileBytes : 0;
        for (int m = firstTail - 1; m >= 0; m--)
        {
            offsets[m] = offset;
            offset = checked(offset + (sizes[m] * layout.TileDepth));
        }

        var mips = new MipLevel[mipCount];
        for (int m = 0; m < mipCount; m++)
        {
            int w = Math.Max(1, width >> m);
            int h = Math.Max(1, height >> m);
            int ew = (w + block - 1) / block;
            int eh = (h + block - 1) / block;
            if (m < firstTail)
            {
                mips[m] = new MipLevel(m, w, h, ew, eh, padded[m], offsets[m], InTail: false, 0, 0);
                continue;
            }

            // The level's place in the tail: its entry number, spread over x and y bits.
            int entry = maxTail - 1 - (m - firstTail);
            int tailOffset = entry > 6 ? 16 << entry : entry << 8;
            int tx = 0, ty = 0;
            for (int bit = 0; bit < 6; bit++)
            {
                tx |= ((tailOffset >> (9 + (2 * bit))) & 1) << bit;
                ty |= ((tailOffset >> (8 + (2 * bit))) & 1) << bit;
            }

            mips[m] = new MipLevel(m, w, h, ew, eh, layout.TileWidth, 0, InTail: true, tx * originX, ty * originY);
        }

        layout.Mips = mips;
        layout.VolumeStride = volume ? offset : 0;
        layout.SliceBytes = volume ? offset / layout.TileDepth * RoundUp(depth, layout.TileDepth) : offset;
        return layout;
    }

    /// <summary>Byte offset of element (x, y) of a level inside the allocation.</summary>
    /// <param name="slice">The slice of a volume; 0 otherwise (array slices are separate allocations).</param>
    public long ElementOffset(int mip, int x, int y, int slice = 0)
    {
        MipLevel level = Mips[mip];
        long tile = ((long)(y / TileHeight) * (level.PaddedWidth / TileWidth)) + (x / TileWidth);
        long address = Swizzle(x + level.TailX, y + level.TailY, slice);
        return ((long)(slice / TileDepth) * VolumeStride) + level.Offset + (tile * TileBytes) + address;
    }

    /// <summary>The byte range of the allocation that holds a level (for a tail level, the tail tile).</summary>
    public (long Offset, long Length) LevelRange(int mip)
    {
        MipLevel level = Mips[mip];
        if (level.InTail)
        {
            return (0, TileBytes);
        }

        long rows = ((long)level.ElementsHigh + TileHeight - 1) / TileHeight * TileHeight;
        return (level.Offset, (long)level.PaddedWidth * rows * Format.ElementBytes * TileDepth);
    }

    /// <summary>
    /// Copies one level out of a tiled allocation into rows of elements. The allocation holds
    /// one array slice (or the whole volume).
    /// </summary>
    /// <param name="dataStart">Where in the allocation <paramref name="allocation"/> begins, when only part of it was read.</param>
    /// <exception cref="InvalidDataException">The allocation is too small for the layout.</exception>
    public byte[] Detile(ReadOnlySpan<byte> allocation, int mip, int slice = 0, long dataStart = 0)
    {
        MipLevel level = Mips[mip];
        int size = Format.ElementBytes;
        byte[] linear = new byte[checked(level.ElementsWide * level.ElementsHigh * size)];

        // Address bits from x and from y never overlap, so each can be worked out once per column and row.
        long[] columns = new long[level.ElementsWide];
        for (int x = 0; x < columns.Length; x++)
        {
            columns[x] = ((long)(x / TileWidth) * TileBytes) + Swizzle(x + level.TailX, 0, 0);
        }

        for (int y = 0; y < level.ElementsHigh; y++)
        {
            long rowBase = ((long)(slice / TileDepth) * VolumeStride) + level.Offset - dataStart
                + ((long)(y / TileHeight) * (level.PaddedWidth / TileWidth) * TileBytes);
            long rowBits = Swizzle(0, y + level.TailY, slice);
            for (int x = 0; x < columns.Length; x++)
            {
                long source = rowBase + columns[x] + rowBits;
                if (source < 0 || source + size > allocation.Length)
                {
                    throw new InvalidDataException($"Mip {mip} reaches past the end of its {allocation.Length}-byte allocation.");
                }

                allocation.Slice((int)source, size).CopyTo(linear.AsSpan(((y * columns.Length) + x) * size));
            }
        }

        return linear;
    }

    private long Swizzle(int x, int y, int slice)
    {
        long address = 0;
        for (int bit = 0; bit < _pattern.Length; bit++)
        {
            int source = _pattern[bit];
            int value = source switch
            {
                > 100 => (slice >> (source - 101)) & 1,
                > 0 => (x >> (source - 1)) & 1,
                < 0 => (y >> (-source - 1)) & 1,
                _ => 0,
            };
            address |= (long)value << bit;
        }

        return address;
    }

    private static int RoundUp(int value, int multiple) => (value + multiple - 1) / multiple * multiple;
}
