using System.Buffers.Binary;
using System.IO.Compression;
using Angel9.Formats.Imaging;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>Writes bits from the least significant up, the order block formats are read in.</summary>
internal sealed class BitWriter
{
    private readonly byte[] _data = new byte[16];
    private int _position;

    public BitWriter Put(int value, int bits)
    {
        for (int i = 0; i < bits; i++, _position++)
        {
            _data[_position / 8] |= (byte)(((value >> i) & 1) << (_position % 8));
        }

        return this;
    }

    public byte[] ToArray()
    {
        Assert.Equal(128, _position);
        return _data;
    }
}

public class BlockDecoderTests
{
    private static byte[] Decode(int format, byte[] data, int width = 4, int height = 4) =>
        PixelDecoder.DecodeToRgba(DxgiFormats.Get(format), data, width, height);

    private static byte[] Texel(byte[] rgba, int index) => rgba.AsSpan(index * 4, 4).ToArray();

    [Theory]
    [InlineData(77)]
    [InlineData(74)]
    public void Bc2_and_bc3_colour_blocks_always_use_four_colours(int format)
    {
        // Alpha all opaque, c0 = c1 = pure red, every index 3; BC1 would make index 3 transparent.
        byte[] block = [.. Enumerable.Repeat((byte)0xFF, 8), 0x00, 0xF8, 0x00, 0xF8, 0xFF, 0xFF, 0xFF, 0xFF];
        if (format == 77)
        {
            block[0] = block[1] = 0xFF; // BC3 alpha endpoints; indices stay 0xFF (index 7 = 255 here)
        }

        byte[] rgba = Decode(format, block);

        for (int i = 0; i < 16; i++)
        {
            Assert.Equal([255, 0, 0, 255], Texel(rgba, i));
        }
    }

    [Fact]
    public void Colour_interpolation_uses_thirds()
    {
        // c0 black, c1 white, indices 0, 1, 2, 3 in the first row.
        byte[] block = [.. Enumerable.Repeat((byte)0xFF, 8), 0x00, 0x00, 0xFF, 0xFF, 0b11100100, 0, 0, 0];

        byte[] rgba = Decode(77, block);

        Assert.Equal([0, 255, 85, 170], Enumerable.Range(0, 4).Select(i => rgba[i * 4]));
    }

    [Fact]
    public void Bc1_three_colour_mode_has_transparent_black()
    {
        byte[] rgba = Decode(72, [0x00, 0x00, 0xFF, 0xFF, 0x03, 0x00, 0x00, 0x00]);

        Assert.Equal([0, 0, 0, 0], Texel(rgba, 0));
        Assert.Equal([0, 0, 0, 255], Texel(rgba, 1));
    }

    [Fact]
    public void Signed_bc4_uses_signed_endpoints()
    {
        byte[] signed = Decode(81, [0x7F, 0x81, 0b00001000, 0, 0, 0, 0, 0]);
        byte[] unsigned = Decode(80, [0x7F, 0x81, 0b00001000, 0, 0, 0, 0, 0]);
        byte[] sixValue = Decode(81, [0x80, 0x00, 0b11110000, 0b00000011, 0, 0, 0, 0]);

        Assert.Equal((255, 0), (signed[0], signed[4]));
        Assert.Equal((127, 129), (unsigned[0], unsigned[4]));
        Assert.Equal([0, 0, 255, 128], Enumerable.Range(0, 4).Select(i => sixValue[i * 4]));
    }

    [Fact]
    public void Bc5_rebuilds_the_normal_z()
    {
        byte[] rgba = Decode(84, new byte[16]); // signed zero X and Y: a normal pointing straight out

        Assert.Equal([128, 128, 255, 255], Texel(rgba, 0));
    }

    [Fact]
    public void Bc7_mode5_expands_seven_bit_colour_to_full_intensity()
    {
        // OpenRPF9 left the low bit empty here and gave 254.
        byte[] block = new BitWriter()
            .Put(0b100000, 6).Put(0, 2)
            .Put(127, 7).Put(127, 7).Put(0, 7).Put(0, 7).Put(0, 7).Put(0, 7)
            .Put(255, 8).Put(255, 8)
            .Put(0, 31).Put(0, 31)
            .ToArray();

        byte[] rgba = Decode(98, block);

        Assert.All(Enumerable.Range(0, 16), i => Assert.Equal([255, 0, 0, 255], Texel(rgba, i)));
    }

    [Fact]
    public void Bc7_mode6_interpolates_with_p_bits()
    {
        var bits = new BitWriter()
            .Put(0b1000000, 7)
            .Put(0, 7).Put(127, 7).Put(0, 7).Put(0, 7).Put(0, 7).Put(0, 7).Put(127, 7).Put(127, 7)
            .Put(1, 1).Put(1, 1)
            .Put(0, 3).Put(15, 4).Put(8, 4);
        for (int i = 3; i < 16; i++)
        {
            bits.Put(0, 4);
        }

        byte[] rgba = Decode(98, bits.ToArray());

        Assert.Equal([1, 255, 136], Enumerable.Range(0, 3).Select(i => rgba[i * 4]));
        Assert.Equal(255, rgba[3]);
    }

    [Fact]
    public void Bc7_reserved_mode_is_transparent_black() =>
        Assert.All(Decode(98, new byte[16]), value => Assert.Equal(0, value));

    [Fact]
    public void Bc6h_mode_10_decodes_endpoints_to_half_floats()
    {
        // Code 0x03 (no deltas), all endpoints 495, which unquantizes to exactly 1.0.
        var bits = new BitWriter().Put(0b00011, 5);
        for (int i = 0; i < 6; i++)
        {
            bits.Put(495, 10);
        }

        bits.Put(0, 63);
        float[] rgb = new float[48];

        Bc6HDecoder.DecodeBlock(bits.ToArray(), rgb, signed: false);

        Assert.All(rgb, value => Assert.Equal(1.0f, value));
        Assert.Equal(PixelDecoder.ToneMap(1.0f), Decode(95, bits.ToArray())[0]);
    }

    [Fact]
    public void Bc7_anchor_texels_match_the_format_specification()
    {
        // The anchor index of the second (and third) subset, from the BC7 specification.
        int[] twoSubsetAnchors =
        [
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
            15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6,
            6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
        ];
        int[] threeSubsetSecond =
        [
            3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3,
            3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
            8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15,
            3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
        ];
        int[] threeSubsetThird =
        [
            15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8,
            15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
            15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8,
            15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
        ];

        for (int p = 0; p < 64; p++)
        {
            Assert.Equal(twoSubsetAnchors[p], Anchor(2, p, 1));
            Assert.Equal(threeSubsetSecond[p], Anchor(3, p, 1));
            Assert.Equal(threeSubsetThird[p], Anchor(3, p, 2));
            Assert.Equal(0, Anchor(2, p, 0));
        }

        static int Anchor(int subsets, int partition, int subset) =>
            Enumerable.Range(0, 16).Single(t => Bc7Partitions.Subset(subsets, partition, t) == (0x80 | subset));
    }

    [Fact]
    public void Partial_blocks_at_the_edges_are_cropped()
    {
        byte[] block = [0x00, 0xF8, 0x00, 0xF8, 0, 0, 0, 0]; // solid red BC1
        byte[] rgba = Decode(71, [.. block, .. block], width: 6, height: 3);

        Assert.Equal(6 * 3 * 4, rgba.Length);
        Assert.All(Enumerable.Range(0, 18), i => Assert.Equal([255, 0, 0, 255], Texel(rgba, i)));
    }

    [Fact]
    public void Too_little_data_is_an_error() =>
        Assert.Throws<ArgumentException>(() => Decode(98, new byte[15]));

    [Fact]
    public void Undecodable_formats_say_so() =>
        Assert.Throws<NotSupportedException>(() => Decode(42, new byte[64]));
}

public class PlainFormatTests
{
    private static byte[] Decode(int format, byte[] data, int width = 1) =>
        PixelDecoder.DecodeToRgba(DxgiFormats.Get(format), data, width, 1);

    [Fact]
    public void Eight_bit_formats()
    {
        Assert.Equal([200, 100, 50, 3], Decode(28, [200, 100, 50, 3]));
        Assert.Equal([50, 100, 200, 3], Decode(87, [200, 100, 50, 3]));
        Assert.Equal([50, 100, 200, 255], Decode(88, [200, 100, 50, 3]));
        Assert.Equal([40, 40, 40, 255], Decode(61, [40]));
        Assert.Equal([40, 40, 40, 255], Decode(65, [40]));
        Assert.Equal([10, 20, 0, 255], Decode(49, [10, 20]));
    }

    [Fact]
    public void Packed_formats()
    {
        Assert.Equal([255, 0, 0, 255], Decode(85, [0x00, 0xF8]));          // B5G6R5 red
        Assert.Equal([0, 0, 255, 0], Decode(86, [0x1F, 0x00]));            // B5G5R5A1 blue, alpha 0
        Assert.Equal([255, 0, 0, 255], Decode(24, BitConverter.GetBytes(0xC00003FFu))); // R10G10B10A2
    }

    [Fact]
    public void Float_formats_are_tone_mapped()
    {
        byte[] half = [.. BitConverter.GetBytes((Half)1.0f), .. BitConverter.GetBytes((Half)0.0f), .. BitConverter.GetBytes((Half)3.0f), .. BitConverter.GetBytes((Half)0.5f)];

        byte[] rgba = Decode(10, half);

        Assert.Equal(PixelDecoder.ToneMap(1.0f), rgba[0]);
        Assert.Equal(0, rgba[1]);
        Assert.True(rgba[2] > rgba[0]);
        Assert.Equal(128, rgba[3]);
        Assert.Equal(0, PixelDecoder.ToneMap(float.NaN));
        Assert.Equal(255, PixelDecoder.ToneMap(float.PositiveInfinity));
    }

    [Fact]
    public void Sixteen_bit_unorm_keeps_the_high_byte() =>
        Assert.Equal([0x12, 0x34, 0x56, 0x78], Decode(11, [0xFF, 0x12, 0xFF, 0x34, 0xFF, 0x56, 0xFF, 0x78]));
}

public class TextureLayoutTests
{
    public static TheoryData<int, int> Cases()
    {
        var data = new TheoryData<int, int>();
        foreach (int format in (int[])[61, 49, 28, 71, 98])
        {
            foreach (int tile in (int[])[TextureLayout.SmallTile, TextureLayout.LargeTile])
            {
                data.Add(format, tile);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Every_element_of_a_tile_has_its_own_place(int format, int tile)
    {
        TilingRules rules = TilingRules.Default;
        DxgiFormatInfo info = DxgiFormats.Get(format);
        TextureLayout probe = TextureLayout.Compute(info, 64, 64, 1, tile, rules: rules);
        TextureLayout layout = TextureLayout.Compute(info, probe.TileWidth * info.BlockSize, probe.TileHeight * info.BlockSize, 1, tile, rules: rules);
        var seen = new HashSet<long>();

        for (int y = 0; y < layout.TileHeight; y++)
        {
            for (int x = 0; x < layout.TileWidth; x++)
            {
                long offset = layout.ElementOffset(0, x, y);
                Assert.Equal(0, offset % info.ElementBytes);
                Assert.InRange(offset, 0, tile - info.ElementBytes);
                Assert.True(seen.Add(offset));
            }
        }

        Assert.Equal(tile / info.ElementBytes, seen.Count);
    }

    // Where PercyStar reported other orders; the game showed AMD's are right (docs/format-notes.md).
    [Theory]
    [InlineData(28, 4, 16, 128, 64)] // 4-byte elements: x2 above y2
    [InlineData(61, 1, 16, 4, 64)]   // 1-byte elements: x first
    public void Small_tiles_follow_amds_bit_order(int format, int x1, int y1, int x4, int y4)
    {
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(format), 64, 64, 1, TextureLayout.SmallTile);

        Assert.Equal(x1, layout.ElementOffset(0, 1, 0));
        Assert.Equal(y1, layout.ElementOffset(0, 0, 1));
        Assert.Equal(x4, layout.ElementOffset(0, 4, 0));
        Assert.Equal(y4, layout.ElementOffset(0, 0, 4));
    }

    [Fact]
    public void Tile_sizes_follow_the_element_size()
    {
        int[][] expected = [[64, 64], [64, 32], [32, 32], [32, 16], [16, 16]];
        int[] formats = [61, 49, 28, 71, 98];
        for (int i = 0; i < formats.Length; i++)
        {
            TextureLayout small = TextureLayout.Compute(DxgiFormats.Get(formats[i]), 4, 4, 1, TextureLayout.SmallTile);
            TextureLayout large = TextureLayout.Compute(DxgiFormats.Get(formats[i]), 4, 4, 1, TextureLayout.LargeTile);
            Assert.Equal(expected[i], new[] { small.TileWidth, small.TileHeight });
            Assert.Equal(expected[i].Select(v => v * 4), new[] { large.TileWidth, large.TileHeight });
        }
    }

    [Fact]
    public void Small_mips_share_a_tail_tile_and_the_largest_comes_last()
    {
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(28), 256, 256, 9, TextureLayout.SmallTile);

        Assert.Equal([false, false, false, false, true, true, true, true, true], layout.Mips.Select(m => m.InTail));
        Assert.Equal([90112L, 24576L, 8192L, 4096L], layout.Mips.Take(4).Select(m => m.Offset));
        Assert.Equal(352_256, layout.SliceBytes);
        Assert.Equal(layout.SliceBytes, layout.Mips[0].Offset + (256 * 256 * 4));
        Assert.Equal((0L, 4096L), layout.LevelRange(6));
    }

    [Fact]
    public void A_single_mip_has_no_tail()
    {
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(71), 4, 4, 1, TextureLayout.SmallTile);

        Assert.False(layout.Mips[0].InTail);
        Assert.Equal(4096, layout.SliceBytes);
    }

    [Theory]
    [InlineData(28, 64, 48, 7, 4096)]
    [InlineData(71, 128, 128, 8, 4096)]
    [InlineData(98, 100, 60, 7, 4096)]
    [InlineData(61, 512, 512, 10, 65536)]
    [InlineData(71, 1024, 512, 11, 65536)]
    public void Tiling_round_trips_every_level(int format, int width, int height, int mips, int tile)
    {
        DxgiFormatInfo info = DxgiFormats.Get(format);
        TextureLayout layout = TextureLayout.Compute(info, width, height, mips, tile);
        byte[][] levels = [.. layout.Mips.Select((m, i) => TestData.Random(m.ElementsWide * m.ElementsHigh * info.ElementBytes, seed: i))];

        byte[] allocation = TextureTestData.Tile(layout, levels);

        for (int m = 0; m < mips; m++)
        {
            Assert.Equal(levels[m], layout.Detile(allocation, m));
            (long offset, long length) = layout.LevelRange(m);
            Assert.Equal(levels[m], layout.Detile(allocation.AsSpan((int)offset, (int)length), m, 0, offset));
        }
    }

    [Fact]
    public void Volumes_round_trip_each_slice()
    {
        DxgiFormatInfo info = DxgiFormats.Get(28);
        TextureLayout layout = TextureLayout.Compute(info, 32, 32, 1, TextureLayout.SmallTile, depth: 16, volume: true);
        byte[] allocation = new byte[layout.SliceBytes];
        byte[][] slices = [.. Enumerable.Range(0, 16).Select(z => TestData.Random(32 * 32 * 4, seed: z))];
        for (int z = 0; z < 16; z++)
        {
            TextureTestData.Tile(layout, [slices[z]], z, allocation);
        }

        for (int z = 0; z < 16; z++)
        {
            Assert.Equal(slices[z], layout.Detile(allocation, 0, z));
        }
    }

    [Fact]
    public void Short_allocations_are_reported()
    {
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(28), 64, 64, 1, TextureLayout.SmallTile);

        Assert.Throws<InvalidDataException>(() => layout.Detile(new byte[1000], 0));
    }

    [Theory]
    [InlineData(28, 0, 1)]          // too small
    [InlineData(28, 64, 9)]         // more mips than the size allows
    [InlineData(6, 64, 1)]          // 12-byte elements
    public void Layouts_outside_the_rules_are_rejected(int format, int size, int mips) =>
        Assert.Throws<InvalidDataException>(() => TextureLayout.Compute(DxgiFormats.Get(format), size, size, mips, TextureLayout.SmallTile));
}

public class ImageWriterTests
{
    [Fact]
    public void Crc32_matches_the_standard_check_value() =>
        Assert.Equal(0xCBF43926u, PngWriter.Crc32("123456789"u8));

    [Fact]
    public void Png_holds_the_pixels()
    {
        byte[] rgba = TestData.Random(5 * 3 * 4, seed: 4);

        byte[] png = PngWriter.Encode(rgba, 5, 3);

        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        Assert.Equal("IHDR"u8.ToArray(), png[12..16]);
        Assert.Equal(5, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        Assert.Equal([8, 6, 0, 0, 0], png[24..29]);
        Assert.Equal([0xAE, 0x42, 0x60, 0x82], png[^4..]); // the CRC of an empty IEND

        int idatLength = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        Assert.Equal("IDAT"u8.ToArray(), png[37..41]);
        using var zlib = new ZLibStream(new MemoryStream(png, 41, idatLength), CompressionMode.Decompress);
        var rows = new MemoryStream();
        zlib.CopyTo(rows);
        byte[] expected = [.. Enumerable.Range(0, 3).SelectMany(y => (byte[])[0, .. rgba.AsSpan(y * 20, 20)])];
        Assert.Equal(expected, rows.ToArray());
    }

    [Fact]
    public void Dds_has_a_dx10_header_and_the_surfaces_in_order()
    {
        DxgiFormatInfo bc7 = DxgiFormats.Get(98);
        byte[] mip0 = TestData.Random(16 * 4, seed: 1); // 16x16 -> 4x4 blocks
        byte[] mip1 = TestData.Random(16 * 4 / 4, seed: 2);
        using var stream = new MemoryStream();

        DdsWriter.Write(stream, bc7, 16, 16, 1, 2, 1, TextureShape.Flat, [mip0, mip1]);

        byte[] dds = stream.ToArray();
        Assert.Equal("DDS "u8.ToArray(), dds[..4]);
        Assert.Equal(124, BitConverter.ToInt32(dds, 4));
        Assert.Equal(16, BitConverter.ToInt32(dds, 12));
        Assert.Equal(16, BitConverter.ToInt32(dds, 16));
        Assert.Equal(256, BitConverter.ToInt32(dds, 20));  // linear size of the top level
        Assert.Equal(2, BitConverter.ToInt32(dds, 28));
        Assert.Equal("DX10"u8.ToArray(), dds[84..88]);
        Assert.Equal(98, BitConverter.ToInt32(dds, 128));
        Assert.Equal(3, BitConverter.ToInt32(dds, 132));
        Assert.Equal(1, BitConverter.ToInt32(dds, 140));
        Assert.Equal([.. mip0, .. mip1], dds[148..]);
    }

    [Fact]
    public void Dds_cube_and_volume_flags()
    {
        DxgiFormatInfo rgba = DxgiFormats.Get(28);
        using var cube = new MemoryStream();
        using var volume = new MemoryStream();

        DdsWriter.Write(cube, rgba, 4, 4, 6, 1, 1, TextureShape.Cube, []);
        DdsWriter.Write(volume, rgba, 4, 4, 8, 1, 1, TextureShape.Volume, []);

        byte[] c = cube.ToArray(), v = volume.ToArray();
        Assert.Equal(0xFE00u, BitConverter.ToUInt32(c, 112));
        Assert.Equal(4u, BitConverter.ToUInt32(c, 136));
        Assert.Equal(0x200000u, BitConverter.ToUInt32(v, 112));
        Assert.Equal(8, BitConverter.ToInt32(v, 24));
        Assert.Equal(4u, BitConverter.ToUInt32(v, 132));
    }
}
