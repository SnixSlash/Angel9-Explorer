using System.Buffers.Binary;
using Angel9.Core.IO;
using Angel9.Formats.Media;
using Angel9.Formats.Media.Xma;

namespace Angel9.Tests;

/// <summary>The XMA2 decoder on synthetic data: bit reading, codes, transforms, hand-built frames and packets, and seeking.</summary>
public sealed class XmaTests
{
    private const int Payload = XmaPackets.PayloadBits;

    // ------------------------------------------------------------------ helpers

    /// <summary>Writes bits most significant first, as the decoder reads them.</summary>
    private sealed class Bits
    {
        public List<bool> List { get; } = [];

        public int Count => List.Count;

        public Bits Put(uint value, int n)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                List.Add(((value >> i) & 1) != 0);
            }

            return this;
        }

        public Bits Put(bool bit)
        {
            List.Add(bit);
            return this;
        }

        public Bits Put(string bits)
        {
            foreach (char c in bits)
            {
                List.Add(c == '1');
            }

            return this;
        }

        public Bits Code(ReadOnlySpan<uint> codes, ReadOnlySpan<byte> lengths, int symbol) => Put(codes[symbol], lengths[symbol]);

        public byte[] ToBytes(int extra = 16)
        {
            byte[] bytes = new byte[((Count + 7) / 8) + extra];
            for (int i = 0; i < Count; i++)
            {
                if (List[i])
                {
                    bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
                }
            }

            return bytes;
        }
    }

    /// <summary>
    /// One coded block of a mono frame: four vector-coded coefficients, then one run-level coded
    /// value (a table symbol, or an escape when <paramref name="RunSymbol"/> is 0), a quantiser
    /// step, and either the frame's scale factors (first block: DPCM symbols, or flat 45s when
    /// null) or the reused ones with an optional run-level change (<paramref name="ScaleSymbol"/> of 2 or more).
    /// A block with <paramref name="Silent"/> sends no coefficients.
    /// </summary>
    private sealed record Block(
        int Length,
        int[] Vector,
        int RunSymbol = 1,
        bool RunPositive = true,
        int EscapeLevel = 0,
        int EscapeRun = 0,
        int QuantStep = 0,
        int[]? Factors = null,
        int FactorStep = 1,
        int ScaleSymbol = -1,
        bool ScalePositive = true,
        bool Silent = false);

    private static readonly int Vec4Escape = XmaTables.Vec4Values.Length - 1;
    private static readonly int Vec2Escape = XmaTables.Vec2Values.Length - 1;
    private static readonly int Vec1Escape = XmaTables.Vec1Lengths.Length - 1;

    private static int Find(ReadOnlySpan<ushort> values, int packed)
    {
        for (int s = 0; s < values.Length - 1; s++)
        {
            if (values[s] == packed)
            {
                return s;
            }
        }

        return -1;
    }

    private static int Find(ReadOnlySpan<byte> values, int packed)
    {
        for (int s = 0; s < values.Length - 1; s++)
        {
            if (values[s] == packed)
            {
                return s;
            }
        }

        return -1;
    }

    private static int Bands(int length, int rate = 32000) => new XmaFrameDecoder(1, rate).BandEdges(int.Log2(512 / length)).Length - 1;

    /// <summary>Four coefficients by vector codes: one code for four small ones, else two pairs, else singles (with a long value past 100); then the signs.</summary>
    private static void PutVector(Bits w, int[] values)
    {
        int[] m = [.. values.Select(Math.Abs)];
        int four = m.All(x => x <= 15) ? Find(XmaTables.Vec4Values, (m[0] << 12) | (m[1] << 8) | (m[2] << 4) | m[3]) : -1;
        if (four >= 0)
        {
            w.Code(XmaTables.Vec4Codes, XmaTables.Vec4Lengths, four);
        }
        else
        {
            w.Code(XmaTables.Vec4Codes, XmaTables.Vec4Lengths, Vec4Escape);
            for (int p = 0; p < 4; p += 2)
            {
                int two = m[p] <= 15 && m[p + 1] <= 15 ? Find(XmaTables.Vec2Values, (m[p] << 4) | m[p + 1]) : -1;
                if (two >= 0)
                {
                    w.Code(XmaTables.Vec2Codes, XmaTables.Vec2Lengths, two);
                    continue;
                }

                w.Code(XmaTables.Vec2Codes, XmaTables.Vec2Lengths, Vec2Escape);
                foreach (int x in new[] { m[p], m[p + 1] })
                {
                    if (x < Vec1Escape)
                    {
                        w.Code(XmaTables.Vec1Codes, XmaTables.Vec1Lengths, x);
                    }
                    else
                    {
                        w.Code(XmaTables.Vec1Codes, XmaTables.Vec1Lengths, Vec1Escape).Put("0").Put((uint)(x - Vec1Escape), 8);
                    }
                }
            }
        }

        foreach (int x in values)
        {
            if (x != 0)
            {
                w.Put(x > 0);
            }
        }
    }

    /// <summary>
    /// A mono frame of <paramref name="blocks"/> (lengths summing to 512), with
    /// <paramref name="fill"/> fill bits in its first subframe. The trailer bit is set to
    /// <paramref name="more"/>; the 15-bit length is filled in.
    /// </summary>
    private static Bits MonoFrame(IReadOnlyList<Block> blocks, int fill = 0, bool more = true, int startSkip = -1, int endSkip = -1)
    {
        var w = new Bits();
        w.Put(0, 15);              // length, patched below
        w.Put("1");                // every channel splits the same way (read even for mono)
        int lowest = 0;
        foreach (Block b in blocks)
        {
            if (lowest != 384)
            {
                w.Put(b.Length switch { 512 => "0", 256 => "10", _ => "11" });
            }

            lowest += b.Length;
        }

        w.Put(0x5A, 8);            // dynamic range gain, unused
        if (startSkip >= 0 || endSkip >= 0)
        {
            w.Put("1");
            w.Put(startSkip >= 0);
            if (startSkip >= 0)
            {
                w.Put((uint)startSkip, 10);
            }

            w.Put(endSkip >= 0);
            if (endSkip >= 0)
            {
                w.Put((uint)endSkip, 10);
            }
        }
        else
        {
            w.Put("0");
        }

        for (int i = 0; i < blocks.Count; i++)
        {
            Block b = blocks[i];
            if (i == 0 && fill > 0)
            {
                // Fill bits: flag, 00, a 4-bit width, (fill - 1) in that width, then the fill.
                uint v = (uint)(fill - 1);
                int width = v == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount(v);
                w.Put("1").Put("00").Put((uint)width, 4).Put(v, width);
                for (int k = 0; k < fill; k++)
                {
                    w.Put(k % 3 == 0);
                }
            }
            else
            {
                w.Put("0");
            }

            w.Put("0");            // reserved
            if (b.Silent)
            {
                w.Put("0");        // no coefficients
                continue;
            }

            w.Put("1");            // coefficients sent
            w.Put("1");            // vector-coded count sent
            w.Put(1, int.Log2((b.Length + 3) / 4) + 1); // four vector-coded coefficients
            w.Put((uint)b.QuantStep & 63, 6);
            if (i == 0)
            {
                w.Put((uint)(b.FactorStep - 1), 2);
                for (int band = 0; band < Bands(b.Length); band++)
                {
                    w.Code(XmaTables.ScaleCodes, XmaTables.ScaleLengths, b.Factors?[band] ?? 60);
                }
            }
            else if (b.ScaleSymbol < 2)
            {
                w.Put("0");        // reuse the frame's scale factors as they are
            }
            else
            {
                w.Put("1");        // reuse them with one change, then end (unless that was the last band)
                w.Code(XmaTables.ScaleRunCodes, XmaTables.ScaleRunLengths, b.ScaleSymbol).Put(b.ScalePositive);
                if (XmaTables.ScaleRunRuns[b.ScaleSymbol] + 1 < Bands(b.Length))
                {
                    w.Code(XmaTables.ScaleRunCodes, XmaTables.ScaleRunLengths, 1);
                }
            }

            w.Put("0");            // first run-level table
            PutVector(w, b.Vector);
            if (b.RunSymbol == 0)
            {
                // Escape: an 8-bit long level, then no run or a 2-bit one.
                w.Code(XmaTables.Coef0Codes, XmaTables.Coef0Lengths, 0).Put("0").Put((uint)b.EscapeLevel, 8);
                w.Put(b.EscapeRun == 0 ? "0" : "10");
                if (b.EscapeRun > 0)
                {
                    w.Put((uint)(b.EscapeRun - 1), 2);
                }

                w.Put(b.RunPositive);
            }
            else if (b.RunSymbol > 1)
            {
                w.Code(XmaTables.Coef0Codes, XmaTables.Coef0Lengths, b.RunSymbol).Put(b.RunPositive);
            }

            w.Code(XmaTables.Coef0Codes, XmaTables.Coef0Lengths, 1); // end of block
        }

        w.Put("0").Put(more);      // spare bit, trailer
        Patch(w, 0, (uint)w.Count, 15);
        return w;
    }

    private static void Patch(Bits w, int at, uint value, int n)
    {
        for (int i = 0; i < n; i++)
        {
            w.List[at + i] = ((value >> (n - 1 - i)) & 1) != 0;
        }
    }

    private static void SetTrailer(Bits frame, bool more) => frame.List[^1] = more;

    private static byte[] Header(int frames, int firstFrame, int skip = 0)
    {
        byte[] h = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(h, ((uint)frames << 26) | ((uint)firstFrame << 11) | (1u << 8) | (uint)skip);
        return h;
    }

    /// <summary>A valid synthetic mono XMA2 stream of <paramref name="frames"/> frames, packed as the game packs them.</summary>
    internal static byte[] SyntheticStream(int frames, int seed) => PackWhole(RandomFrames(frames, seed).Frames);

    /// <summary>Packs frames the way the game does: whole frames per packet, the rest padded with ones.</summary>
    private static byte[] PackWhole(IReadOnlyList<Bits> frames)
    {
        var packets = new List<byte[]>();
        var payload = new Bits();
        int count = 0;
        void Close()
        {
            while (payload.Count < Payload)
            {
                payload.Put("1");
            }

            byte[] packet = new byte[XmaPackets.PacketSize];
            Header(count, 0).CopyTo(packet, 0);
            payload.ToBytes(0).AsSpan(0, Payload / 8).CopyTo(packet.AsSpan(4));
            packets.Add(packet);
            payload = new Bits();
            count = 0;
        }

        for (int i = 0; i < frames.Count; i++)
        {
            if (payload.Count + frames[i].Count > Payload)
            {
                payload.List[^1] = false; // the packet's last frame: none follows in it
                Close();
            }

            SetTrailer(frames[i], true);
            payload.List.AddRange(frames[i].List);
            count++;
        }

        payload.List[^1] = false;
        Close();
        return [.. packets.SelectMany(p => p)];
    }

    /// <summary>Packs frames back to back through the packets, so frames continue past packet headers.</summary>
    private static byte[] PackRunning(IReadOnlyList<Bits> frames, out int spanning)
    {
        var stream = new Bits();
        var starts = new List<int>();
        foreach (Bits f in frames)
        {
            starts.Add(stream.Count);
            stream.List.AddRange(f.List);
        }

        // Trailer: another frame starts in the packet this one ends in.
        spanning = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            int end = i + 1 < frames.Count ? starts[i + 1] : stream.Count;
            bool more = i + 1 < frames.Count && (end - 1) / Payload == end / Payload;
            stream.List[end - 1] = more;
            if (starts[i] / Payload != (end - 1) / Payload)
            {
                spanning++;
            }
        }

        int packetCount = (stream.Count + Payload - 1) / Payload;
        while (stream.Count < packetCount * Payload)
        {
            stream.Put("1");
        }

        byte[] bytes = stream.ToBytes(0);
        byte[] data = new byte[packetCount * XmaPackets.PacketSize];
        for (int p = 0; p < packetCount; p++)
        {
            int[] inside = [.. starts.Where(s => s / Payload == p)];
            int first = inside.Length > 0 ? inside[0] - (p * Payload) : Math.Min(Payload, Math.Max(0, starts.Where(s => s < p * Payload).Select(s => s + frames[starts.IndexOf(s)].Count).Last() - (p * Payload)));
            Header(inside.Length, first).CopyTo(data, p * XmaPackets.PacketSize);
            bytes.AsSpan(p * Payload / 8, Payload / 8).CopyTo(data.AsSpan((p * XmaPackets.PacketSize) + 4));
        }

        return data;
    }

    /// <summary>Random frames of random block layouts, each block with a vector value and a run-level value.</summary>
    /// <summary>Random frames of random block layouts and coefficient codings.</summary>
    private static (List<Bits> Frames, List<List<Block>> Layouts) RandomFrames(int count, int seed)
    {
        var random = new Random(seed);
        int[][] layouts = [[512], [256, 256], [256, 128, 128], [128, 128, 256], [128, 256, 128], [128, 128, 128, 128]];
        var frames = new List<Bits>();
        var all = new List<List<Block>>();
        int Sign() => random.Next(2) == 0 ? 1 : -1;
        for (int f = 0; f < count; f++)
        {
            int[] layout = layouts[random.Next(layouts.Length)];
            List<Block> blocks;
            if (random.Next(10) == 0)
            {
                blocks = [new Block(512, [0, 0, 0, 0], Silent: true)];
            }
            else
            {
                blocks = [.. layout.Select((length, i) =>
                {
                    int[] vector = random.Next(3) switch
                    {
                        0 => [.. Enumerable.Range(0, 4).Select(_ => random.Next(0, 3) * Sign())],                                  // one code for four
                        1 => [random.Next(6, 16) * Sign(), 0, random.Next(0, 16) * Sign(), random.Next(1, 9) * Sign()],             // pairs
                        _ => [random.Next(16, 340) * Sign(), random.Next(0, 99), 0, random.Next(100, 356) * Sign()],               // singles, long values
                    };
                    int symbol = random.Next(4) == 0 ? 0 : random.Next(2, 60);
                    int[]? factors = layout.Length == 1 && random.Next(2) == 0 ? [.. Enumerable.Range(0, Bands(length)).Select(_ => random.Next(56, 65))] : null;
                    int scaleSymbol = i == layout.Length - 1 && i > 0 && random.Next(2) == 0 ? ScaleChangeFor(random, Bands(length)) : -1;
                    return new Block(length, vector, symbol, random.Next(2) == 0, random.Next(1, 256), random.Next(0, 5), random.Next(-20, 21),
                        factors, factors is null ? 1 : random.Next(1, 5), scaleSymbol, random.Next(2) == 0);
                })];
            }

            all.Add(blocks);
            frames.Add(MonoFrame(blocks, fill: random.Next(300, 1400), startSkip: f == 0 ? 512 : -1, endSkip: f == count - 1 ? 128 : -1));
        }

        return (frames, all);
    }

    /// <summary>A run-level scale factor symbol whose run stays inside <paramref name="bands"/>.</summary>
    private static int ScaleChangeFor(Random random, int bands)
    {
        while (true)
        {
            int s = random.Next(2, XmaTables.ScaleRunRuns.Length);
            if (XmaTables.ScaleRunRuns[s] < bands)
            {
                return s;
            }
        }
    }

    /// <summary>
    /// What the decoder should give for <paramref name="layouts"/>, straight from the definitions:
    /// each block's inverse MDCT (n coefficients, 2n samples centred on the block) under a sine
    /// window whose slopes are as wide as the smaller neighbour, summed. Index 0 is 256 samples
    /// before the first frame, as the decoder's output; a silent 512-sample block follows the last.
    /// </summary>
    private static double[] Synthesize(List<List<Block>> layouts)
    {
        var blocks = new List<(int Start, Block B)>();
        int at = 0;
        foreach (Block b in layouts.SelectMany(l => l))
        {
            blocks.Add((at, b));
            at += b.Length;
        }

        double[] output = new double[at + 512];
        for (int j = 0; j < blocks.Count; j++)
        {
            (int start, Block b) = blocks[j];
            if (b.Silent)
            {
                continue;
            }

            int n = b.Length;
            double[] x = Coefficients(b);
            int left = Math.Min(j == 0 ? 512 : blocks[j - 1].B.Length, n);
            int right = Math.Min(j + 1 < blocks.Count ? blocks[j + 1].B.Length : 512, n);
            for (int m = 0; m < 2 * n; m++)
            {
                double y = 0;
                for (int k = 0; k < n; k++)
                {
                    if (x[k] != 0)
                    {
                        y += x[k] * Math.Cos(Math.PI / n * (m + 0.5 + (n / 2.0)) * (k + 0.5));
                    }
                }

                int index = start - (n / 2) + m + 256;
                if (index >= 0 && index < output.Length)
                {
                    output[index] += -2.0 / n / 32768.0 * y * Window(m - (n / 2), n, left, right);
                }
            }
        }

        return output;
    }

    /// <summary>The window of a block of <paramref name="n"/> at position <paramref name="t"/> from its start, rising over <paramref name="left"/> around its start and falling over <paramref name="right"/> around its end.</summary>
    private static double Window(int t, int n, int left, int right)
    {
        static double Rise(int d, int width) => d < 0 ? 0 : d >= width ? 1 : Math.Sin((d + 0.5) * Math.PI / (2.0 * width));
        return Rise(t + (left / 2), left) * Rise(n + (right / 2) - 1 - t, right);
    }

    /// <summary>A block's dequantised coefficients: values × 10^((quantiser step − (loudest factor − band factor) × factor step) / 20).</summary>
    private static double[] Coefficients(Block b)
    {
        int[] edges = new XmaFrameDecoder(1, 32000).BandEdges(int.Log2(512 / b.Length)).ToArray();
        int bands = edges.Length - 1;
        int[] factors = new int[bands];
        int value = 45 / b.FactorStep;
        for (int band = 0; band < bands; band++)
        {
            value += (b.Factors?[band] ?? 60) - 60;
            factors[band] = b.Factors is null ? 45 : value;
        }

        if (b.ScaleSymbol >= 2)
        {
            int level = XmaTables.ScaleRunLevels[b.ScaleSymbol];
            factors[XmaTables.ScaleRunRuns[b.ScaleSymbol]] += b.ScalePositive ? level : -level;
        }

        int max = factors.Max();
        double Gain(int k)
        {
            int band = 0;
            while (edges[band + 1] <= k)
            {
                band++;
            }

            return Math.Pow(10, (90 + b.QuantStep - ((max - factors[band]) * b.FactorStep)) / 20.0);
        }

        double[] x = new double[b.Length];
        for (int k = 0; k < 4; k++)
        {
            x[k] = b.Vector[k] * Gain(k);
        }

        if (b.RunSymbol == 0)
        {
            x[4 + b.EscapeRun] = (b.RunPositive ? b.EscapeLevel : -b.EscapeLevel) * Gain(4 + b.EscapeRun);
        }
        else if (b.RunSymbol > 1)
        {
            int at = 4 + XmaTables.Coef0Runs[b.RunSymbol];
            int level = XmaTables.Coef0Levels[b.RunSymbol];
            x[at] = (b.RunPositive ? level : -level) * Gain(at);
        }

        return x;
    }

    private static float[] DecodeRaw(XmaFrameDecoder decoder, IReadOnlyList<Bits> frames, int channels = 1)
    {
        var raw = new List<float>();
        float[] output = new float[512 * channels];
        foreach (Bits f in frames)
        {
            XmaFrameInfo info = decoder.Decode(f.ToBytes(), output);
            Assert.Equal(f.Count, info.Length);
            Assert.Equal(2, info.Spare);
            raw.AddRange(output);
        }

        decoder.Flush(output);
        raw.AddRange(output);
        return [.. raw];
    }

    private static float[] ReadAll(IPcmSource pcm)
    {
        float[] samples = new float[pcm.Length * pcm.Channels];
        int at = 0;
        while (at < samples.Length)
        {
            int read = pcm.Read(samples.AsSpan(at));
            if (read == 0)
            {
                break;
            }

            at += read * pcm.Channels;
        }

        return samples;
    }

    // ------------------------------------------------------------------ bit reading

    [Fact]
    public void BitReaderReadsMostSignificantFirst()
    {
        byte[] data = [0b1010_0011, 0b1111_0000, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0, 0x0F];
        var r = new XmaBitReader(data);
        Assert.Equal(0b101u, r.Read(3));
        Assert.Equal(0b00011u, r.Read(5));
        Assert.True(r.Bit());
        Assert.Equal(0b111u, r.Peek(3));
        Assert.Equal(-2, r.Signed(4));    // 1110
        Assert.Equal(13, r.Position);
    }

    [Fact]
    public void BitReaderSignedSkipsAndOverrun()
    {
        byte[] data = [0b1000_0001, 0b1111_1111, 0x00, 0xAA];
        var r = new XmaBitReader(data, bitLength: 30);
        Assert.Equal(-32, r.Signed(6));
        Assert.Equal(1, r.Signed(2));
        r.Skip(8);
        Assert.Equal(16, r.Position);
        r.Skip(8);
        Assert.Equal(0b1010u, r.Read(4));
        Assert.False(r.Overrun);
        Assert.Equal(0b1010u, r.Read(4));
        Assert.True(r.Overrun);           // 32 bits read of 30
        Assert.Equal(0u, r.Read(32));     // zeros past the data

        var at = new XmaBitReader(data, -1, startBit: 7);
        Assert.Equal(0b1_1111_1111u, at.Read(9));
        var far = new XmaBitReader(new byte[64], -1);
        far.Skip(300);
        Assert.Equal(300, far.Position);
    }

    [Fact]
    public void BitReaderMatchesAStringOfBits()
    {
        var random = new Random(5);
        byte[] data = new byte[100];
        random.NextBytes(data);
        string bits = string.Concat(data.Select(b => Convert.ToString(b, 2).PadLeft(8, '0')));
        var r = new XmaBitReader(data);
        int at = 0;
        while (at < bits.Length - 32)
        {
            int n = random.Next(0, 33);
            uint expected = n == 0 ? 0 : Convert.ToUInt32(bits.Substring(at, n), 2);
            Assert.Equal(expected, r.Read(n));
            at += n;
            Assert.Equal(at, r.Position);
        }
    }

    // ------------------------------------------------------------------ codes and tables

    public static TheoryData<string> Tables => ["scale", "scaleRun", "coef0", "coef1", "vec4", "vec2", "vec1"];

    private static (uint[] Codes, byte[] Lengths) Table(string name) => name switch
    {
        "scale" => (XmaTables.ScaleCodes.ToArray(), XmaTables.ScaleLengths.ToArray()),
        "scaleRun" => (XmaTables.ScaleRunCodes.ToArray(), XmaTables.ScaleRunLengths.ToArray()),
        "coef0" => (XmaTables.Coef0Codes.ToArray(), XmaTables.Coef0Lengths.ToArray()),
        "coef1" => (XmaTables.Coef1Codes.ToArray(), XmaTables.Coef1Lengths.ToArray()),
        "vec4" => (XmaTables.Vec4Codes.ToArray(), XmaTables.Vec4Lengths.ToArray()),
        "vec2" => (XmaTables.Vec2Codes.ToArray(), XmaTables.Vec2Lengths.ToArray()),
        _ => (XmaTables.Vec1Codes.ToArray(), XmaTables.Vec1Lengths.ToArray()),
    };

    [Theory]
    [MemberData(nameof(Tables))]
    public void CodeTablesArePrefixFreeAndComplete(string name)
    {
        (uint[] codes, byte[] lengths) = Table(name);
        // Prefix-free: no code is the start of another.
        for (int a = 0; a < codes.Length; a++)
        {
            for (int b = 0; b < codes.Length; b++)
            {
                if (a != b && lengths[a] <= lengths[b])
                {
                    Assert.False(codes[b] >> (lengths[b] - lengths[a]) == codes[a], $"{name}: code {a} starts code {b}");
                }
            }
        }

        // Complete: every bit string starts with some code (the Kraft sum is exactly 1).
        Assert.Equal(1.0, lengths.Sum(l => Math.Pow(2, -l)), 12);
        _ = new XmaVlc(codes, lengths); // its own overlap check
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void CodesReadBackAsTheirSymbols(string name)
    {
        (uint[] codes, byte[] lengths) = Table(name);
        var vlc = new XmaVlc(codes, lengths);
        var random = new Random(name.Length);
        int[] symbols = [.. Enumerable.Range(0, 3 * codes.Length).Select(i => i < codes.Length ? i : random.Next(codes.Length))];
        var w = new Bits();
        foreach (int s in symbols)
        {
            w.Code(codes, lengths, s);
        }

        byte[] data = w.ToBytes();
        var r = new XmaBitReader(data);
        foreach (int s in symbols)
        {
            Assert.Equal(s, vlc.Read(ref r));
        }

        Assert.Equal(w.Count, r.Position);
    }

    [Fact]
    public void TableShapesHold()
    {
        Assert.Equal(28, XmaTables.CriticalFrequencies.Length);
        Assert.Equal(XmaTables.ScaleRunCodes.Length, XmaTables.ScaleRunRuns.Length);
        Assert.Equal(XmaTables.ScaleRunCodes.Length, XmaTables.ScaleRunLevels.Length);
        Assert.Equal(XmaTables.Coef0Codes.Length, XmaTables.Coef0Runs.Length);
        Assert.Equal(XmaTables.Coef0Codes.Length, XmaTables.Coef0Levels.Length);
        Assert.Equal(XmaTables.Coef1Codes.Length, XmaTables.Coef1Runs.Length);
        Assert.Equal(XmaTables.Coef1Codes.Length, XmaTables.Coef1Levels.Length);
        Assert.Equal(XmaTables.Vec4Codes.Length, XmaTables.Vec4Values.Length);
        Assert.Equal(XmaTables.Vec2Codes.Length, XmaTables.Vec2Values.Length);
        // Escape and end-of-block symbols carry no level; every other run-level symbol does.
        Assert.Equal(0, XmaTables.Coef0Levels[0] + XmaTables.Coef0Levels[1] + XmaTables.Coef1Levels[0] + XmaTables.Coef1Levels[1]);
        Assert.DoesNotContain((byte)0, XmaTables.Coef0Levels[2..].ToArray());
        Assert.DoesNotContain((byte)0, XmaTables.Coef1Levels[2..].ToArray());
        // Vector symbols are distinct groups of magnitudes, each summing to at most 15.
        Assert.Equal(XmaTables.Vec4Values.Length - 1, XmaTables.Vec4Values[..^1].ToArray().Distinct().Count());
        Assert.All(XmaTables.Vec4Values[..^1].ToArray(), v => Assert.InRange((v >> 12) + ((v >> 8) & 15) + ((v >> 4) & 15) + (v & 15), 0, 15));
    }

    [Theory]
    [InlineData(32000, new[] { 0, 4, 8, 12, 16, 20, 24, 28, 36, 40, 48, 56, 64, 76, 88, 100, 120, 140, 168, 204, 248, 304, 384, 496, 512 })]
    [InlineData(44100, new[] { 0, 4, 8, 12, 16, 20, 24, 28, 36, 40, 48, 52, 64, 72, 84, 104, 124, 148, 180, 220, 280, 360, 480, 512 })]
    public void BandsFollowTheCriticalFrequencies(int rate, int[] edges)
    {
        Assert.Equal(edges, new XmaFrameDecoder(1, rate).BandEdges(0).ToArray());
        Assert.Equal(32000, XmaFrameDecoder.BandRate(32000));
        Assert.Equal(44100, XmaFrameDecoder.BandRate(32007));
        Assert.Equal(24000, XmaFrameDecoder.BandRate(22050));
        Assert.Equal(48000, XmaFrameDecoder.BandRate(48000));
    }

    // ------------------------------------------------------------------ transforms

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void InverseMdctMatchesTheFormula(int n)
    {
        var random = new Random(n);
        float[] x = [.. Enumerable.Range(0, n).Select(_ => (float)((random.NextDouble() * 2) - 1))];
        var imdct = new XmaImdct(n);
        float[] y = new float[2 * n];
        imdct.Inverse(x, y, 0.5f);
        float[] c = new float[n];
        imdct.DctIV(x, c);
        for (int t = 0; t < 2 * n; t++)
        {
            double expected = 0;
            for (int k = 0; k < n; k++)
            {
                expected += x[k] * Math.Cos(Math.PI / n * (t + 0.5 + (n / 2.0)) * (k + 0.5));
            }

            Assert.Equal(0.5 * expected, y[t], 1e-3 * Math.Sqrt(n));
        }

        for (int m = 0; m < n; m++)
        {
            double expected = 0;
            for (int k = 0; k < n; k++)
            {
                expected += x[k] * Math.Cos(Math.PI / n * (m + 0.5) * (k + 0.5));
            }

            Assert.Equal(expected, c[m], 1e-3 * Math.Sqrt(n));
        }
    }

    [Fact]
    public void WindowsAndTransformRebuildASignal()
    {
        // Forward MDCT by the formula under the decoder's windows, then the decoder's inverse:
        // overlap-adding gives the signal back wherever two blocks overlap (time-domain aliasing cancels).
        int[] sizes = [512, 256, 128, 128, 512, 128, 256, 512];
        int total = sizes.Sum();
        var random = new Random(9);
        double[] signal = [.. Enumerable.Range(0, total + 512).Select(_ => (random.NextDouble() * 2) - 1)];
        double[] rebuilt = new double[signal.Length];
        int start = 256; // room for the first block's left half
        for (int j = 0; j < sizes.Length; j++)
        {
            int n = sizes[j];
            int left = Math.Min(j == 0 ? n : sizes[j - 1], n);
            int right = Math.Min(j + 1 < sizes.Length ? sizes[j + 1] : n, n);
            float[] x = new float[n];
            for (int k = 0; k < n; k++)
            {
                double sum = 0;
                for (int m = 0; m < 2 * n; m++)
                {
                    int t = start - (n / 2) + m;
                    sum += signal[t] * Window(m - (n / 2), n, left, right) * Math.Cos(Math.PI / n * (m + 0.5 + (n / 2.0)) * (k + 0.5));
                }

                x[k] = (float)sum;
            }

            float[] y = new float[2 * n];
            new XmaImdct(n).Inverse(x, y, 2f / n);
            for (int m = 0; m < 2 * n; m++)
            {
                rebuilt[start - (n / 2) + m] += y[m] * Window(m - (n / 2), n, left, right);
            }

            start += n;
        }

        // From the end of the first block's rising slope to the start of the last block's falling one.
        for (int t = 256 + (sizes[0] / 2); t < 256 + total - (sizes[^1] / 2); t++)
        {
            Assert.Equal(signal[t], rebuilt[t], 1e-4);
        }
    }

    // ------------------------------------------------------------------ frames

    [Fact]
    public void HandBuiltFramesDecodeToTheDefinition()
    {
        (List<Bits> frames, List<List<Block>> layouts) = RandomFrames(12, seed: 1);
        float[] raw = DecodeRaw(new XmaFrameDecoder(1, 32000), frames);
        double[] expected = Synthesize(layouts);
        Assert.Equal(expected.Length, raw.Length);
        double peak = expected.Max(Math.Abs);
        Assert.True(peak > 0.01);
        for (int i = 0; i < raw.Length; i++)
        {
            Assert.True(Math.Abs(expected[i] - raw[i]) < 2e-5 * Math.Max(1, peak), $"sample {i}: {raw[i]} vs {expected[i]}");
        }
    }

    [Fact]
    public void FrameHeaderFieldsAreRead()
    {
        Block block = new(512, [3, 0, 0, 0], RunSymbol: 2);
        Bits frame = MonoFrame([block], startSkip: 512, endSkip: 300, more: false);
        XmaFrameInfo info = new XmaFrameDecoder(1, 32000).Decode(frame.ToBytes(), new float[512]);
        Assert.Equal(frame.Count, info.Length);
        Assert.Equal(frame.Count - 2, info.Consumed);
        Assert.Equal(512, info.StartSkip);
        Assert.Equal(300, info.EndSkip);
        Assert.False(info.MoreFrames);
        Assert.Equal(1, info.Subframes);
    }

    [Fact]
    public void ReservedBitIsRejected()
    {
        Bits frame = MonoFrame([new Block(512, [3, 0, 0, 0], RunSymbol: 2)]);
        // The reserved bit follows the 15-bit length, the layout flag, one length bit, the gain byte, the skip flag and the fill flag.
        frame.List[15 + 1 + 1 + 8 + 1 + 1] = true;
        Assert.Throws<InvalidDataException>(() => new XmaFrameDecoder(1, 32000).Decode(frame.ToBytes(), new float[512]));
    }

    /// <summary>A stereo frame of one 512 block per channel, each with one value at coefficient 0, coupled as <paramref name="coupling"/>: "ms", "none" or "bands-off".</summary>
    private static Bits StereoFrame(int left, int right, string coupling)
    {
        var w = new Bits();
        w.Put(0, 15).Put("1").Put("0");  // length; shared layout; one 512 subframe
        w.Put("0");                      // no post-processing matrix
        w.Put(0, 8).Put("0");            // gain; no skips
        w.Put("0").Put("0");             // no fill; reserved
        w.Put("0");                      // a defined channel transform follows
        switch (coupling)
        {
            case "ms":
                w.Put("0").Put("1");     // sum and difference, in every band
                break;
            case "bands-off":
                w.Put("0").Put("0");     // sum and difference, band by band…
                for (int b = 0; b < Bands(512); b++)
                {
                    w.Put("0");          // …but in none
                }

                break;
            default:
                w.Put("10");             // not coupled
                break;
        }

        w.Put(left != 0).Put(right != 0); // which channels send coefficients
        if (left != 0 || right != 0)
        {
            w.Put("0").Put(0, 6);            // no vector counts; quantiser step 90
            w.Put("000").Put("0").Put("0");  // no step modifiers
            for (int c = 0; c < 2; c++)
            {
                w.Put("00");
                for (int b = 0; b < Bands(512); b++)
                {
                    w.Code(XmaTables.ScaleCodes, XmaTables.ScaleLengths, 60);
                }
            }
        }

        foreach (int value in new[] { left, right })
        {
            if (value == 0)
            {
                continue;
            }

            w.Put("0");
            PutVector(w, [value, 0, 0, 0]);
            w.Code(XmaTables.Coef0Codes, XmaTables.Coef0Lengths, 1);
        }

        w.Put("0").Put("0");
        Patch(w, 0, (uint)w.Count, 15);
        return w;
    }

    [Theory]
    [InlineData("ms", 5, 2, 3.0, 7.0)]
    [InlineData("none", 5, 2, 5.0, 2.0)]
    [InlineData("bands-off", 5, 2, 5 * 181.0 / 128, 2 * 181.0 / 128)]
    [InlineData("ms", 4, 0, 4.0, 4.0)]
    public void StereoChannelsCouple(string coupling, int left, int right, double first, double second)
    {
        float[] raw = DecodeRaw(new XmaFrameDecoder(2, 32000), [StereoFrame(left, right, coupling), StereoFrame(0, 0, "none")], channels: 2);
        // One coefficient at 0 in a 512 block: the decoder's output is that block's windowed inverse MDCT.
        double[] unit = Synthesize([[new Block(512, [1, 0, 0, 0])]]);
        for (int i = 0; i < 1024; i++)
        {
            Assert.Equal(first * unit[i], raw[2 * i], 1e-5);
            Assert.Equal(second * unit[i], raw[(2 * i) + 1], 1e-5);
        }
    }

    // ------------------------------------------------------------------ packets

    [Fact]
    public void PacketHeaderFieldsAreRead()
    {
        XmaPacketHeader h = XmaPacketHeader.Read([0b0011_1100, 0b0000_0011, 0b1110_1001, 0x05]);
        Assert.Equal(15, h.Frames);
        Assert.Equal(0x7D, h.FirstFrame);
        Assert.Equal(1, h.Metadata);
        Assert.Equal(5, h.Skip);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FramesAreFoundThroughPackets(bool running)
    {
        (List<Bits> frames, _) = RandomFrames(60, seed: running ? 2 : 3);
        int spanning = 0;
        byte[] data = running ? PackRunning(frames, out spanning) : PackWhole(frames);
        XmaInspection inspection = Xma2Audio.Inspect(new MemoryByteSource(data), 1, 32000);
        Assert.Equal(60, inspection.Frames);
        Assert.Equal(0, inspection.LengthMismatches);
        Assert.Equal(0, inspection.FrameErrors);
        Assert.Equal(0, inspection.FrameCountMismatches);
        Assert.Equal(0, inspection.OffsetMismatches);
        Assert.Equal(0, inspection.OddPadding);
        Assert.Equal(spanning, inspection.SpanningFrames);
        Assert.True(running ? spanning > 0 : inspection.Packets > 3);
        Assert.Equal([(0, 512)], inspection.StartSkips);
        Assert.Equal([(59, 128)], inspection.EndSkips);

        // Decoded through packets: the frames' output from sample 576 on.
        using IPcmSource pcm = Xma2Audio.Open(new MemoryByteSource(data), 1, 32000, 0);
        Assert.Equal((61 * 512) - Xma2Audio.Delay, pcm.Length);
        float[] samples = ReadAll(pcm);
        float[] raw = DecodeRaw(new XmaFrameDecoder(1, 32000), frames);
        Assert.Equal(raw.AsSpan(Xma2Audio.Delay).ToArray(), samples);
    }

    [Fact]
    public void InterleavedPacketsAreSkipped()
    {
        (List<Bits> frames, _) = RandomFrames(30, seed: 4);
        byte[] own = PackWhole(frames);
        int count = own.Length / XmaPackets.PacketSize;
        // Another stream's packet (all ones) after each of ours; ours say to skip it.
        byte[] data = new byte[2 * own.Length];
        for (int p = 0; p < count; p++)
        {
            own.AsSpan(p * 2048, 2048).CopyTo(data.AsSpan(2 * p * 2048));
            data[(2 * p * 2048) + 3] = 1;
            data.AsSpan(((2 * p) + 1) * 2048, 2048).Fill(0xFF);
        }

        using IPcmSource straight = Xma2Audio.Open(new MemoryByteSource(own), 1, 32000, 0);
        using IPcmSource skipping = Xma2Audio.Open(new MemoryByteSource(data), 1, 32000, 0);
        Assert.Equal(ReadAll(straight), ReadAll(skipping));
    }

    // ------------------------------------------------------------------ seeking

    [Fact]
    public void PacketBeforeFindsTheLastPacketStartingInTime()
    {
        long[] first = [0, 15, -1, 31, 46];
        Assert.Equal((0, 0L), Xma2Audio.PacketBefore(first, 0));
        Assert.Equal((0, 0L), Xma2Audio.PacketBefore(first, 14));
        Assert.Equal((1, 15L), Xma2Audio.PacketBefore(first, 15));
        Assert.Equal((1, 15L), Xma2Audio.PacketBefore(first, 30));
        Assert.Equal((3, 31L), Xma2Audio.PacketBefore(first, 45));
        Assert.Equal((4, 46L), Xma2Audio.PacketBefore(first, 1000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeekingGivesWhatDecodingStraightGives(bool running)
    {
        (List<Bits> frames, _) = RandomFrames(80, seed: running ? 6 : 7);
        byte[] data = running ? PackRunning(frames, out _) : PackWhole(frames);
        long stated = (80 * 512) - 700;
        using IPcmSource pcm = Xma2Audio.Open(new MemoryByteSource(data), 1, 32000, stated);
        Assert.Equal(stated, pcm.Length);
        float[] straight = ReadAll(pcm);
        Assert.Equal(0, pcm.Read(new float[16]));
        float[] buffer = new float[3000];
        foreach (long target in new long[] { 0, 1, 255, 256, 511, 512, 4000, 7679, 7680, 20000, stated - 3000, stated - 1 })
        {
            pcm.Seek(target);
            Assert.Equal(target, pcm.Position);
            int read = pcm.Read(buffer);
            Assert.Equal((int)Math.Min(buffer.Length, stated - target), read);
            Assert.Equal(straight.AsSpan((int)target, read).ToArray(), buffer.AsSpan(0, read).ToArray());
        }

        pcm.Seek(stated + 100);
        Assert.Equal(stated, pcm.Position);
        Assert.Equal(0, pcm.Read(buffer));
    }

    [Fact]
    public void SeekTableIsCheckedAgainstHeaders()
    {
        (List<Bits> frames, _) = RandomFrames(40, seed: 8);
        byte[] data = PackWhole(frames);
        int count = data.Length / XmaPackets.PacketSize;
        var packets = new XmaPackets(new MemoryByteSource(data));
        uint[] table = new uint[count];
        uint start = 0;
        for (int p = 0; p < count; p++)
        {
            table[p] = start;
            start += (uint)(512 * packets.Header(p).Frames);
        }

        XmaInspection good = Xma2Audio.Inspect(new MemoryByteSource(data), 1, 32000, table);
        Assert.True(good.SeekTableChecked);
        Assert.Equal(0, good.SeekTableMismatches);
        var source = (Xma2PcmSource)Xma2Audio.Open(new MemoryByteSource(data), 1, 32000, 0, table);
        Assert.False(source.SeekTableDisagrees);

        table[^1] += 512;
        Assert.Equal(1, Xma2Audio.Inspect(new MemoryByteSource(data), 1, 32000, table).SeekTableMismatches);
        Assert.True(((Xma2PcmSource)Xma2Audio.Open(new MemoryByteSource(data), 1, 32000, 0, table)).SeekTableDisagrees);
    }

    [Fact]
    public void OpenRejectsWhatItCannotDecode()
    {
        byte[] packet = new byte[2048];
        Assert.Throws<InvalidDataException>(() => Xma2Audio.Open(new MemoryByteSource(packet), 3, 32000, 0));
        Assert.Throws<InvalidDataException>(() => Xma2Audio.Open(new MemoryByteSource(new byte[100]), 1, 32000, 0));
    }

    [Fact]
    public void ShortDataIsPaddedToTheStatedLength()
    {
        (List<Bits> frames, _) = RandomFrames(10, seed: 10);
        using IPcmSource pcm = Xma2Audio.Open(new MemoryByteSource(PackWhole(frames)), 1, 32000, 20000);
        float[] samples = ReadAll(pcm);
        Assert.Equal(20000, samples.Length);
        Assert.All(samples.AsSpan((11 * 512) - Xma2Audio.Delay).ToArray(), s => Assert.Equal(0f, s));
    }
}
