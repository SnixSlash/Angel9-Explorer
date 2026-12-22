// Several of these tests are ported from bcpack-rs (tests/roundtrip.rs, tests/modes.rs; MIT OR
// Apache-2.0, used under MIT), and the vectors in BcPackVectors come from it. All data is synthetic.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Angel9.Formats.Textures.BcPack;

namespace Angel9.Tests;

public sealed class BcPackTests
{
    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    private static string Vector(string name) => Path.Combine(AppContext.BaseDirectory, "BcPackVectors", name);

    /// <summary>The window and codebook bcpack-rs uses for its golden tests, independent of the fitted tables.</summary>
    private static (Bc1Window Window, Bc1QuadTable Quads) TestTables()
    {
        var window = new Bc1Window();
        int[] widths = [5, 6, 5, 5, 6, 5];
        for (int s = 0; s < 256; s++)
        {
            window.Fitted[s] = true;
            for (int k = 0; k < 6; k++)
            {
                window.Slots[(s * 6) + k] = (byte)(((s * 7) + (k * 13)) % (1 << widths[k]));
            }
        }

        var codes = new byte[256, 4];
        for (int s = 0; s < 256; s++)
        {
            for (int k = 0; k < 4; k++)
            {
                codes[s, k] = (byte)((s >> (2 * k)) & 3);
            }
        }

        return (window, new Bc1QuadTable(codes));
    }

    private static LaneOutput Decode(BcPackMode mode, byte[] stream, int blocks) =>
        RansDecoder.DecodeSlice(stream, stream.Length, BcPackFormat.AlphabetBits(mode), blocks * BcPackFormat.SymbolsPerBlock(mode));

    [Fact]
    public void The_rANS_tables_match_the_published_checksum()
    {
        var text = new StringBuilder();
        text.Append(string.Join(',', RansTables.Base.ToArray())).Append('\n');
        text.Append(string.Join(',', RansTables.Freq.ToArray())).Append('\n');
        text.Append(string.Join(',', RansTables.Rf.ToArray())).Append('\n');
        text.Append(string.Join(',', RansTables.Rs.ToArray())).Append('\n');
        text.Append(string.Join(',', RansTables.Rn.ToArray())).Append('\n');
        Assert.Equal(RansTables.Sha256, Hex(SHA256.HashData(Encoding.ASCII.GetBytes(text.ToString()))));
    }

    [Fact]
    public void The_reciprocal_inverse_matches_exact_division_for_every_model()
    {
        for (int eab = 0; eab < 9; eab++)
        {
            for (int q = 0; q < 16; q++)
            {
                RansModel model = RansModel.Get(eab, q);
                for (int cf = 0; cf <= 0xFFFF; cf++)
                {
                    ushort s = model.Inverse((ushort)cf);
                    if (s != model.InverseExact((ushort)cf))
                    {
                        Assert.Fail($"eab {eab} q {q} cf {cf}: table {s}, exact {model.InverseExact((ushort)cf)}");
                    }

                    (uint f, uint c) = model.Forward(s);
                    if (cf != 0 && !(c <= cf && cf < c + f))
                    {
                        Assert.Fail($"eab {eab} q {q} cf {cf} sym {s}: [{c}, {c + f})");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData("synthetic_11.json", 11)]
    [InlineData("synthetic_12.json", 12)]
    public void The_bcpack_rs_vectors_encode_and_decode_byte_for_byte(string file, ulong seed)
    {
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(Vector(file)));
        JsonElement root = json.RootElement;
        int blocks = root.GetProperty("blocks").GetInt32();
        byte[] chunk = Convert.FromHexString(root.GetProperty("chunk_hex").GetString()!);

        // Our encoder makes the same stream from the same seed...
        (byte[] stream, ushort[][] symbols) = BcPackEncoder.Synthetic(BcPackMode.Bc1, seed, blocks, 150);
        Assert.Equal(Hex(chunk), Hex(stream));

        // ...and our decoder gets the same symbols and blocks.
        LaneOutput lanes = Decode(BcPackMode.Bc1, chunk, blocks);
        Assert.Equal(chunk.Length, lanes.Consumed);
        int lane = 0;
        foreach (JsonElement expected in root.GetProperty("symbols").EnumerateArray())
        {
            Assert.Equal(expected.EnumerateArray().Select(e => e.GetUInt16()), lanes.Lane(lane).ToArray());
            Assert.Equal(symbols[lane], lanes.Lane(lane).ToArray());
            lane++;
        }

        (Bc1Window window, Bc1QuadTable quads) = TestTables();
        (byte[] blocksOut, _) = Bc1Rebuild.Assemble(lanes, window, quads);
        Assert.Equal(root.GetProperty("bc1_sha256").GetString(), Hex(SHA256.HashData(blocksOut)));
    }

    [Fact]
    public void Decoded_bc1_matches_the_golden_hashes()
    {
        (Bc1Window window, Bc1QuadTable quads) = TestTables();
        string[] expected = File.ReadAllLines(Vector("golden.txt")).Where(l => l.Length > 0).ToArray();
        string[] got =
        [
            .. new[] { (1UL, 256), (2UL, 1024), (3UL, 4096) }.Select(c =>
            {
                (byte[] stream, _) = BcPackEncoder.Synthetic(BcPackMode.Bc1, c.Item1, c.Item2, 500);
                (byte[] blocks, _) = Bc1Rebuild.Assemble(Decode(BcPackMode.Bc1, stream, c.Item2), window, quads);
                return $"{c.Item1}:{c.Item2}:{Hex(SHA256.HashData(blocks))}";
            }),
        ];
        Assert.Equal(expected, got);
    }

    [Theory]
    [InlineData(BcPackMode.Bc1)]
    [InlineData(BcPackMode.Bc3)]
    [InlineData(BcPackMode.Bc4)]
    [InlineData(BcPackMode.Bc5)]
    [InlineData(BcPackMode.Bc6H)]
    [InlineData(BcPackMode.Bc7)]
    public void Synthetic_streams_of_every_mode_round_trip(BcPackMode mode)
    {
        foreach ((int blocks, int fragment) in new[] { (1, 1), (67, 5), (517, 900) })
        {
            (byte[] stream, ushort[][] symbols) = BcPackEncoder.Synthetic(mode, 7, blocks, fragment);
            int consumed = stream.Length;
            byte[] padded = [.. stream, .. new byte[13]];
            LaneOutput decoded = RansDecoder.DecodeSlice(padded, padded.Length, BcPackFormat.AlphabetBits(mode), blocks * BcPackFormat.SymbolsPerBlock(mode));
            Assert.Equal(consumed, decoded.Consumed);
            Assert.Equal(symbols.SelectMany(s => s), decoded.Symbols);

            int unpacked = blocks * BcPackFormat.BlockBytes(mode);
            if (BcPackDecoder.CanRebuild(mode))
            {
                BcPackResult result = BcPackDecoder.Decode(mode, padded, padded.Length, unpacked);
                Assert.Equal(unpacked, result.Data.Length);
                if (mode != BcPackMode.Bc1)
                {
                    Assert.Equal(0, result.UnfittedBlocks);
                }
            }
            else
            {
                Assert.Throws<NotSupportedException>(() => BcPackDecoder.Decode(mode, padded, padded.Length, unpacked));
            }

            // A non-zero byte after the stream is not padding.
            byte[] trailing = [.. stream, 1];
            Assert.Throws<InvalidDataException>(() => RansDecoder.DecodeSlice(trailing, trailing.Length, BcPackFormat.AlphabetBits(mode), blocks * BcPackFormat.SymbolsPerBlock(mode)));
        }
    }

    [Fact]
    public void Damaged_streams_fail_cleanly()
    {
        (byte[] stream, _) = BcPackEncoder.Synthetic(BcPackMode.Bc1, 5, 300, 40);
        Assert.Throws<InvalidDataException>(() => BcPackDecoder.Decode(BcPackMode.Bc1, stream, stream.Length / 2, 300 * 8));
        Assert.Throws<InvalidDataException>(() => BcPackDecoder.Decode(BcPackMode.Bc1, new byte[4096], 4096, 512 * 8));
        Assert.Throws<InvalidDataException>(() => BcPackDecoder.Decode(BcPackMode.Bc1, stream, stream.Length, (300 * 8) + 4));

        var random = new Random(9);
        for (int round = 0; round < 200; round++)
        {
            byte[] damaged = (byte[])stream.Clone();
            damaged[random.Next(damaged.Length)] ^= (byte)(1 + random.Next(255));
            try
            {
                BcPackDecoder.Decode(BcPackMode.Bc1, damaged, damaged.Length, 300 * 8);
            }
            catch (InvalidDataException)
            {
                // Expected for most damage; a flipped byte can also still decode.
            }
        }
    }

    [Fact]
    public void Bcn_blocks_pack_and_unpack()
    {
        var rng = new BcPackRng(11);
        var ep = new byte[8];
        var ix = new byte[32];
        var output = new byte[16];
        foreach (BcnLayout layout in new[] { BcnLayout.Bc3, BcnLayout.Bc4, BcnLayout.Bc5 })
        {
            int size = BcPackFormat.BlockBytes(layout.Mode);
            for (int round = 0; round < 2000; round++)
            {
                byte[] block = [.. Enumerable.Range(0, size).Select(_ => (byte)rng.Below(256))];
                Array.Clear(ep);
                Array.Clear(ix);
                BcnRebuild.Unpack(layout, block, ep, ix);
                BcnRebuild.Pack(layout, ep, ix, output.AsSpan(0, size));
                Assert.Equal(block, output[..size]);
            }
        }
    }

    [Fact]
    public void Bc7_blocks_pack_and_unpack()
    {
        var rng = new BcPackRng(12);
        var seen = new int[8];
        for (int round = 0; round < 20000; round++)
        {
            byte[] block = [.. Enumerable.Range(0, 16).Select(_ => (byte)rng.Below(256))];
            int mode = (int)rng.Below(8);
            block[0] = (byte)((block[0] & ~((1 << (mode + 1)) - 1)) | (1 << mode));
            (Bc7Control control, Bc7State state) = Bc7Rebuild.Unpack(block)!.Value;
            Assert.Equal(mode, control.Mode);
            seen[mode]++;
            var output = new byte[16];
            Bc7Rebuild.Pack(control, state, output);
            Assert.Equal(block, output);
        }

        Assert.All(seen, n => Assert.True(n > 0));
        Assert.Null(Bc7Rebuild.Unpack(new byte[16]));
        Assert.Equal(285, Bc7Rebuild.AllControls().Count);
    }

    private static LaneOutput Lanes(int lanes, int target) => new(lanes, target, new ushort[lanes * target], 0, 0);

    [Fact]
    public void Bc4_references_by_hand()
    {
        BcnTables tables = BcnTables.Empty(BcnLayout.Bc4);
        for (int s = 0; s < 64; s++)
        {
            tables.Pairs[s * 2] = (byte)(s & 7);
            tables.Pairs[(s * 2) + 1] = (byte)(s >> 3);
            tables.PairKnown[s] = true;
        }

        tables.DictionaryEndpoints[0] = 100;
        tables.UnknownEndpoints[0] = 2;
        tables.UnknownIndices[0] = uint.MaxValue;
        const int n = 3;
        LaneOutput l = Lanes(12, n);
        void Set(int lane, int i, int v) => l.Symbols[(lane * n) + i] = (ushort)v;

        // Block 0: no references, e0 +10, e1 -3, pixel pair k = (k, 7 - k).
        Set(2, 0, BcPackFormat.Zigzag(10));
        Set(3, 0, BcPackFormat.Zigzag(-3));
        for (int k = 0; k < 8; k++)
        {
            Set(4 + k, 0, k | ((7 - k) << 3));
        }

        // Block 1: both references block 0; e0 +1, every position +1.
        (byte d, byte x) = BcPackFormat.ReferenceCodes(1, 1);
        Set(0, 1, d);
        Set(1, 1, x);
        Set(2, 1, BcPackFormat.Zigzag(1));
        for (int k = 0; k < 8; k++)
        {
            Set(4 + k, 1, 1 | (1 << 3));
        }

        // Block 2: endpoint reference 3 = dictionary entry 0 (block -1), no index reference.
        (d, x) = BcPackFormat.ReferenceCodes(3, 0);
        Set(0, 2, d);
        Set(1, 2, x);

        (byte[] blocks, int unfitted) = BcnRebuild.Assemble(l, tables);
        (byte[] Ep, byte[] Ix) State(int i)
        {
            var ep = new byte[8];
            var ix = new byte[32];
            BcnRebuild.Unpack(BcnLayout.Bc4, blocks.AsSpan(i * 8, 8), ep, ix);
            return (ep, ix);
        }

        Assert.Equal(10 ^ 0x80, blocks[0]);
        Assert.Equal(unchecked((byte)-3) ^ 0x80, blocks[1]);
        Assert.Equal(new byte[] { 0, 7, 1, 6 }, State(0).Ix[..4]);
        Assert.Equal(new byte[] { 11, unchecked((byte)-3) }, State(1).Ep[..2]);
        Assert.Equal(new byte[] { 1, 0, 2, 7 }, State(1).Ix[..4]);
        Assert.Equal(100, State(2).Ep[0]);
        Assert.Equal(1, unfitted); // entry 0's e1 is unknown
    }

    [Fact]
    public void Bc7_mode_6_by_hand()
    {
        Bc7Tables tables = Bc7Tables.Empty();
        var mode6 = new Bc7Control(6, 0, 0, 0);
        tables.Control[Bc7Rebuild.ControlCode(20, 0)] = mode6;
        const int n = 2;
        LaneOutput l = Lanes(16, 2 * n);
        void Set(int lane, int i, int half, int v) => l.Symbols[(lane * 2 * n) + (2 * i) + half] = (ushort)v;
        for (int i = 0; i < n; i++)
        {
            Set(15, i, 0, 20);
        }

        // Block 0: R0 = 0x55 (8 bits with the p-bit), G0 = 3 (7 bits); first pixel index +5.
        Set(2, 0, 0, BcPackFormat.Zigzag(0x55));
        Set(3, 0, 0, BcPackFormat.Zigzag(3));
        Set(11, 0, 0, Bc7Rebuild.IndexSymbol(BcPackFormat.Zigzag(5), 0, 0));

        // Block 1: both references block 0, R0 + 1, first pixel index - 1.
        (byte d, byte x) = BcPackFormat.ReferenceCodes(1, 1);
        (ushort de, ushort dodd) = BcPackFormat.Deinterleave(d);
        (ushort xe, ushort xodd) = BcPackFormat.Deinterleave(x);
        Set(0, 1, 0, de);
        Set(0, 1, 1, dodd);
        Set(1, 1, 0, xe);
        Set(1, 1, 1, xodd);
        Set(2, 1, 0, BcPackFormat.Zigzag(1));
        Set(11, 1, 0, Bc7Rebuild.IndexSymbol(BcPackFormat.Zigzag(-1), 0, 0));

        (byte[] blocks, int unfitted, int unknownControls) = Bc7Rebuild.Assemble(l, tables);
        Assert.Equal(0, unknownControls);
        Assert.Equal(0, unfitted);
        (Bc7Control c, Bc7State s0) = Bc7Rebuild.Unpack(blocks.AsSpan(0, 16))!.Value;
        Assert.Equal(mode6, c);
        Assert.Equal(0x55, s0.Endpoints[0]);
        Assert.Equal(3 << 1, s0.Endpoints[2]);
        Assert.Equal(5, s0.Indices[0]);
        (_, Bc7State s1) = Bc7Rebuild.Unpack(blocks.AsSpan(16, 16))!.Value;
        Assert.Equal(0x56, s1.Endpoints[0]);
        Assert.Equal(3 << 1, s1.Endpoints[2]);
        Assert.Equal(4, s1.Indices[0]);
    }

    [Fact]
    public void The_shipped_tables_are_complete()
    {
        foreach (BcPackMode mode in new[] { BcPackMode.Bc3, BcPackMode.Bc4, BcPackMode.Bc5 })
        {
            BcnTables tables = BcnTables.For(mode);
            Assert.All(tables.PairKnown, k => Assert.True(k));
            Assert.Equal(64, Enumerable.Range(0, 64).Select(s => (tables.Pairs[s * 2], tables.Pairs[(s * 2) + 1])).Distinct().Count());
            if (mode == BcPackMode.Bc3)
            {
                Assert.All(tables.QuadKnown, k => Assert.True(k));
            }

            Assert.All(tables.UnknownEndpoints, u => Assert.Equal(0, u));
            Assert.All(tables.UnknownIndices, u => Assert.Equal(0u, u));
        }

        Bc7Control[] known = [.. Bc7Tables.Default.Control.OfType<Bc7Control>()];
        Assert.Equal(285, known.Length);
        Assert.Equal(285, known.Distinct().Count());
        Assert.All(known, c => Assert.Contains(c, Bc7Rebuild.AllControls()));
        Assert.All(Bc7Tables.Default.Dictionary, s => Assert.Equal(1, s.Subsets));

        Bc1QuadTable quads = Bc1QuadTable.Default;
        Assert.Equal(256, Enumerable.Range(0, 256).Select(s => (quads.Codes[s, 0], quads.Codes[s, 1], quads.Codes[s, 2], quads.Codes[s, 3])).Distinct().Count());
        for (int s = 0; s < 4; s++)
        {
            Assert.All(Enumerable.Range(0, 4), k => Assert.Equal(s ^ 2, quads.Codes[s, k]));
        }

        Assert.True(Bc1Window.Default.Fitted.Count(f => f) >= 250);
    }
}
