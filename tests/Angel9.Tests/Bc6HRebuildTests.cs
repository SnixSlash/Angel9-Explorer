using Angel9.Formats.Textures;
using Angel9.Formats.Textures.BcPack;

namespace Angel9.Tests;

/// <summary>BCPack BC6H: lanes to blocks. All data is synthetic.</summary>
public sealed class Bc6HRebuildTests
{
    /// <summary>Lanes for <paramref name="blocks"/> blocks, all symbols zero but those <paramref name="set"/> gives.</summary>
    private static LaneOutput Lanes(int blocks, params (int Block, int Lane, int Half, int Value)[] set)
    {
        int target = blocks * 2;
        ushort[] symbols = new ushort[16 * target];
        foreach ((int block, int lane, int half, int value) in set)
        {
            symbols[(lane * target) + (2 * block) + half] = (ushort)value;
        }

        return new LaneOutput(16, target, symbols, 0, 0);
    }

    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    [Fact]
    public void Every_mode_fills_its_128_bits_once()
    {
        for (int mode = 0; mode < 14; mode++)
        {
            IReadOnlyList<(int BlockBit, int Field, int FieldBit)> layout = Bc6HDecoder.Layout(mode);
            bool twoRegions = mode < 10;
            int header = Bc6HDecoder.ModeBits(mode) + layout.Count;

            // Endpoint and partition bits follow the mode bits without gaps, and the indices fill the rest.
            Assert.Equal(layout.Count, layout.Select(l => l.BlockBit).Distinct().Count());
            Assert.Equal(header - 1, layout.Max(l => l.BlockBit));
            Assert.Equal(twoRegions ? 82 : 65, header);
            Assert.Equal(128, header + (twoRegions ? 46 : 63));

            // Each field has exactly its width's bits.
            int w = Bc6HDecoder.EndpointBitsOf(mode);
            for (int field = 0; field < (twoRegions ? 12 : 6); field++)
            {
                int width = field < 3 ? w : Bc6HDecoder.DeltaBitsOf(mode, field % 3);
                Assert.Equal(Enumerable.Range(0, width), layout.Where(l => l.Field == field).Select(l => l.FieldBit).Order());
            }

            Assert.Equal(twoRegions ? 5 : 0, layout.Count(l => l.Field == 12));
        }
    }

    [Fact]
    public void Zero_lanes_give_a_half_range_block_and_leave_the_zero_state()
    {
        (byte[] blocks, int unfitted) = Bc6HRebuild.Assemble(Lanes(2), Bc6HPresets.Unknown);

        // Mode 0: w 512, x y z 16, partition 0, every index 4 (anchors written without their top bit).
        Assert.Equal("1c400001840102082008409224499224", Hex(blocks.AsSpan(0, 16)));
        Assert.Equal(blocks.AsSpan(0, 16).ToArray(), blocks.AsSpan(16, 16).ToArray()); // block 1 referred to nothing either
        Assert.Equal(0, unfitted);
    }

    [Fact]
    public void Sixteen_bit_endpoints_keep_their_high_bits_in_block_order()
    {
        // Mode 13 (one region, w 16 bits, x 4 bits); index row 0 deltas give pixel 0 = 0 and the rest stay at 8.
        (byte[] blocks, int unfitted) = Bc6HRebuild.Assemble(Lanes(1, (0, 11, 0, 0xAA), (0, 15, 0, 13)), Bc6HPresets.Unknown);

        Assert.Equal("0f000000401041048188888888888888", Hex(blocks));
        Assert.Equal(0, unfitted);
        Span<float> rgb = stackalloc float[48];
        Bc6HDecoder.DecodeBlock(blocks, rgb, signed: false);
        Assert.Equal(rgb[0], rgb[1]); // the same w in every channel
    }

    [Fact]
    public void References_past_the_chunk_start_read_the_presets_or_count_as_unfitted()
    {
        var presets = new Bc6HPresets();
        ushort[] endpoints = [100, 500, 900, 200 << 6, 600 << 6, 1000 << 6, 0x8000, 0x8000, 0x8000, 0x8000, 0x8000, 0x8000];
        endpoints.CopyTo(presets.Endpoints, 255 * 12);
        presets.EndpointsKnown[255] = true;
        for (int pixel = 0; pixel < 16; pixel++)
        {
            presets.Indices[(255 * 16) + pixel] = (byte)pixel;
        }

        presets.IndicesKnown[255] = true;

        // Block 0 refers one block back for both: slot 255, the block just before the chunk.
        LaneOutput lanes = Lanes(1, (0, 1, 0, 1), (0, 11, 0, 0xAA), (0, 15, 0, 13));
        (byte[] blocks, int unfitted) = Bc6HRebuild.Assemble(lanes, presets);

        Assert.Equal("8f0cfa081f2081071032547698badcfe", Hex(blocks));
        Assert.Equal(0, unfitted);
        Assert.Equal(1, Bc6HRebuild.Assemble(lanes, Bc6HPresets.Unknown).Unfitted);
    }

    [Fact]
    public void Blocks_inherit_from_earlier_blocks_across_field_widths()
    {
        // Block 0: mode 10 (one region, 10-bit w), w red +3. Block 1: mode 13 (16-bit w), referring
        // one back, w red +1 on its 16 bits. Block 2: mode 9 (6-bit w), two back (to block 0).
        // Residuals interleave E on the even bits and O on the odd ones; zigzag 6 is +3, 2 is +1.
        // Anchors start from the zero state's 8, so a −1 (zigzag 1, an odd bit of the row's symbol)
        // keeps their top bit clear, as real streams do.
        var diagnostics = new Bc6HDiagnostics();
        LaneOutput lanes = Lanes(
            3,
            (0, 15, 0, 10), (0, 2, 0, 0b10), (0, 2, 1, 0b01), (0, 11, 0, 0b10),
            (1, 1, 0, 1), (1, 15, 0, 13), (1, 2, 1, 0b01),
            (2, 1, 1, 1), (2, 15, 0, 9), (2, 14, 1, 0b10));
        (byte[] blocks, int unfitted) = Bc6HRebuild.Assemble(lanes, Bc6HPresets.Unknown, diagnostics);

        Assert.Equal(0, unfitted);
        Assert.Equal(3, diagnostics.Blocks);
        Assert.Equal([0L, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1], diagnostics.Modes);
        Assert.Equal(515, RedEndpoint(blocks.AsSpan(0, 16), 10));
        Assert.Equal((515 << 6) + 1, RedEndpoint(blocks.AsSpan(16, 16), 13));
        Assert.Equal(515 >> 4, RedEndpoint(blocks.AsSpan(32, 16), 9)); // the top 6 of block 0's 10 bits

        // Every anchor read came from exact predictions with its top bit clear.
        Assert.Equal(1 + 1 + 2, diagnostics.AnchorReads);
        Assert.Equal(0, diagnostics.AnchorTopBitsSet);

        static int RedEndpoint(ReadOnlySpan<byte> block, int mode)
        {
            UInt128 bits = (UInt128)BitConverter.ToUInt64(block[8..]) << 64 | BitConverter.ToUInt64(block);
            int value = 0;
            foreach ((int blockBit, int field, int fieldBit) in Bc6HDecoder.Layout(mode).Where(l => l.Field == 0))
            {
                value |= (int)((bits >> blockBit) & 1) << fieldBit;
            }

            // Mode 13 stores w's six high bits reversed (D3D numbering); BCPack counts them in block order.
            return mode == 13 ? (value & 0x3FF) | (int)(Reverse((uint)value >> 10, 6) << 10) : value;
        }

        static uint Reverse(uint value, int bits)
        {
            uint result = 0;
            for (int k = 0; k < bits; k++)
            {
                result = (result << 1) | ((value >> k) & 1);
            }

            return result;
        }
    }

    [Fact]
    public void A_mode_past_13_gives_an_empty_unfitted_block()
    {
        (byte[] blocks, int unfitted) = Bc6HRebuild.Assemble(Lanes(1, (0, 15, 0, 20)), Bc6HPresets.Unknown);

        Assert.All(blocks, b => Assert.Equal(0, b));
        Assert.Equal(1, unfitted);
    }

    [Fact]
    public void A_bc6h_chunk_that_needs_unknown_presets_says_why()
    {
        // Real chunks always refer past their start somewhere; the decoder then refuses rather than guess.
        (byte[] stream, _) = BcPackEncoder.Synthetic(BcPackMode.Bc6H, 3, 400, 50);
        byte[] padded = [.. stream, .. new byte[16]];

        NotSupportedException error = Assert.Throws<NotSupportedException>(() => BcPackDecoder.Decode(BcPackMode.Bc6H, padded, padded.Length, 400 * 16));

        Assert.Contains("Its blocks are rebuilt, but", error.Message);
        Assert.Contains("preset values", error.Message);
    }
}
