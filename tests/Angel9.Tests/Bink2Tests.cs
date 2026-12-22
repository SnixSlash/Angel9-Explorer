using System.Buffers.Binary;
using Angel9.Core.IO;
using Angel9.Formats.Media.Bink2;

namespace Angel9.Tests;

/// <summary>The Bink 2 decoder on synthetic data: container, bit syntax, transforms, filters, colour and audio.</summary>
public sealed class Bink2Tests
{
    // ------------------------------------------------------------------ helpers

    /// <summary>Writes bits least significant first, as the decoder reads them.</summary>
    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _count;

        /// <summary>Bits in read order, e.g. "0110".</summary>
        public BitWriter Put(string bits)
        {
            foreach (char c in bits)
            {
                if (_count % 8 == 0)
                {
                    _bytes.Add(0);
                }

                if (c == '1')
                {
                    _bytes[^1] |= (byte)(1 << (_count % 8));
                }

                _count++;
            }

            return this;
        }

        /// <summary><paramref name="n"/> bits of <paramref name="value"/>, lowest first.</summary>
        public BitWriter Put(uint value, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Put(((value >> i) & 1) != 0 ? "1" : "0");
            }

            return this;
        }

        public BitWriter Align(int bits)
        {
            while (_count % bits != 0)
            {
                Put("0");
            }

            return this;
        }

        public byte[] ToArray() => [.. _bytes];
    }

    /// <summary>A video packet: frame flags, the slice end table, then the slices.</summary>
    private static byte[] Packet(uint frameFlags, params byte[][] slices)
    {
        var packet = new List<byte>();
        packet.AddRange(BitConverter.GetBytes(frameFlags));
        int end = 4 * slices.Length;
        for (int i = 0; i < slices.Length - 1; i++)
        {
            end += slices[i].Length;
            packet.AddRange(BitConverter.GetBytes((uint)end));
        }

        foreach (byte[] slice in slices)
        {
            packet.AddRange(slice);
        }

        return [.. packet];
    }

    /// <summary>A Bink 2 file: header, track table, frame index, frames (padded to even sizes: bit 0 of an index entry is the keyframe flag).</summary>
    private static byte[] File(char revision, int width, int height, int videoFlags, (ushort Rate, ushort Flags, uint Id)[] tracks, params (bool Key, byte[] Body)[] frames)
    {
        frames = [.. frames.Select(f => (f.Key, f.Body.Length % 2 == 0 ? f.Body : [.. f.Body, 0]))];
        int header = 44 + (revision >= 'i' ? 4 : 0) + (12 * tracks.Length) + (4 * frames.Length);
        int total = header + frames.Sum(f => f.Body.Length);
        var data = new byte[total];
        Span<byte> h = data;
        h[0] = (byte)'K';
        h[1] = (byte)'B';
        h[2] = (byte)'2';
        h[3] = (byte)revision;
        uint[] fields = [(uint)(total - 8), (uint)frames.Length, (uint)frames.Max(f => f.Body.Length), 0, (uint)width, (uint)height, 30, 1, (uint)videoFlags, (uint)tracks.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[(4 + (4 * i))..], fields[i]);
        }

        int at = 44 + (revision >= 'i' ? 4 : 0);
        foreach ((ushort _, ushort _, uint _) in tracks)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[at..], 4096);
            at += 4;
        }

        foreach ((ushort rate, ushort flags, uint _) in tracks)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h[at..], rate);
            BinaryPrimitives.WriteUInt16LittleEndian(h[(at + 2)..], flags);
            at += 4;
        }

        foreach ((ushort _, ushort _, uint id) in tracks)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[at..], id);
            at += 4;
        }

        int offset = header;
        foreach ((bool key, byte[] body) in frames)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[at..], (uint)offset | (key ? 1u : 0));
            at += 4;
            body.CopyTo(h[offset..]);
            offset += body.Length;
        }

        return data;
    }

    private static Bink2Video Open(byte[] file) => Bink2Video.Open(new MemoryByteSource(file));

    /// <summary>
    /// One INTRA macroblock of a keyframe with nothing coded: dq 0, then per plane "pattern
    /// as before" and "no DC residuals" (plus the second-run-table bit for luma and alpha).
    /// </summary>
    private static void FlatIntra(BitWriter w, bool alpha = false)
    {
        w.Put("1");          // dq = 0: q stays 16
        w.Put("1").Put("0").Put("0"); // Y: pattern 0, no second table, no DCs
        w.Put("1").Put("0"); // C1
        w.Put("1").Put("0"); // C2
        if (alpha)
        {
            w.Put("1").Put("0").Put("0");
        }
    }

    /// <summary>As <see cref="FlatIntra"/>, with a luma DC residual of +128 on block 0 (the rest predicts from it).</summary>
    private static void BrighterIntra(BitWriter w)
    {
        w.Put("1");
        w.Put("1").Put("0");
        w.Put("1");                        // DC residuals follow
        w.Put("111110").Put("01").Put("0"); // c = 2^2 + 2 + 2 = 8, positive: (8 × 16384 + 512) >> 10 = 128
        for (int i = 1; i < 16; i++)
        {
            w.Put("0");
        }

        w.Put("1").Put("0");
        w.Put("1").Put("0");
    }

    private static byte[] Decode(Bink2Decoder decoder)
    {
        decoder.DecodeNext();
        Bink2Video video = decoder.Video;
        byte[] bgra = new byte[video.Width * video.Height * 4];
        decoder.CopyToBgra(bgra, video.Width * 4);
        return bgra;
    }

    // ------------------------------------------------------------------ container

    [Fact]
    public void ContainerHeaderTracksAndIndex()
    {
        byte[] frame0 = [3, 0, 0, 0, 7, 8, 9, 0, 0, 0, 0, 0xAA, 0xBB, 0xCC];
        byte[] frame1 = [1, 0, 0, 0, 5, 2, 0, 0, 0, 6, 7, 0xCC];
        byte[] file = File('j', 100, 50, Bink2Video.AlphaFlag | 2, [(44100, 0x2000, 7), (22050, 0x1000, 9)], (true, frame0), (false, frame1), (true, [1, 2, 3]));
        Bink2Video video = Open(file);
        Assert.Equal('j', video.Revision);
        Assert.Equal((100, 50, 3), (video.Width, video.Height, video.FrameCount));
        Assert.Equal(30.0, video.FramesPerSecond);
        Assert.True(video.HasAlpha);
        Assert.Equal(2, video.AudioTracks.Count);
        Assert.Equal(new Bink2AudioTrack(44100, 2, false, 7), video.AudioTracks[0] with { Flags = 0, MaxDecodedSize = 0 });
        Assert.Equal((22050, 1, true, 9, 0x1000), (video.AudioTracks[1].SampleRate, video.AudioTracks[1].Channels, video.AudioTracks[1].IsDct, video.AudioTracks[1].Id, video.AudioTracks[1].Flags));
        Assert.True(video.IsKeyframe(0));
        Assert.False(video.IsKeyframe(1));
        Assert.Equal(0, video.KeyframeAtOrBefore(1));
        Assert.Equal(2, video.KeyframeAtOrBefore(2));
        Assert.Equal(frame0.Length, video.FrameSize(0));
        Assert.Equal(4, video.FrameSize(2)); // padded to an even size

        byte[] read = new byte[video.FrameSize(0)];
        video.ReadFrame(0, read);
        Assert.Equal(frame0, read);
        Assert.Equal(11, video.VideoPacketStart(read));
        Assert.Equal([7, 8, 9], video.AudioPayload(read, 0).ToArray());
        Assert.True(video.AudioPayload(read, 1).IsEmpty);

        byte[] buffer = [];
        Assert.Equal(2, video.ReadAudioPayload(1, 1, ref buffer));
        Assert.Equal([6, 7], buffer[..2]);
    }

    [Fact]
    public void ContainerRejectsBrokenHeaders()
    {
        byte[] good = File('n', 64, 32, 3, [], (true, [7, 8]), (false, [9]));
        Assert.Equal(2, Open(good).FrameCount);

        Assert.Throws<InvalidDataException>(() => Open([.. "RIFF0000"u8, .. new byte[60]]));
        byte[] zeroWidth = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(zeroWidth.AsSpan(20), 0);
        Assert.Throws<InvalidDataException>(() => Open(zeroWidth));
        byte[] noRate = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(noRate.AsSpan(32), 0);
        Assert.Throws<InvalidDataException>(() => Open(noRate));
        byte[] backwards = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(backwards.AsSpan(52), BinaryPrimitives.ReadUInt32LittleEndian(backwards.AsSpan(48)) & ~1u);
        Assert.Throws<InvalidDataException>(() => Open(backwards));
        Assert.Throws<InvalidDataException>(() => Open(good[..50]));
    }

    [Fact]
    public void SliceRowsFollowTheVideoFlags()
    {
        Assert.Equal([0, 17, 34], Bink2Decoder.SliceRows('h', 1080, 0));
        Assert.Equal([0, 12, 23, 34], Bink2Decoder.SliceRows('k', 1080, 1));
        Assert.Equal([0, 6, 12, 18, 23], Bink2Decoder.SliceRows('n', 720, 2));
        Assert.Equal(9, Bink2Decoder.SliceRows('n', 1080, 0x00040013).Length);
        Assert.Equal([0, 3], Bink2Decoder.SliceRows('g', 96, 3)); // under 128 rows: one slice
        Assert.Equal([0, 2, 4], Bink2Decoder.SliceRows('g', 100, 3));
    }

    // ------------------------------------------------------------------ bit syntax

    [Fact]
    public void BitReaderReadsLowBitsFirst()
    {
        byte[] data = new BitWriter().Put("1").Put("0110").Put(0x1234_5678u, 32).Put("111").Put("0001").Put("1111111111111").ToArray();
        var br = new Bink2BitReader(data);
        Assert.True(br.Bit());
        Assert.Equal(0b0110u, br.Bits(4)); // "0110" read in order: bit 0 = 0, bit 1 = 1, bit 2 = 1, bit 3 = 0
        Assert.Equal(0x1234_5678u, br.Bits(32));
        Assert.Equal(3, br.Ones(12));       // three ones, then the zero that ends them
        Assert.Equal(2, br.Zeros(12));      // continues: "001" was left after the terminator
        Assert.Equal(12, br.Ones(12));      // stops at the limit without a terminator
        Assert.Equal(1 + 4 + 32 + 4 + 3 + 12, br.Position);
        Assert.False(br.Overrun);
        br.Skip(64);
        Assert.True(br.Overrun);
        Assert.Equal(0u, br.Bits(8)); // zeros past the end

        var mid = new Bink2BitReader(data, startBit: 5);
        Assert.Equal(0x1234_5678u, mid.Bits(32));
        mid.Align(8);
        Assert.Equal(40, mid.Position);
    }

    [Fact]
    public void CodeTablesAreRoundTrips()
    {
        foreach ((string[] codes, Bink2Vlc table) in new[]
        {
            (Bink2Tables.SkipCodes0, Bink2Tables.Skip0),
            (Bink2Tables.SkipCodes1, Bink2Tables.Skip1),
            (Bink2Tables.MotionCodes, Bink2Tables.Motion),
        })
        {
            var w = new BitWriter();
            foreach (string code in codes)
            {
                w.Put(code);
            }

            var br = new Bink2BitReader(w.ToArray());
            for (int symbol = 0; symbol < codes.Length; symbol++)
            {
                Assert.Equal(symbol, br.Read(table));
            }

            Assert.Equal(codes.Sum(c => c.Length), br.Position);
        }

        Assert.Throws<ArgumentException>(() => new Bink2Vlc(["0", "01"])); // not prefix-free
    }

    [Fact]
    public void QuantiserDeltaAndPatterns()
    {
        (string Bits, int Value)[] dq = [("1", 0), ("010", 1), ("011", -1), ("0011", -2), ("000100", 3), ("000110", 4), ("000111", -4), ("0000000000", 5), ("0000111111", -36)];
        foreach ((string bits, int value) in dq)
        {
            var br = new Bink2BitReader(new BitWriter().Put(bits).ToArray());
            Assert.Equal(value, Bink2Slice.ReadDq(ref br));
            Assert.Equal(bits.Length, br.Position);
        }

        // Luma: few bits set before, so nibbles one by one; then the second-table bit.
        var luma = new Bink2BitReader(new BitWriter().Put("0").Put("0").Put("0101").Put("111").Put("1").ToArray());
        Assert.Equal(0xAu | (0xAu << 16), Bink2Slice.ReadLumaCbp(ref luma, 0, 0));
        // Nine bits set before: the pattern is coded inverted.
        var inverted = new Bink2BitReader(new BitWriter().Put("1").Put("0").ToArray());
        Assert.Equal(0xFFFFu, Bink2Slice.ReadLumaCbp(ref inverted, 0x1FF, 0));
        // With frame flag 0x40000 an empty pattern has no second-table bit.
        var empty = new Bink2BitReader(new BitWriter().Put("1").ToArray());
        Assert.Equal(0u, Bink2Slice.ReadLumaCbp(ref empty, 0, 0x40000));
        Assert.Equal(1, empty.Position);

        // Chroma: "as before" keeps the high half and predicts the low one.
        var chroma = new Bink2BitReader(new BitWriter().Put("1").ToArray());
        Assert.Equal(0x3000Fu, Bink2Slice.ReadChromaCbp(ref chroma, 0x30003));
        var chromaCoded = new Bink2BitReader(new BitWriter().Put("0").Put("1100").Put("1").ToArray());
        Assert.Equal(0x30003u, Bink2Slice.ReadChromaCbp(ref chromaCoded, 0));
    }

    [Fact]
    public void AcCoefficientsRunsAndEscapes()
    {
        ReadOnlySpan<int> matrix = Bink2Tables.Inter[..64];
        short[] coef = new short[64];

        // Run 0, level 1, end of block.
        var br = new Bink2BitReader(new BitWriter().Put("1").Put("0").Put("0").Put("01").ToArray());
        Assert.Equal(1, Bink2Slice.ReadAc(ref br, coef, Bink2Tables.Skip0, matrix, 0));
        int at = Bink2Tables.Scan[1];
        Assert.Equal((short)((matrix[at] + 64) >> 7), coef[at]);
        Assert.Equal(1, coef.Count(c => c != 0));
        Assert.Equal(5, br.Position);

        // Run symbol 13: seven levels back to back, then the end; q 4 doubles them.
        var w = new BitWriter().Put("00111");
        for (int i = 0; i < 7; i++)
        {
            w.Put("0").Put("1"); // level 1, negative
        }

        br = new Bink2BitReader(w.Put("01").ToArray());
        Assert.Equal(7, Bink2Slice.ReadAc(ref br, coef, Bink2Tables.Skip0, matrix, 1));
        for (int pos = 1; pos < 8; pos++)
        {
            int i = Bink2Tables.Scan[pos];
            Assert.Equal((short)(((-matrix[i] * 2) + 64) >> 7), coef[i]);
        }
    }

    [Fact]
    public void MotionVectorDeltasAndPrediction()
    {
        int[] d = new int[8];
        var br = new Bink2BitReader(new BitWriter().Put("1").Put("011").Put("010").ToArray());
        Assert.Equal(1, Bink2Slice.ReadDeltas(ref br, d));
        Assert.Equal((1, -1), (d[0], d[1]));

        // Escape: zeros(12) = 0, so 4 bits plus 15; 18 is +9 and 19 is -10.
        var w = new BitWriter().Put("0").Put("0000").Put("1").Put(3, 4).Put("0000").Put("1").Put(4, 4).Put("1").Put("1");
        w.Put("1").Put("1").Put("1").Put("1");
        br = new Bink2BitReader(w.ToArray());
        Assert.Equal(4, Bink2Slice.ReadDeltas(ref br, d));
        Assert.Equal([9, -10, 0, 0], new[] { d[0], d[2], d[4], d[6] });

        // Prediction: x parts only, y as their negatives.
        static int[] Mv(params int[] x) => [x[0], -x[0], x[1], -x[1], x[2], -x[2], x[3], -x[3]];
        int[] l = Mv(1, 5, 0, 9), t = Mv(2, 0, 7, 3), tl = Mv(0, 0, 0, 4), deltas = Mv(1, 2, 3, 4);
        int[] output = new int[8];
        Bink2Slice.PredictVectors(4, deltas, false, false, l, t, tl, output);
        Assert.Equal([6, 8, 9, 12], new[] { output[0], output[2], output[4], output[6] });
        Assert.Equal(-12, output[7]);
        Bink2Slice.PredictVectors(4, deltas, true, true, l, t, tl, output);
        Assert.Equal([1, 3, 4, 7], new[] { output[0], output[2], output[4], output[6] });
        Bink2Slice.PredictVectors(1, Mv(10, 0, 0, 0), false, false, l, t, tl, output);
        Assert.All(new[] { output[0], output[2], output[4], output[6] }, x => Assert.Equal(15, x)); // 10 + median(4, 7, 5)
    }

    [Fact]
    public void DcPredictionUsesNeighbours()
    {
        int[] dc = new int[16];
        Bink2Slice.PredictDc(false, [0, 1, 2, 3], dc, default, default, default, 1024, 0, 2047);
        Assert.Equal([1024, 1025, 1026, 1029], dc[..4]); // block 3: L + T − TL clamped to max(L, T, TL)

        int[] left = [0, 100, 0, 300], top = [0, 0, 200, 400], topLeft = [0, 0, 0, 150];
        Bink2Slice.PredictDc(false, new int[4], dc, left, top, topLeft, 1024, 0, 2047);
        Assert.Equal([150, 350, 300, 350], dc[..4]);

        Bink2Slice.PredictDc(false, [5000, -9000, 0, 0], dc, default, default, default, 1024, 0, 2047);
        Assert.Equal([2047, 0], dc[..2]);
    }

    [Fact]
    public void EdgeFlagListsRawAndCoded()
    {
        bool[] flags = new bool[5];
        var raw = new Bink2BitReader(new BitWriter().Put("0").Put("10110").ToArray());
        Bink2Decoder.ReadEdgeFlags(ref raw, flags);
        Assert.Equal([true, false, true, true, false], flags);

        // The same flags as one literal group read the same.
        var coded = new Bink2BitReader(new BitWriter().Put("1").Put("0").Put("1").Put("0110").ToArray());
        Bink2Decoder.ReadEdgeFlags(ref coded, flags);
        Assert.Equal([true, false, true, true, false], flags);

        // A run of seven ones (6 + 1 extra), then a toggled run of zeros.
        flags = new bool[10];
        var runs = new Bink2BitReader(new BitWriter().Put("1").Put("1").Put("1").Put("1000").Put("1").ToArray());
        Bink2Decoder.ReadEdgeFlags(ref runs, flags);
        Assert.Equal([true, true, true, true, true, true, true, false, false, false], flags);
    }

    // ------------------------------------------------------------------ pixels

    [Fact]
    public void TransformOfDcAloneIsFlat()
    {
        foreach (int dc in new[] { 0, 1, 1024, 2047, -1023 })
        {
            short[] block = new short[64];
            block[0] = (short)((dc * 8) + 32);
            short[] result = new short[64];
            Bink2Dsp.IdctScalar(block, result);
            Assert.All(result, v => Assert.Equal(((dc * 8) + 32) >> 6, v));
        }
    }

    [Fact]
    public void TransformMatchesItsFormulaInExactArithmetic()
    {
        // The same butterflies with exact multipliers (5/4, 1/2, 11/16, 19/16, 1/4) and no
        // rounding: the integer transform may only differ by the rounding of its shifts.
        var random = new Random(7);
        for (int run = 0; run < 200; run++)
        {
            short[] block = new short[64];
            for (int i = 0; i < 1 + random.Next(10); i++)
            {
                block[random.Next(64)] = (short)random.Next(-600, 600);
            }

            short[] result = new short[64];
            Bink2Dsp.IdctScalar(block, result);
            double[] exact = ExactIdct(block);
            for (int i = 0; i < 64; i++)
            {
                Assert.InRange(result[i] - exact[i], -2.5, 1.5);
            }
        }
    }

    private static double[] ExactIdct(short[] block)
    {
        double[] a = [.. block.Select(v => (double)v)];
        static void Pass(double[] a, int start, int step)
        {
            double x0 = a[start], x1 = a[start + step], x2 = a[start + (2 * step)], x3 = a[start + (3 * step)];
            double x4 = a[start + (4 * step)], x5 = a[start + (5 * step)], x6 = a[start + (6 * step)], x7 = a[start + (7 * step)];
            double e0 = x0 + x4, e1 = x0 - x4, p = (1.25 * x2) + (0.5 * x6), q = (0.5 * x2) - (1.25 * x6);
            double g = x3 + x5, h = x3 - x5, u = x1 + g, w = x1 - g, r = h + x7, t = h - x7;
            double o0 = (1.1875 * u) + (0.25 * r), o3 = (0.25 * u) - (1.1875 * r), o1 = w + (0.6875 * t), o2 = (0.6875 * w) - t;
            double[] y = [e0 + p + o0, e1 + q + o1, e1 - q + o2, e0 - p + o3, e0 - p - o3, e1 - q - o2, e1 + q - o1, e0 + p - o0];
            for (int k = 0; k < 8; k++)
            {
                a[start + (k * step)] = y[k];
            }
        }

        for (int c = 0; c < 8; c++)
        {
            Pass(a, c, 8);
        }

        for (int r = 0; r < 8; r++)
        {
            Pass(a, 8 * r, 1);
        }

        double[] pixels = new double[64];
        for (int i = 0; i < 8; i++)
        {
            for (int j = 0; j < 8; j++)
            {
                pixels[(8 * i) + j] = a[(8 * j) + i] / 64;
            }
        }

        return pixels;
    }

    [Fact]
    public void VectorPathsMatchThePlainOnes()
    {
        var random = new Random(11);
        const int Stride = 48;
        byte[] source = new byte[Stride * 40];
        random.NextBytes(source);
        for (int run = 0; run < 100; run++)
        {
            // Inverse transform, put and add.
            short[] block = new short[64];
            for (int i = 0; i < 1 + random.Next(20); i++)
            {
                block[random.Next(64)] = (short)random.Next(-3000, 3000);
            }

            short[] plain = new short[64];
            Bink2Dsp.IdctScalar(block, plain);
            foreach (bool add in new[] { false, true })
            {
                byte[] expected = (byte[])source.Clone(), actual = (byte[])source.Clone();
                Bink2Dsp.WriteBlock(plain, expected, (3 * Stride) + 5, Stride, add);
                Bink2Dsp.Idct(block, actual, (3 * Stride) + 5, Stride, add);
                Assert.Equal(expected, actual);
            }

            // Motion compensation, every fraction.
            int fx = run % 2, fy = (run / 2) % 2;
            byte[] lumaPlain = new byte[16 * 16], lumaFast = new byte[16 * 16];
            Bink2Dsp.LumaScalar(source, (4 * Stride) + 4, Stride, lumaPlain, 0, 16, fx, fy);
            Bink2Dsp.Luma(source, (4 * Stride) + 4, Stride, lumaFast, 0, 16, fx, fy);
            Assert.Equal(lumaPlain, lumaFast);

            int cx = run % 4, cy = (run / 4) % 4;
            byte[] chromaPlain = new byte[8 * 8], chromaFast = new byte[8 * 8];
            Bink2Dsp.ChromaScalar(source, (2 * Stride) + 3, Stride, chromaPlain, 0, 8, cx, cy);
            Bink2Dsp.Chroma(source, (2 * Stride) + 3, Stride, chromaFast, 0, 8, cx, cy);
            Assert.Equal(chromaPlain, chromaFast);

            // Block DC from pixels.
            int index = random.Next(0, 20) + (random.Next(0, 20) * Stride);
            int sum = 0;
            for (int c = 0; c < 8; c++)
            {
                int[] p = [.. Enumerable.Range(0, 8).Select(r => (int)source[index + c + (r * Stride)])];
                static int Avg(int a, int b) => (a + b + 1) >> 1;
                sum += Avg(Avg(Avg(p[0], p[1]), Avg(p[2], p[3])), Avg(Avg(p[4], p[5]), Avg(p[6], p[7])));
            }

            Assert.Equal(sum, Bink2Dsp.BlockDc(source, index, Stride));
        }
    }

    [Fact]
    public void HalfPelFilterOnARamp()
    {
        const int Stride = 40;
        byte[] ramp = new byte[Stride * 40];
        for (int y = 0; y < 40; y++)
        {
            for (int x = 0; x < Stride; x++)
            {
                ramp[(y * Stride) + x] = (byte)((4 * x) + (2 * y));
            }
        }

        byte[] output = new byte[16 * 16];
        int at = (4 * Stride) + 4; // value 24
        Bink2Dsp.Luma(ramp, at, Stride, output, 0, 16, 1, 0);
        Assert.Equal(26, output[0]); // half way to the next pixel across
        Bink2Dsp.Luma(ramp, at, Stride, output, 0, 16, 0, 1);
        Assert.Equal(25, output[0]);
        Bink2Dsp.Chroma(ramp, at, Stride, output, 0, 8, 1, 0);
        Assert.Equal((byte)(((6 * 24) + (2 * 28) + 4) >> 3), output[0]);
        Assert.Equal(80, Bink2Dsp.LumaTap(0, 0, 0, 160, 160, 160));
    }

    [Fact]
    public void HiddenQuadrantVectorsStayAboveTheLine()
    {
        Assert.Equal(-32, Bink2Slice.AdjustHidden(0, 2160, 2160));
        Assert.Equal(-37, Bink2Slice.AdjustHidden(1, 2160, 2160));
        Assert.Equal(-40, Bink2Slice.AdjustHidden(-40, 2160, 2160));
        Assert.Equal(57, Bink2Slice.AdjustHidden(57, 2144, 2160)); // not hidden
    }

    [Fact]
    public void LoopFilterEdgesAndStrength()
    {
        byte[] data = [10, 20, 100, 110];
        Bink2LoopFilter.Edge(data, 0, 1, 3, 3);
        Assert.Equal([20, 40, 80, 100], data);
        data = [10, 20, 100, 110];
        Bink2LoopFilter.Edge(data, 0, 1, 1, 1);
        Assert.Equal([10, 40, 80, 110], data);
        data = [50, 50, 45, 45];
        Bink2LoopFilter.Edge(data, 0, 1, 2, 2);
        Assert.Equal([49, 49, 46, 46], data);

        static Bink2BlockInfo IntraBlock(int s, int dc) => new((short)(0x8000 | (s << 13) | dc), 0, 0);
        Assert.False(Bink2LoopFilter.Strength(IntraBlock(3, 0), IntraBlock(3, 9), out _, out _));
        Assert.True(Bink2LoopFilter.Strength(IntraBlock(3, 0), IntraBlock(1, 0), out int sa, out int sb));
        Assert.Equal((3, 1), (sa, sb));
        Assert.False(Bink2LoopFilter.Strength(new(0, 0, 0), new(0, 1, -1), out _, out _));
        Assert.True(Bink2LoopFilter.Strength(new(0, 0, 0), new(0, 2, 0), out sa, out sb));
        Assert.Equal((2, 2), (sa, sb));
    }

    [Fact]
    public void SmoothSurfaceOfAFlatGridIsFlat()
    {
        foreach (int dc in new[] { 0, 1000, 1027, 2047 })
        {
            byte[] pixels = new byte[64];
            Bink2LoopFilter.WriteSurface(Enumerable.Repeat(dc, 9).ToArray(), pixels, 0, 8);
            Assert.All(pixels, p => Assert.Equal((byte)Math.Clamp((dc + 4) >> 3, 0, 255), p));
        }

        byte[] ramp = new byte[64];
        Bink2LoopFilter.WriteSurface([800, 1000, 1000, 800, 1000, 1000, 800, 1000, 1000], ramp, 0, 8);
        Assert.Equal((1004 + ((-200 * 26624) >> 16)) >> 3, ramp[0]);
        Assert.Equal(1004 >> 3, ramp[7]);
    }

    [Fact]
    public void ColourConversionIsFullRangeBt601()
    {
        var y = new Bink2Plane(32, 32, 0);
        var cr = new Bink2Plane(16, 16, 0);
        var cb = new Bink2Plane(16, 16, 0);
        var random = new Random(3);
        foreach ((int Y, int Cb, int Cr) sample in new[] { (0, 128, 128), (255, 128, 128), (128, 128, 128), (76, 85, 255), (150, 44, 21) }
            .Concat(Enumerable.Range(0, 20).Select(_ => (random.Next(256), random.Next(256), random.Next(256)))))
        {
            y.Data.AsSpan().Fill((byte)sample.Y);
            cb.Data.AsSpan().Fill((byte)sample.Cb);
            cr.Data.AsSpan().Fill((byte)sample.Cr);
            byte[] bgra = new byte[32 * 32 * 4];
            Bink2Color.Convert(y, cr, cb, null, 32, 32, bgra, 32 * 4, 0, 32);
            double r = sample.Y + (1.402 * (sample.Cr - 128.5));
            double g = sample.Y - (0.344136 * (sample.Cb - 128.5)) - (0.714136 * (sample.Cr - 128.5));
            double b = sample.Y + (1.772 * (sample.Cb - 128.5));
            static double Clip(double v) => Math.Clamp(v, 0, 255);
            Assert.InRange(bgra[0], Clip(b) - 0.52, Clip(b) + 0.52);
            Assert.InRange(bgra[1], Clip(g) - 0.52, Clip(g) + 0.52);
            Assert.InRange(bgra[2], Clip(r) - 0.52, Clip(r) + 0.52);
            Assert.Equal(255, bgra[3]);
        }
    }

    [Fact]
    public void ChromaIsUpsampledThreeQuartersToOneQuarter()
    {
        var y = new Bink2Plane(32, 32, 100);
        var cr = new Bink2Plane(16, 16, 128);
        var cb = new Bink2Plane(16, 16, 128);
        var alpha = new Bink2Plane(32, 32, 77);
        for (int row = 0; row < 16; row++)
        {
            for (int x = 8; x < 16; x++)
            {
                cb.Data[cb.Index(x, row)] = 208; // a step between chroma columns 7 and 8
            }
        }

        byte[] bgra = new byte[32 * 32 * 4];
        Bink2Color.Convert(y, cr, cb, alpha, 32, 32, bgra, 32 * 4, 0, 32);
        int Blue(int x) => bgra[(5 * 32 * 4) + (4 * x)];
        double Expect(double c) => Math.Round(100 + (1.772 * (c - 128.5)));
        Assert.Equal(Expect(128), Blue(13));
        Assert.Equal(Expect(128 + (80 / 4.0)), Blue(15)); // nearest 128, next 208: 3/4 and 1/4
        Assert.Equal(Expect(208 - (80 / 4.0)), Blue(16));
        Assert.Equal(Expect(208), Blue(18));
        Assert.Equal(77, bgra[3]);
    }

    // ------------------------------------------------------------------ whole frames

    [Fact]
    public void KeyframeOfFlatMacroblocksIsGrey()
    {
        // 64×64, revision n, video flags 0: two slices of one row of two macroblocks each.
        var slices = new byte[2][];
        for (int s = 0; s < 2; s++)
        {
            var w = new BitWriter();
            FlatIntra(w);
            FlatIntra(w);
            slices[s] = w.ToArray();
        }

        Bink2Video video = Open(File('n', 64, 64, 0, [], (true, Packet(0, slices))));
        var decoder = new Bink2Decoder(video);
        Assert.Equal(2, decoder.SliceCount);
        byte[] bgra = Decode(decoder);
        Assert.Equal(0, decoder.DecodedFrame);
        Assert.All(decoder.LastSliceSlack.ToArray(), s => Assert.InRange(s, 0, 3));

        // DC 1024 is luma 128 and chroma 128; chroma is centred on 128.5.
        for (int i = 0; i < bgra.Length; i += 4)
        {
            Assert.Equal([127, 129, 127, 255], bgra[i..(i + 4)]);
        }
    }

    [Fact]
    public void MotionVectorsMoveTheReference()
    {
        // 64×32, revision g (one slice). Frame 0: left macroblock luma 128, right 144.
        var key = new BitWriter();
        FlatIntra(key);
        BrighterIntra(key);

        // Frame 1: the left macroblock moves 32 pixels right (vector 64 in half pels, coded
        // with the escape: zeros 3, so 7 bits plus 127), the right one is skipped.
        var p = new BitWriter();
        p.Put("1");                       // MOTION (first in the list)
        p.Put("1");                       // one vector
        p.Put("0000").Put("0001").Put(1, 7); // x: escape, 128 → +64
        p.Put("1");                       // y: 0
        p.Put("000");                     // SKIP (third in the list)

        Bink2Video video = Open(File('g', 64, 32, 0, [], (true, Packet(0xC000, key.ToArray())), (false, Packet(0xC000, p.ToArray()))));
        var decoder = new Bink2Decoder(video);
        byte[] first = Decode(decoder);
        int Luma(byte[] bgra, int x) => bgra[(10 * 64 * 4) + (4 * x) + 1]; // green tracks luma here
        Assert.Equal(129, Luma(first, 10));
        Assert.Equal(145, Luma(first, 50));

        byte[] second = Decode(decoder);
        Assert.Equal(1, decoder.DecodedFrame);
        Assert.Equal(145, Luma(second, 10));
        Assert.Equal(145, Luma(second, 50));

        // Seeking back to frame 1 decodes from the keyframe again and gives the same picture.
        decoder.Seek(1);
        Assert.Equal(second, Decode(decoder));
        Assert.Throws<InvalidOperationException>(decoder.DecodeNext);
    }

    [Fact]
    public void FramesWithoutAlphaFillItFromTheFlags()
    {
        // Frame 0 codes alpha (flat, DC 1024 = 128); frame 1 is a keyframe that leaves alpha out
        // and fills it with the top byte of its frame flags.
        var withAlpha = new BitWriter();
        FlatIntra(withAlpha, alpha: true);
        var withoutAlpha = new BitWriter();
        FlatIntra(withoutAlpha);
        Bink2Video video = Open(File('n', 32, 32, Bink2Video.AlphaFlag | 3, [],
            (true, Packet(0xC000, withAlpha.ToArray(), [], [], [], [], [], [], [])),
            (true, Packet(0x4000_0000 | Bink2Decoder.NoAlphaFlag | 0xC000, withoutAlpha.ToArray(), [], [], [], [], [], [], []))));
        Assert.True(video.HasAlpha);
        var decoder = new Bink2Decoder(video);
        Assert.Equal(128, Decode(decoder)[3]);
        byte[] second = Decode(decoder);
        Assert.Equal(0x40, second[3]);
        Assert.All(decoder.LastSliceSlack.ToArray(), s => Assert.InRange(s, 0, 3));
    }

    [Fact]
    public void BrokenFramesThrowAndDecodingGoesOn()
    {
        var w = new BitWriter();
        w.Put("0000111111"); // dq −36: q out of range
        Bink2Video video = Open(File('g', 32, 32, 0, [], (true, Packet(0, w.ToArray())), (false, Packet(0xC000, new BitWriter().Put("000").ToArray()))));
        var decoder = new Bink2Decoder(video);
        Assert.Throws<InvalidDataException>(decoder.DecodeNext);
        Assert.Equal(0, decoder.DecodedFrame);
        decoder.DecodeNext();
        Assert.Equal(1, decoder.DecodedFrame);
        Assert.Throws<NotSupportedException>(() => new Bink2Decoder(Open(File('f', 32, 32, 0, [], (true, [0, 0, 0, 0])))));
    }

    [Fact]
    public void ParallelRunnerRunsEveryItemOnceAndRethrows()
    {
        var runner = new Bink2Parallel(8);
        for (int run = 0; run < 50; run++)
        {
            int[] hits = new int[1 + (run % 40)];
            runner.Run(hits.Length, i => Interlocked.Increment(ref hits[i]));
            Assert.All(hits, h => Assert.Equal(1, h));
        }

        Assert.Throws<InvalidDataException>(() => runner.Run(10, i =>
        {
            if (i == 7)
            {
                throw new InvalidDataException();
            }
        }));
        int count = 0;
        runner.Run(5, _ => Interlocked.Increment(ref count));
        Assert.Equal(5, count);
    }

    // ------------------------------------------------------------------ audio

    [Fact]
    public void AudioTransformMatchesTheDirectSum()
    {
        var random = new Random(5);
        foreach (int n in new[] { 16, 512, 2048 })
        {
            double[] x = [.. Enumerable.Range(0, n).Select(_ => (random.NextDouble() * 2) - 1)];
            double[] y = new double[n];
            new Bink2Dct(n).Transform(x, y);
            for (int i = 0; i < n; i += Math.Max(1, n / 64))
            {
                double sum = x[0];
                for (int k = 1; k < n; k++)
                {
                    sum += x[k] * Math.Cos(Math.PI * k * (i + 0.5) / n);
                }

                Assert.Equal(sum, y[i], 1e-9);
            }
        }
    }

    [Fact]
    public void AudioBandsAt48Khz()
    {
        Assert.Equal(
            [2, 8, 16, 24, 34, 42, 52, 64, 78, 92, 108, 126, 146, 170, 196, 230, 268, 314, 374, 452, 546, 656, 810, 1024, 1322, 2048],
            Bink2AudioDecoder.BandStarts(48000, 2048));
    }

    /// <summary>One block of one channel whose only coefficient is X[0] = <paramref name="dc"/> (version 2, 48 kHz: N = 2048, 25 bands).</summary>
    private static void SilentBlockChannel(BitWriter w, uint dc)
    {
        w.Put(23, 5).Put(dc, 23).Put("0"); // X[0] = dc × 2^0
        w.Put(0, 5).Put(0, 23).Put("0");   // X[1] = 0
        for (int b = 0; b < 25; b++)
        {
            w.Put(0, 7);
        }

        for (int i = 2; i < 2048; i += 512)
        {
            w.Put("1").Put(15, 4).Put(0, 4); // a run of 8 × 64 zeros
        }
    }

    [Fact]
    public void AudioBlocksOfDcGiveFlatSamplesAndCrossfade()
    {
        var w = new BitWriter();
        foreach (uint dc in new uint[] { 1000, 2000 })
        {
            w.Put("00");
            SilentBlockChannel(w, dc);
            w.Align(32);
        }

        byte[] blocks = w.ToArray();
        byte[] payload = [.. BitConverter.GetBytes(2u * 1920 * 2), .. blocks];
        byte[] frame = [.. BitConverter.GetBytes((uint)payload.Length), .. payload, .. Packet(0, [0x80])];
        Bink2Video video = Open(File('n', 32, 32, 0, [(48000, 0x1000, 0)], (true, frame)));
        float[] samples = Bink2Audio.DecodeTrack(video, 0, out int channels, out int rate);
        Assert.Equal((1, 48000), (channels, rate));
        Assert.Equal(2 * 1920, samples.Length);

        // Gain 2 / √2048: 1000 → 44.19 → 44, and 2000 → 88.
        Assert.All(samples[..1920], s => Assert.Equal(44 / 32768f, s));
        Assert.Equal(44 / 32768f, samples[1920]); // the crossfade starts from the previous block
        Assert.Equal(MathF.Floor(((44 * 127) + (88 * 1)) / 128f) / 32768f, samples[1921]);
        Assert.All(samples[(1920 + 128)..], s => Assert.Equal(88 / 32768f, s));

        Bink2AudioResult result = Bink2Audio.Decode(video, 0);
        Assert.Equal((2, 1, 0), (result.Version, result.Packets, result.PacketsOffSize));
    }
}
