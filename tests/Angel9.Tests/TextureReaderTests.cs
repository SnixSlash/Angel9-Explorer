using System.Buffers.Binary;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Imaging;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

public class ResourceAssemblerTests
{
    private static (MemoryByteSource Source, ArchiveIndex Index, long[] Offsets) Archive(IReadOnlyList<(byte[] System, byte[] Graphics)> resources, int gap = 0)
    {
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive(resources, gap);
        var source = new MemoryByteSource(bytes);
        return (source, CarvingScanner.Scan(source), offsets);
    }

    private static ArchiveEntry EntryAt(ArchiveIndex index, long offset) => index.Entries.Single(e => e.Offset == offset);

    [Fact]
    public void Joins_the_system_and_graphics_blocks()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary(
            [TextureTestData.Gradient("a", 256, 256, 9), TextureTestData.SolidBlocks("b", 512, 256, 10)]);
        Assert.True(graphics.Length > 65536); // several graphics blocks
        (MemoryByteSource source, ArchiveIndex index, long[] offsets) = Archive([(system, graphics)]);
        ArchiveEntry root = EntryAt(index, offsets[0]);
        Assert.Equal(FileKind.Resource, root.Kind);

        ResourceData data = ResourceAssembler.Assemble(source, index, root);

        Assert.Equal(system, data.System.ToArray());
        Assert.Equal(graphics, data.Graphics.ToArray());
        Assert.Empty(data.Notes);
    }

    [Fact]
    public void Finds_a_page_map_past_the_first_block()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 64, 64, 1)], pageMapOffset: 70_000);
        Assert.Equal(2, TextureTestData.Blocks(system.Length));
        (MemoryByteSource source, ArchiveIndex index, long[] offsets) = Archive([(system, graphics)]);

        ResourceData data = ResourceAssembler.Assemble(source, index, EntryAt(index, offsets[0]));

        Assert.Equal(system, data.System.ToArray());
        Assert.Equal(graphics, data.Graphics.ToArray());
    }

    [Fact]
    public void Stops_at_the_next_resource()
    {
        (byte[] System, byte[] Graphics) first = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 64, 64, 1)]);
        (byte[] System, byte[] Graphics) second = TextureTestData.BuildDictionary([TextureTestData.Gradient("b", 32, 32, 1)]);
        (MemoryByteSource source, ArchiveIndex index, long[] offsets) = Archive([first, second]);

        ResourceData a = ResourceAssembler.Assemble(source, index, EntryAt(index, offsets[0]));
        ResourceData b = ResourceAssembler.Assemble(source, index, EntryAt(index, offsets[1]));

        Assert.Equal(first.Graphics, a.Graphics.ToArray());
        Assert.Equal(second.System, b.System.ToArray());
        Assert.Equal(second.Graphics, b.Graphics.ToArray());
    }

    [Fact]
    public void A_gap_where_a_block_should_be_is_reported()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 64, 64, 1)]);
        (MemoryByteSource source, ArchiveIndex index, long[] offsets) = Archive([(system, graphics)], gap: 48);

        ResourceData data = ResourceAssembler.Assemble(source, index, EntryAt(index, offsets[0]));

        Assert.Equal(system, data.System.ToArray());
        Assert.Equal(0, data.Graphics.Length);
        Assert.Contains("uncompressed", Assert.Single(data.Notes));
    }

    [Fact]
    public void Something_that_is_not_a_resource_is_rejected()
    {
        SyntheticArchive archive = TestData.BuildArchive(TestData.Compressible(1000, seed: 1));
        var source = new MemoryByteSource(archive.Bytes);
        ArchiveIndex index = CarvingScanner.Scan(source);

        Assert.Throws<InvalidDataException>(() => ResourceAssembler.Assemble(source, index, index.Entries[0]));
    }

    [Fact]
    public void Pointers_map_by_subtracting_the_base()
    {
        var data = new ResourceData(new byte[0x100], new byte[0x100]);

        Assert.Equal(0x40, data.SystemOffset(0x5000_0040));
        Assert.Equal(0x80, data.GraphicsOffset(0x6000_0080));
        Assert.Throws<InvalidDataException>(() => data.SystemOffset(0x5000_0100));
        Assert.Throws<InvalidDataException>(() => data.SystemOffset(0x6000_0000));
        Assert.Throws<InvalidDataException>(() => data.GraphicsOffset(0x5000_0000));
    }
}

public class TextureDictionaryTests
{
    private static TextureDictionary Read(IReadOnlyList<SyntheticTexture> textures, TilingRules? rules = null)
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary(textures, rules: rules);
        return TextureDictionary.TryRead(new ResourceData(system, graphics))!;
    }

    [Fact]
    public void Lists_names_hashes_sizes_and_formats()
    {
        TextureDictionary dictionary = Read(
        [
            TextureTestData.Gradient("vehicle_paint", 64, 32, 7),
            TextureTestData.SolidBlocks(null, 256, 256, 9, key: 0x1E2C9340E14A7D07),
        ]);

        Assert.Equal(2, dictionary.Textures.Count);
        TextureInfo first = dictionary.Textures[0];
        Assert.Equal("vehicle_paint", first.Name);
        Assert.Equal(Joaat.HashName("vehicle_paint"), first.NameHash);
        Assert.Equal((64, 32, 7, "R8G8B8A8_UNORM"), (first.Width, first.Height, first.MipCount, first.Format.Name));
        Assert.Null(first.Problem);
        Assert.Null(first.Note);

        TextureInfo keyed = dictionary.Textures[1];
        Assert.Equal("texture_1E2C9340E14A7D07", keyed.Name);
        Assert.Equal(0x1E2C9340E14A7D07UL, keyed.AssetKey);
        Assert.Equal("BC1_UNORM", keyed.Format.Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)] // in the mip tail
    public void Decodes_rgba_levels_exactly(int mip)
    {
        SyntheticTexture texture = TextureTestData.Gradient("a", 64, 64, 7);
        TextureDictionary dictionary = Read([texture]);

        byte[] rgba = TextureExport.DecodeRgba(dictionary, dictionary.Textures[0], mip, TilingRules.Default);

        Assert.Equal(texture.Levels[mip], rgba);
    }

    [Fact]
    public void Decodes_block_compressed_levels()
    {
        TextureDictionary dictionary = Read([TextureTestData.SolidBlocks("b", 128, 64, 8)]);
        TextureInfo info = dictionary.Textures[0];

        byte[] rgba = TextureExport.DecodeRgba(dictionary, info, 1, TilingRules.Default); // 64x32

        foreach ((int x, int y) in new[] { (0, 0), (13, 7), (63, 31), (40, 20) })
        {
            ushort colour = TextureTestData.BlockColour(x / 4, y / 4, 1);
            int r = (colour >> 11) & 31, g = (colour >> 5) & 63, b = colour & 31;
            int o = ((y * 64) + x) * 4;
            Assert.Equal([(byte)((r << 3) | (r >> 2)), (byte)((g << 2) | (g >> 4)), (byte)((b << 3) | (b >> 2)), (byte)255], rgba[o..(o + 4)]);
        }
    }

    [Fact]
    public void Array_slices_are_stored_one_after_another()
    {
        SyntheticTexture texture = TextureTestData.Gradient("a", 32, 32, 2) with { Depth = 3 };
        TextureDictionary dictionary = Read([texture]);
        TextureInfo info = dictionary.Textures[0];

        Assert.Equal(TextureShape.Flat, info.Shape);
        Assert.Equal("Array (3)", info.ShapeText);
        Assert.Equal(texture.Levels[1], TextureExport.DecodeRgba(dictionary, info, 1, TilingRules.Default, slice: 2));
    }

    [Fact]
    public void An_odd_record_is_listed_with_its_problem_and_the_rest_still_work()
    {
        TextureDictionary dictionary = Read(
        [
            TextureTestData.Gradient("linear", 16, 16, 1) with { TileMode = 0 },
            TextureTestData.Gradient("fine", 16, 16, 1),
        ]);

        Assert.Contains("Tile mode 0", dictionary.Textures[0].Problem);
        Assert.False(dictionary.Textures[0].CanDecode);
        Assert.Throws<NotSupportedException>(() => TextureExport.DecodeRgba(dictionary, dictionary.Textures[0], 0, TilingRules.Default));
        Assert.True(dictionary.Textures[1].CanDecode);
    }

    [Fact]
    public void A_wrong_allocation_size_is_noted()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 64, 64, 1)]);
        int record = (int)(BinaryPrimitives.ReadUInt64LittleEndian(system.AsSpan(BinaryPrimitives.ReadInt32LittleEndian(system.AsSpan(0x30)) - 0x5000_0000)) - 0x5000_0000);
        BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(record + 8), 100);

        TextureInfo info = TextureDictionary.TryRead(new ResourceData(system, graphics))!.Textures[0];

        Assert.Contains("allocates 400 bytes", info.Note);
        Assert.True(info.CanDecode);
    }

    [Fact]
    public void Missing_graphics_data_is_an_error_on_reading_not_on_listing()
    {
        (byte[] system, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 64, 64, 1)]);

        TextureDictionary dictionary = TextureDictionary.TryRead(new ResourceData(system, []))!;

        Assert.Contains("past the", dictionary.Textures[0].Note);
        Assert.Throws<InvalidDataException>(() => TextureExport.DecodeRgba(dictionary, dictionary.Textures[0], 0, TilingRules.Default));
    }

    [Fact]
    public void Other_resources_are_not_dictionaries()
    {
        byte[] system = new byte[256];
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(8), 0x5000_0040);

        Assert.Null(TextureDictionary.TryRead(new ResourceData(system, [])));
    }

    [Fact]
    public void Dds_export_holds_every_level_untiled()
    {
        SyntheticTexture texture = TextureTestData.SolidBlocks("b", 64, 64, 7);
        TextureDictionary dictionary = Read([texture]);
        using var stream = new MemoryStream();

        int first = TextureExport.WriteDds(stream, dictionary, dictionary.Textures[0], TilingRules.Default);

        byte[] dds = stream.ToArray();
        Assert.Equal(0, first);
        Assert.Equal(7, BitConverter.ToInt32(dds, 28));
        Assert.Equal(71, BitConverter.ToInt32(dds, 128));
        Assert.Equal(texture.Levels.SelectMany(level => level), dds[148..]);
    }

    [Fact]
    public void Png_export_writes_a_decodable_file()
    {
        TextureDictionary dictionary = Read([TextureTestData.Gradient("a", 20, 10, 1)]);
        using var stream = new MemoryStream();

        TextureExport.WritePng(stream, dictionary, dictionary.Textures[0], 0, TilingRules.Default);

        byte[] png = stream.ToArray();
        Assert.Equal(20, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    [Fact]
    public void Preview_mip_keeps_within_a_pixel_budget()
    {
        var info = new TextureInfo { Index = 0, Name = "a", Width = 4096, Height = 4096, MipCount = 13, Format = DxgiFormats.Get(71), TileBytes = 4096, DataOffset = 0, DataLength = 0 };

        Assert.Equal(2, TextureExport.PreviewMip(info, 1024 * 1024));
        Assert.Equal(0, TextureExport.PreviewMip(info with { MipCount = 1 }, 1024));
    }
}

public class TexturePoolTests
{
    private static readonly SyntheticTexture Rgba = TextureTestData.Gradient("a", 256, 256, 9);
    private static readonly SyntheticTexture Blocks = TextureTestData.SolidBlocks("b", 512, 512, 10);

    // Page 16 = 64 KiB; the RGBA texture needs 352 KiB (88 pages), so the next starts at page 112.
    private static readonly TextureTestData.PoolTexture[] Textures =
    [
        new(Rgba, Page: 16, Mode: 2),
        new(Blocks, Page: 112, Mode: 0),
        new(TextureTestData.Gradient("c", 8, 8, 1), Page: 0, Unmapped: true),
    ];

    private static TexturePool Open(byte[] bytes) => TexturePool.Open(new MemoryByteSource(bytes));

    [Fact]
    public void Lists_the_records()
    {
        TexturePool pool = Open(TextureTestData.BuildPool(Textures));

        Assert.Equal(3, pool.Textures.Count);
        Assert.Empty(pool.Notes);
        TextureInfo a = pool.Textures[0], b = pool.Textures[1], c = pool.Textures[2];
        Assert.Equal(("texture_000000", 256, 256, 9, 28, 4096, 16 * 4096L), (a.Name, a.Width, a.Height, a.MipCount, a.Format.Code, a.TileBytes, a.DataOffset));
        Assert.Equal((512, 512, 10, 71, 65536, 112 * 4096L), (b.Width, b.Height, b.MipCount, b.Format.Code, b.TileBytes, b.DataOffset));
        Assert.Equal(96 * 4096, a.DataLength);
        Assert.Equal(0xABC0UL, a.AssetKey);
        Assert.Contains("not in this file", c.Problem);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 5)]
    [InlineData(1, 0)]
    [InlineData(1, 9)]
    public void Decodes_levels_across_stored_and_zlib_chunks(int texture, int mip)
    {
        TexturePool pool = Open(TextureTestData.BuildPool(Textures));
        TextureInfo info = pool.Textures[texture];

        byte[] linear = pool.ReadLevel(info, mip, 0, TilingRules.Default);

        Assert.Equal((texture == 0 ? Rgba : Blocks).Levels[mip], linear);
        Assert.Equal(TextureExport.LevelWidth(info, mip) * TextureExport.LevelHeight(info, mip) * 4, TextureExport.DecodeRgba(pool, info, mip, TilingRules.Default).Length);
    }

    [Fact]
    public void Bc6h_bcpack_chunks_are_named_not_decoded()
    {
        // Chunk 0 covers the start of the RGBA texture's allocation (its mip tail).
        TexturePool pool = Open(TextureTestData.BuildPool(Textures, bcPackChunks: new HashSet<int> { 0 }, bcPackMode: Angel9.Formats.Textures.BcPack.BcPackMode.Bc6H));

        NotSupportedException error = Assert.Throws<NotSupportedException>(() => pool.ReadLevel(pool.Textures[0], 8, 0, TilingRules.Default));

        Assert.Contains("BCPack BC6H", error.Message);
        Assert.Equal(Rgba.Levels[0], pool.ReadLevel(pool.Textures[0], 0, 0, TilingRules.Default)); // mip 0 lies in other chunks
    }

    [Theory]
    [InlineData(Angel9.Formats.Textures.BcPack.BcPackMode.Bc1)]
    [InlineData(Angel9.Formats.Textures.BcPack.BcPackMode.Bc5)]
    [InlineData(Angel9.Formats.Textures.BcPack.BcPackMode.Bc7)]
    public void Bcpack_chunks_decode_through_the_pool(Angel9.Formats.Textures.BcPack.BcPackMode mode)
    {
        TexturePool pool = Open(TextureTestData.BuildPool(Textures, bcPackChunks: new HashSet<int> { 1 }, bcPackMode: mode));
        PoolChunk chunk = pool.Chunks[1];
        Assert.Equal((int)mode switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 6, _ => 7 }, chunk.Codec);

        byte[] stream = TextureTestData.BcPackChunkStream(mode, 1);
        byte[] expected = Angel9.Formats.Textures.BcPack.BcPackDecoder.Decode(mode, stream, stream.Length, 65536).Data;
        Assert.Equal(expected, pool.ReadVirtual(chunk.VirtualOffset, 65536));

        // Whatever lies in that chunk now reads without error; the chunk before it is untouched.
        Assert.Equal(Rgba.Levels[0].Length, pool.ReadLevel(pool.Textures[0], 0, 0, TilingRules.Default).Length);
    }

    [Fact]
    public void Dds_export_starts_at_the_first_readable_level()
    {
        // Make the chunks of the BC1 texture's top level BC6H BCPack, which cannot be rebuilt; its smaller levels stay readable.
        TexturePool probe = Open(TextureTestData.BuildPool(Textures));
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(71), 512, 512, 10, TextureLayout.LargeTile);
        long mip0 = probe.Textures[1].DataOffset + layout.Mips[0].Offset;
        HashSet<int> packed = [.. Enumerable.Range(0, probe.Chunks.Count).Where(i => probe.Chunks[i].VirtualOffset >= mip0 && probe.Chunks[i].VirtualOffset < mip0 + (128 * 128 * 8))];
        TexturePool pool = Open(TextureTestData.BuildPool(Textures, packed, bcPackMode: Angel9.Formats.Textures.BcPack.BcPackMode.Bc6H));
        using var stream = new MemoryStream();

        int first = TextureExport.WriteDds(stream, pool, pool.Textures[1], TilingRules.Default);

        byte[] dds = stream.ToArray();
        Assert.Equal(1, first);
        Assert.Equal(256, BitConverter.ToInt32(dds, 16));
        Assert.Equal(9, BitConverter.ToInt32(dds, 28));
        Assert.Equal(Blocks.Levels.Skip(1).SelectMany(level => level), dds[148..]);
    }

    [Fact]
    public void An_all_zero_chunk_is_reported_as_a_likely_incomplete_download()
    {
        byte[] bytes = TextureTestData.BuildPool(Textures);
        TexturePool probe = Open(bytes);
        PoolChunk zlib = probe.Chunks.First(c => c.Codec == 8);
        bytes.AsSpan((int)zlib.FileOffset, (int)zlib.StoredLength).Clear();
        TexturePool pool = Open(bytes);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => pool.ReadVirtual(zlib.VirtualOffset, 16));

        Assert.Contains("not be fully downloaded", error.Message);
    }

    [Fact]
    public void Unmapped_space_is_an_error()
    {
        TexturePool pool = Open(TextureTestData.BuildPool(Textures));

        Assert.Throws<InvalidDataException>(() => pool.ReadVirtual(0, 16)); // before the first chunk
    }

    [Fact]
    public void Another_version_is_noted()
    {
        TexturePool pool = Open(TextureTestData.BuildPool(Textures, version: 700));

        Assert.Contains("version 700", Assert.Single(pool.Notes));
    }

    [Theory]
    [InlineData(0x12345u)]
    [InlineData(0x0FFFFEu)]
    [InlineData(0x100000u)]
    [InlineData(0x100010u)]
    public void Base_pages_above_four_gigabytes_do_not_wrap(uint page)
    {
        // A minimal pool: one stored chunk, one record pointing far into the virtual space.
        byte[] bytes = new byte[768];
        "RDS5"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), ((ulong)page + 2) * 4096);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), 512 / 256);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), (768 / 256) | (1UL << 30));
        "ETPF"u8.CopyTo(bytes.AsSpan(256));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(260), 634);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(264), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(268), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(272), 63 | (63 << 14));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(276), 71 << 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(280), page | (0x5A0u << 21));

        TextureInfo info = Open(bytes).Textures[0];

        Assert.Equal((long)page * 4096, info.DataOffset);
        Assert.Equal(8192, info.DataLength);
        Assert.Equal((64, 64, 71), (info.Width, info.Height, info.Format.Code));
    }

    [Fact]
    public void Not_a_pool_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => Open(new byte[64]));
        Assert.False(TexturePool.HasMagic("9FPR"u8));
        Assert.Equal(FileKind.TexturePool, FileSignature.Detect(TextureTestData.BuildPool(Textures)));
    }
}
