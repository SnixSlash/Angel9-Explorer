using System.Buffers.Binary;
using System.Text;
using Angel9.Formats.Imaging;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>A texture to put into a synthetic dictionary or pool, with its levels as linear elements.</summary>
internal sealed record SyntheticTexture(string? Name, ulong? Key, int Format, int Width, int Height, int Mips, byte[][] Levels)
{
    public int Depth { get; init; } = 1;

    public int Dimension { get; init; } = 1;

    public byte TileMode { get; init; } = 5;

    public DxgiFormatInfo Info => DxgiFormats.Get(Format);
}

/// <summary>Builders for synthetic texture data laid out the way other tools describe it.</summary>
internal static class TextureTestData
{
    public const int Rgba8 = 28;
    public const int Bc1 = 71;

    /// <summary>RGBA8 levels where each texel encodes its own position: (x, y, mip, 255).</summary>
    public static SyntheticTexture Gradient(string name, int width, int height, int mips)
    {
        byte[][] levels = new byte[mips][];
        for (int m = 0; m < mips; m++)
        {
            int w = Math.Max(1, width >> m), h = Math.Max(1, height >> m);
            levels[m] = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = ((y * w) + x) * 4;
                    levels[m][o] = (byte)x;
                    levels[m][o + 1] = (byte)y;
                    levels[m][o + 2] = (byte)(m * 40);
                    levels[m][o + 3] = 255;
                }
            }
        }

        return new SyntheticTexture(name, null, Rgba8, width, height, mips, levels);
    }

    /// <summary>BC1 levels where every 4x4 block is one solid colour taken from its block position.</summary>
    public static SyntheticTexture SolidBlocks(string? name, int width, int height, int mips, ulong? key = null)
    {
        byte[][] levels = new byte[mips][];
        for (int m = 0; m < mips; m++)
        {
            int bw = (Math.Max(1, width >> m) + 3) / 4, bh = (Math.Max(1, height >> m) + 3) / 4;
            levels[m] = new byte[bw * bh * 8];
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    ushort colour = BlockColour(bx, by, m);
                    Span<byte> block = levels[m].AsSpan(((by * bw) + bx) * 8, 8);
                    BinaryPrimitives.WriteUInt16LittleEndian(block, colour);
                    BinaryPrimitives.WriteUInt16LittleEndian(block[2..], colour);
                }
            }
        }

        return new SyntheticTexture(name, key, Bc1, width, height, mips, levels);
    }

    /// <summary>The RGB565 colour of a <see cref="SolidBlocks"/> block.</summary>
    public static ushort BlockColour(int bx, int by, int mip) => (ushort)(((bx & 31) << 11) | ((by & 63) << 5) | ((mip * 3) & 31));

    /// <summary>Places levels into a tiled allocation the way <paramref name="layout"/> reads them back.</summary>
    public static byte[] Tile(TextureLayout layout, IReadOnlyList<byte[]> levels, int slice = 0, byte[]? allocation = null)
    {
        allocation ??= new byte[layout.SliceBytes];
        int size = layout.Format.ElementBytes;
        for (int m = 0; m < levels.Count; m++)
        {
            MipLevel level = layout.Mips[m];
            for (int y = 0; y < level.ElementsHigh; y++)
            {
                for (int x = 0; x < level.ElementsWide; x++)
                {
                    long offset = layout.ElementOffset(m, x, y, slice);
                    levels[m].AsSpan(((y * level.ElementsWide) + x) * size, size).CopyTo(allocation.AsSpan((int)offset));
                }
            }
        }

        return allocation;
    }

    /// <summary>
    /// A texture dictionary resource. Returns the system and graphics parts; the page map
    /// gives one block per 64 KiB of each part.
    /// </summary>
    /// <param name="pageMapOffset">Where to put the page map (it may lie past the first block).</param>
    public static (byte[] System, byte[] Graphics) BuildDictionary(IReadOnlyList<SyntheticTexture> textures, int pageMapOffset = 0x40, TilingRules? rules = null)
    {
        int n = textures.Count;
        var graphics = new MemoryStream();
        var allocations = new List<(long Offset, long Length)>();
        foreach (SyntheticTexture texture in textures)
        {
            graphics.SetLength((graphics.Length + 4095) / 4096 * 4096);
            long offset = graphics.Length;
            if (texture.TileMode == 5)
            {
                TextureLayout layout = TextureLayout.Compute(texture.Info, texture.Width, texture.Height, texture.Mips, TextureLayout.SmallTile, texture.Depth, texture.Dimension == 3, rules);
                for (int slice = 0; slice < (texture.Dimension == 3 ? 1 : texture.Depth); slice++)
                {
                    graphics.Position = graphics.Length;
                    graphics.Write(Tile(layout, texture.Levels));
                }
            }
            else
            {
                graphics.Write(texture.Levels[0]);
            }

            allocations.Add((offset, graphics.Length - offset));
        }

        int hashes = Math.Max(pageMapOffset + 0x100, 0x200);
        int pointers = Align(hashes + (n * 4), 16);
        int records = Align(pointers + (n * 8), 16);
        int names = records + (n * TextureDictionary.RecordSize);
        var system = new byte[names + (n * 0x80) + 0x40];
        Span<byte> s = system;

        WriteU64(s, 0x08, 0x5000_0000UL + (ulong)pageMapOffset);
        WriteU64(s, 0x20, 0x5000_0000UL + (ulong)hashes);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x28..], (ushort)n);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x2A..], (ushort)n);
        WriteU64(s, 0x30, 0x5000_0000UL + (ulong)pointers);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x38..], (ushort)n);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x3A..], (ushort)n);

        int nameAt = names;
        for (int i = 0; i < n; i++)
        {
            SyntheticTexture texture = textures[i];
            int t = records + (i * TextureDictionary.RecordSize);
            WriteU64(s, pointers + (i * 8), 0x5000_0000UL + (ulong)t);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(hashes + (i * 4))..], Angel9.Core.Hashing.Joaat.HashName(texture.Name ?? string.Empty));

            int eb = texture.Info.ElementBytes;
            BinaryPrimitives.WriteUInt32LittleEndian(s[(t + 0x08)..], (uint)(allocations[i].Length / eb));
            BinaryPrimitives.WriteUInt16LittleEndian(s[(t + 0x0C)..], (ushort)eb);
            WriteU64(s, t + 0x18, 0x6000_0000UL + (ulong)allocations[i].Offset);
            WriteU64(s, t + 0x28, 0x5000_0000UL + (ulong)t + 0x50);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(t + 0x38)..], (ushort)texture.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(t + 0x3A)..], (ushort)texture.Height);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(t + 0x3C)..], (ushort)texture.Depth);
            s[t + 0x3E] = (byte)texture.Dimension;
            s[t + 0x3F] = (byte)texture.Format;
            s[t + 0x40] = texture.TileMode;
            s[t + 0x42] = (byte)texture.Mips;

            // Name descriptor: eight zero bytes then the name, or the keyed form.
            int descriptor = nameAt + 0x20;
            WriteU64(s, t + 0x30, 0x5000_0000UL + (ulong)descriptor);
            if (texture.Key is { } key)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(s[(descriptor - 16)..], 6);
                WriteU64(s, descriptor, 0x5000_0000UL + (ulong)descriptor - 11);
                WriteU64(s, descriptor + 8, key);
            }
            else
            {
                Encoding.UTF8.GetBytes(texture.Name!).CopyTo(s[(descriptor + 8)..]);
            }

            nameAt += 0x80;
        }

        // Page map: one block per 64 KiB of each part.
        s[pageMapOffset + 8] = (byte)Blocks(system.Length);
        s[pageMapOffset + 9] = (byte)Blocks((int)graphics.Length);
        return (system, graphics.ToArray());
    }

    public static int Blocks(int length) => Math.Max(1, (length + 65535) / 65536);

    /// <summary>
    /// An archive holding resources: each is 16 zero bytes, then its system part and then its
    /// graphics part as zlib streams of at most 64 KiB, each padded to 16 bytes.
    /// </summary>
    /// <param name="gapBeforeGraphics">Extra bytes to leave before the graphics blocks of the first resource.</param>
    public static (byte[] Bytes, long[] Offsets) BuildResourceArchive(IReadOnlyList<(byte[] System, byte[] Graphics)> resources, int gapBeforeGraphics = 0)
    {
        var stream = new MemoryStream();
        stream.Write("9FPR"u8);
        stream.Write(BitConverter.GetBytes(0x1000u));
        stream.Write(new byte[0x1000 - 8]);
        var offsets = new List<long>();
        for (int r = 0; r < resources.Count; r++)
        {
            Pad(stream, 4096);
            stream.Write(new byte[16]);
            offsets.Add(stream.Position);
            WriteBlocks(stream, resources[r].System);
            if (r == 0 && gapBeforeGraphics > 0)
            {
                stream.Write(Enumerable.Repeat((byte)0xEE, gapBeforeGraphics).ToArray());
                Pad(stream, 16);
            }

            if (resources[r].Graphics.Length > 0)
            {
                WriteBlocks(stream, resources[r].Graphics);
            }
        }

        return (stream.ToArray(), [.. offsets]);
    }

    private static void WriteBlocks(MemoryStream stream, byte[] data)
    {
        for (int position = 0; position < data.Length || position == 0; position += 65536)
        {
            int size = Math.Min(65536, data.Length - position);
            stream.Write(TestData.ZlibCompress(data.AsSpan(position, size)));
            Pad(stream, 16);
            if (data.Length == 0)
            {
                break;
            }
        }
    }

    private static void Pad(MemoryStream stream, int alignment) =>
        stream.Write(new byte[(int)((alignment - (stream.Position % alignment)) % alignment)]);

    /// <summary>Slices a pool stores for this texture: an array's depth, otherwise one.</summary>
    public static int PoolSlices(SyntheticTexture t) => t.Dimension is 1 && t.Depth > 1 ? t.Depth : 1;

    /// <summary>Slice <paramref name="slice"/> of a synthetic array: the texture's levels with each byte changed per slice.</summary>
    public static byte[][] ArraySliceLevels(SyntheticTexture t, int slice) =>
        [.. t.Levels.Select(level => level.Select(b => (byte)(b ^ ((slice + 1) * 37))).ToArray())];

    /// <summary>
    /// An array as real pools store it: each block of the one-slice layout (the tail tile, then
    /// each larger level) for every slice, before the next block.
    /// </summary>
    public static byte[] TileArrayLevelMajor(TextureLayout layout, SyntheticTexture t)
    {
        int slices = PoolSlices(t);
        byte[][] tiled = [.. Enumerable.Range(0, slices).Select(s => Tile(layout, ArraySliceLevels(t, s)))];
        byte[] result = new byte[layout.SliceBytes * slices];
        foreach ((long offset, long length) in Enumerable.Range(0, t.Mips).Select(layout.LevelRange).Distinct())
        {
            for (int s = 0; s < slices; s++)
            {
                tiled[s].AsSpan((int)offset, (int)length).CopyTo(result.AsSpan((int)((offset * slices) + (s * length))));
            }
        }

        return result;
    }

    /// <summary>A texture in a synthetic pool: its record fields and where its pixels go.</summary>
    /// <param name="Streamed">The record's streamed mips; null for the builder's default (none for a cube).</param>
    internal sealed record PoolTexture(SyntheticTexture Texture, uint Page, int Mode = 2, bool Unmapped = false, int? Streamed = null)
    {
        public int StreamedMips => Streamed ?? (Texture.Dimension == 2 ? 0 : Math.Min(Texture.Mips, 7));
    }

    /// <summary>The bytes a smaller copy of a synthetic pool cube is filled with: none of them may be read as the cube.</summary>
    public const byte CubeCopyMarker = 0x5A;

    /// <summary>
    /// A cube as real pools store it: a smaller copy for the mip tail and one more per streamed
    /// mip (here filled with <see cref="CubeCopyMarker"/>), each holding its faces one after
    /// another and padded to 64 KiB once a face's top level is 16 KiB; then the full cube, whose
    /// face f has <see cref="ArraySliceLevels"/>(t, f).
    /// </summary>
    public static byte[] TileCube(SyntheticTexture t, int streamed, int tileBytes, TilingRules? rules = null)
    {
        var data = new MemoryStream();
        int tail = t.Mips - streamed;
        for (int copy = 0; copy < streamed; copy++)
        {
            int width = Math.Max(1, t.Width >> (streamed - copy)), height = Math.Max(1, t.Height >> (streamed - copy));
            TextureLayout layout = TextureLayout.Compute(t.Info, width, height, tail + copy, tileBytes, rules: rules);
            long size = t.Depth * layout.SliceBytes;
            if ((long)t.Info.ElementsAcross(width) * t.Info.ElementsAcross(height) * t.Info.ElementBytes >= 16384)
            {
                size = (size + 65535) / 65536 * 65536;
            }

            data.Write(Enumerable.Repeat(CubeCopyMarker, (int)size).ToArray());
        }

        TextureLayout full = TextureLayout.Compute(t.Info, t.Width, t.Height, t.Mips, tileBytes, rules: rules);
        for (int face = 0; face < t.Depth; face++)
        {
            data.Write(Tile(full, ArraySliceLevels(t, face)));
        }

        return data.ToArray();
    }

    /// <summary>The tiled bytes of a pool texture, as the pool stores them.</summary>
    private static byte[] PoolBytes(PoolTexture entry, TilingRules? rules)
    {
        SyntheticTexture t = entry.Texture;
        int tile = ((entry.Mode >> 1) & 0xF) == 0 ? TextureLayout.LargeTile : TextureLayout.SmallTile;
        if (t.Dimension == 2)
        {
            return TileCube(t, entry.StreamedMips, tile, rules);
        }

        TextureLayout layout = TextureLayout.Compute(t.Info, t.Width, t.Height, t.Mips, tile, rules: rules);
        return PoolSlices(t) > 1 ? TileArrayLevelMajor(layout, t) : Tile(layout, t.Levels);
    }

    /// <summary>
    /// The stream of BCPack chunk <paramref name="index"/> in a synthetic pool: random symbols
    /// (bcpack-rs's synthetic encoder), whatever 64 KiB of blocks they decode to.
    /// </summary>
    public static byte[] BcPackChunkStream(Angel9.Formats.Textures.BcPack.BcPackMode mode, int index) =>
        BcPackEncoder.Synthetic(mode, (ulong)index + 1, 65536 / Angel9.Formats.Textures.BcPack.BcPackFormat.BlockBytes(mode), 400).Stream;

    /// <summary>
    /// A <c>.ttpf</c> pool: RDS5 chunk table, ETPF records and asset keys, then the virtual
    /// space split into 64 KiB chunks, alternately stored and zlib-compressed, except that
    /// chunks listed in <paramref name="bcPackChunks"/> are BCPack in <paramref name="bcPackMode"/>:
    /// their stream is <see cref="BcPackChunkStream"/>, and the space there holds what it decodes
    /// to (BC6H, which cannot be rebuilt, leaves the space as it was).
    /// </summary>
    public static byte[] BuildPool(
        IReadOnlyList<PoolTexture> textures,
        ISet<int>? bcPackChunks = null,
        uint version = 634,
        TilingRules? rules = null,
        Angel9.Formats.Textures.BcPack.BcPackMode bcPackMode = Angel9.Formats.Textures.BcPack.BcPackMode.Bc1)
    {
        int n = textures.Count;
        long virtualSize = 0;
        var tiled = new Dictionary<PoolTexture, byte[]>();
        foreach (PoolTexture entry in textures.Where(t => !t.Unmapped))
        {
            tiled[entry] = PoolBytes(entry, rules);
            virtualSize = Math.Max(virtualSize, ((long)entry.Page * 4096) + tiled[entry].Length);
        }

        virtualSize = (virtualSize + 65535) / 65536 * 65536;
        byte[] space = new byte[virtualSize];
        foreach (PoolTexture entry in textures.Where(t => !t.Unmapped))
        {
            tiled[entry].CopyTo(space.AsSpan((int)((long)entry.Page * 4096)));
        }

        // Chunks of 64 KiB from the first texture page on; the space before it holds nothing.
        long firstVirtual = textures.Where(t => !t.Unmapped).Min(t => (long)t.Page * 4096) / 65536 * 65536;
        var chunkData = new List<(byte[] Stored, long Virtual, int Codec)>();
        int bcPackCodec = bcPackMode switch
        {
            Angel9.Formats.Textures.BcPack.BcPackMode.Bc1 => 1,
            Angel9.Formats.Textures.BcPack.BcPackMode.Bc3 => 3,
            Angel9.Formats.Textures.BcPack.BcPackMode.Bc4 => 4,
            Angel9.Formats.Textures.BcPack.BcPackMode.Bc5 => 5,
            Angel9.Formats.Textures.BcPack.BcPackMode.Bc6H => 6,
            _ => 7,
        };
        for (long v = firstVirtual, i = 0; v < virtualSize; v += 65536, i++)
        {
            if (bcPackChunks?.Contains((int)i) == true)
            {
                byte[] stream = BcPackChunkStream(bcPackMode, (int)i);
                if (Angel9.Formats.Textures.BcPack.BcPackDecoder.CanRebuild(bcPackMode))
                {
                    Angel9.Formats.Textures.BcPack.BcPackDecoder.Decode(bcPackMode, stream, stream.Length, 65536).Data.CopyTo(space, v);
                }

                chunkData.Add((stream, v, bcPackCodec));
                continue;
            }

            byte[] raw = space.AsSpan((int)v, 65536).ToArray();
            int codec = i % 2 == 0 ? 0 : 8;
            chunkData.Add((codec == 8 ? TestData.ZlibCompress(raw) : raw, v, codec));
        }

        int entries = chunkData.Count + 2;
        long tableEnd = 24 + ((entries - 1) * 8L);
        long etpf = (tableEnd + 255) / 256 * 256;
        long etpfEnd = etpf + 16 + (n * 16) + (n * 8);
        long dataStart = (etpfEnd + 255) / 256 * 256;

        var file = new MemoryStream();
        file.SetLength(dataStart);
        var table = new List<ulong>();
        file.Position = dataStart;
        foreach ((byte[] stored, long virtualOffset, int codec) in chunkData)
        {
            long start = file.Position;
            file.Write(stored);
            int pad = (int)((256 - (file.Position % 256)) % 256);
            file.Write(new byte[pad]);
            table.Add(((ulong)start / 256) | ((ulong)codec << 26) | (((ulong)virtualOffset / 4096) << 30) | ((ulong)pad << 52));
        }

        table.Add(((ulong)file.Length / 256) | (((ulong)virtualSize / 4096) << 30));

        byte[] bytes = file.ToArray();
        Span<byte> b = bytes;
        "RDS5"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], (uint)entries);
        BinaryPrimitives.WriteUInt64LittleEndian(b[8..], (ulong)virtualSize | (0x16UL << 56));
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..], (uint)(etpf / 256));
        for (int i = 0; i < table.Count; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b[(24 + (i * 8))..], table[i]);
        }

        "ETPF"u8.CopyTo(b[(int)etpf..]);
        BinaryPrimitives.WriteUInt32LittleEndian(b[((int)etpf + 4)..], version);
        BinaryPrimitives.WriteUInt32LittleEndian(b[((int)etpf + 8)..], (uint)n);
        BinaryPrimitives.WriteUInt32LittleEndian(b[((int)etpf + 12)..], (uint)(n * 24));
        for (int i = 0; i < n; i++)
        {
            PoolTexture entry = textures[i];
            SyntheticTexture t = entry.Texture;
            int record = (int)etpf + 16 + (i * 16);
            int streamed = entry.StreamedMips;
            uint u0 = (uint)(t.Width - 1) | ((uint)(t.Height - 1) << 14) | ((uint)(t.Mips - streamed) << 28);
            uint u1 = (uint)streamed | ((uint)t.Format << 3) | ((uint)(t.Depth - 1) << 10) | ((uint)t.Dimension << 21) | ((uint)entry.Mode << 23);
            uint u2 = entry.Unmapped ? 0x1FFFFFu : entry.Page;
            BinaryPrimitives.WriteUInt32LittleEndian(b[record..], u0);
            BinaryPrimitives.WriteUInt32LittleEndian(b[(record + 4)..], u1);
            BinaryPrimitives.WriteUInt32LittleEndian(b[(record + 8)..], u2);
            BinaryPrimitives.WriteUInt64LittleEndian(b[((int)etpf + 16 + (n * 16) + (i * 8))..], t.Key ?? (ulong)(0xABC0 + i));
        }

        return bytes;
    }

    private static void WriteU64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], value);

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;
}
