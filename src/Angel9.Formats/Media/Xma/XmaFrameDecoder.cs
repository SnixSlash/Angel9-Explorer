namespace Angel9.Formats.Media.Xma;

/// <summary>What decoding one XMA frame found, besides its samples.</summary>
internal readonly record struct XmaFrameInfo(
    int Length,
    int Consumed,
    bool MoreFrames,
    int Subframes,
    int StartSkip,
    int EndSkip,
    int CoefficientOverflows)
{
    /// <summary>Bits between the end of the last subframe and the end of the frame: 2 in a well-formed frame.</summary>
    public int Spare => Length - Consumed;
}

/// <summary>
/// Decodes the frames of one XMA stream (one or two channels) into 512 samples per channel each.
/// An XMA frame is a WMA Pro frame with fixed settings: 512 samples, up to four subframes of 512,
/// 256 or 128 samples, a 15-bit length in front, a dynamic range byte, and 16-bit scaling.
/// Each subframe holds scale factors and quantised MDCT coefficients; the inverse MDCT's output
/// overlaps the neighbouring subframes through sine windows as wide as the smaller of the two.
/// The frame's output runs from 256 samples before its own start to 256 after it, so the first
/// frame after <see cref="Reset"/> is incomplete in its first half. Not thread-safe.
/// </summary>
internal sealed class XmaFrameDecoder
{
    public const int FrameSamples = 512;
    public const int LengthBits = 15;
    private const int MinSubframe = 128;
    private const int MaxSubframes = 32;
    private const int MaxBands = 29;
    private const int SkipBits = 10;
    private const int SizeCount = 3;            // block sizes 512, 256 and 128
    private const int TimelineLength = 2 * FrameSamples; // samples from 256 before the frame to 256 past its end
    private const int Lead = FrameSamples / 2;  // where the frame's own start sits in the timeline

    private static readonly XmaVlc ScaleVlc = new(XmaTables.ScaleCodes, XmaTables.ScaleLengths);
    private static readonly XmaVlc ScaleRunVlc = new(XmaTables.ScaleRunCodes, XmaTables.ScaleRunLengths);
    private static readonly XmaVlc Coef0Vlc = new(XmaTables.Coef0Codes, XmaTables.Coef0Lengths);
    private static readonly XmaVlc Coef1Vlc = new(XmaTables.Coef1Codes, XmaTables.Coef1Lengths);
    private static readonly XmaVlc Vec4Vlc = new(XmaTables.Vec4Codes, XmaTables.Vec4Lengths);
    private static readonly XmaVlc Vec2Vlc = new(XmaTables.Vec2Codes, XmaTables.Vec2Lengths);
    private static readonly XmaVlc Vec1Vlc = new(XmaTables.Vec1Codes, XmaTables.Vec1Lengths);

    private readonly Channel[] _channels;
    private readonly int[][] _bandEdges = new int[SizeCount][];   // per block size: band starts, then the block's end
    private readonly int[,,] _bandMap = new int[SizeCount, SizeCount, MaxBands]; // band of one size → band of another holding its centre
    private readonly XmaImdct[] _imdct = [new(512), new(256), new(128)];
    private readonly float[] _block = new float[2 * FrameSamples];
    private readonly int[] _members = new int[2];
    private readonly bool[] _bandTransform = new bool[MaxBands];
    private int _overflows;

    /// <param name="channels">1 or 2.</param>
    /// <param name="bandRate">The rate the scale factor bands are laid out for (see <see cref="BandRate"/>).</param>
    public XmaFrameDecoder(int channels, int bandRate)
    {
        if (channels is < 1 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "An XMA stream has one or two channels.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(bandRate, 8000);
        _channels = [.. Enumerable.Range(0, channels).Select(_ => new Channel())];
        LayOutBands(bandRate);
    }

    public int Channels => _channels.Length;

    /// <summary>
    /// The rate XMA lays scale factor bands out for: the standard rate at or above the stream's
    /// (24, 32, 44.1 or 48 kHz). The game's six streams at 32,007–32,040 Hz only parse with
    /// 44.1 kHz bands.
    /// </summary>
    public static int BandRate(int sampleRate) => sampleRate switch
    {
        > 44100 => 48000,
        > 32000 => 44100,
        > 24000 => 32000,
        _ => 24000,
    };

    /// <summary>Scale factor band starts for a block of <c>512 &gt;&gt; sizeIndex</c> samples, then the block's end.</summary>
    public ReadOnlySpan<int> BandEdges(int sizeIndex) => _bandEdges[sizeIndex];

    /// <summary>Forgets the overlap with earlier frames, as before decoding from a new place.</summary>
    public void Reset()
    {
        foreach (Channel c in _channels)
        {
            Array.Clear(c.Timeline);
            Array.Clear(c.Tail);
            c.TailLength = FrameSamples;
        }
    }

    /// <summary>
    /// Decodes one frame. <paramref name="output"/> gets 512 interleaved samples per channel:
    /// the stretch from 256 samples before this frame's start to 256 samples after it.
    /// </summary>
    /// <param name="frame">The frame's bits from bit 0, its 15-bit length first; zero padding after it.</param>
    /// <exception cref="InvalidDataException">The frame does not follow the format.</exception>
    public XmaFrameInfo Decode(ReadOnlySpan<byte> frame, Span<float> output)
    {
        var reader = new XmaBitReader(frame);
        int length = (int)reader.Read(LengthBits);
        reader = new XmaBitReader(frame, length, LengthBits);
        _overflows = 0;

        int subframes = ReadTiling(ref reader);
        if (_channels.Length > 1 && reader.Bit() && reader.Bit())
        {
            // A post-processing matrix, which decoders ignore.
            reader.Skip(4 * _channels.Length * _channels.Length);
        }

        reader.Skip(8); // dynamic range gain, unused
        int startSkip = -1, endSkip = -1;
        if (reader.Bit())
        {
            if (reader.Bit())
            {
                startSkip = (int)reader.Read(SkipBits);
            }

            if (reader.Bit())
            {
                endSkip = (int)reader.Read(SkipBits);
            }
        }

        foreach (Channel c in _channels)
        {
            c.Done = 0;
            c.Cursor = 0;
            c.Reuse = false;
        }

        while (!AllDone())
        {
            DecodeSubframe(ref reader);
            if (reader.Overrun)
            {
                throw new InvalidDataException("The frame's subframes run past its length.");
            }
        }

        int consumed = (int)reader.Position;
        bool more = false;
        if (consumed < length)
        {
            reader.Skip(length - 1 - consumed);
            more = reader.Bit();
        }

        int channels = _channels.Length;
        for (int ch = 0; ch < channels; ch++)
        {
            float[] timeline = _channels[ch].Timeline;
            for (int i = 0; i < FrameSamples; i++)
            {
                output[(i * channels) + ch] = timeline[i];
            }

            Array.Copy(timeline, FrameSamples, timeline, 0, FrameSamples);
            Array.Clear(timeline, FrameSamples, FrameSamples);
        }

        return new XmaFrameInfo(length, consumed, more, subframes, startSkip, endSkip, _overflows);
    }

    /// <summary>
    /// The 512 samples after the last frame (interleaved): the last block's tail fading out, as if
    /// a silent frame followed. The decoder then needs a <see cref="Reset"/> before more frames.
    /// </summary>
    public void Flush(Span<float> output)
    {
        int channels = _channels.Length;
        for (int ch = 0; ch < channels; ch++)
        {
            Channel c = _channels[ch];
            Array.Clear(_block);
            Mix(c, 0, FrameSamples, _block);
            for (int i = 0; i < FrameSamples; i++)
            {
                output[(i * channels) + ch] = c.Timeline[i];
            }
        }

        Reset();
    }

    private bool AllDone()
    {
        foreach (Channel c in _channels)
        {
            if (c.Done < FrameSamples)
            {
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ layout

    /// <summary>Band edges per block size from the critical frequencies, and the band-to-band map used when reusing scale factors.</summary>
    private void LayOutBands(int rate)
    {
        ReadOnlySpan<ushort> critical = XmaTables.CriticalFrequencies;
        for (int size = 0; size < SizeCount; size++)
        {
            int length = FrameSamples >> size;
            var edges = new List<int> { 0 };
            for (int x = 0; x < MaxBands - 1 && edges[^1] < length; x++)
            {
                int edge = (((length * 2 * critical[x]) / rate) + 2) & ~3;
                if (edge > edges[^1])
                {
                    edges.Add(edge);
                }

                if (edge >= length)
                {
                    break;
                }
            }

            edges[^1] = length;
            _bandEdges[size] = [.. edges];
        }

        for (int size = 0; size < SizeCount; size++)
        {
            int[] edges = _bandEdges[size];
            for (int b = 0; b < edges.Length - 1; b++)
            {
                // The band's centre on the 512-sample scale, then the band of each other size that reaches it.
                int centre = ((edges[b] + edges[b + 1] - 1) << size) >> 1;
                for (int other = 0; other < SizeCount; other++)
                {
                    int[] o = _bandEdges[other];
                    int v = 0;
                    while ((o[v + 1] << other) < centre)
                    {
                        v++;
                    }

                    _bandMap[size, other, b] = v;
                }
            }
        }
    }

    /// <summary>Reads how each channel's 512 samples split into subframes. Returns the subframes over all channels.</summary>
    private int ReadTiling(ref XmaBitReader reader)
    {
        int channels = _channels.Length;
        Span<int> filled = stackalloc int[channels];
        Span<bool> takes = stackalloc bool[channels];
        foreach (Channel c in _channels)
        {
            c.Count = 0;
        }

        bool shared = reader.Bit(); // every channel splits the same way
        int waiting = channels;     // channels at the lowest fill
        int lowest = 0;
        int total = 0;
        do
        {
            for (int ch = 0; ch < channels; ch++)
            {
                takes[ch] = filled[ch] == lowest
                    && (shared || waiting == 1 || lowest == FrameSamples - MinSubframe || reader.Bit());
            }

            int length = lowest == FrameSamples - MinSubframe ? MinSubframe
                : reader.Bit() ? FrameSamples >> (1 + (int)reader.Read(1))
                : FrameSamples;
            lowest += length;
            for (int ch = 0; ch < channels; ch++)
            {
                Channel c = _channels[ch];
                if (takes[ch])
                {
                    if (c.Count == MaxSubframes || filled[ch] + length > FrameSamples)
                    {
                        throw new InvalidDataException("The frame's subframes do not fit in it.");
                    }

                    c.Starts[c.Count] = filled[ch];
                    c.Lengths[c.Count++] = length;
                    filled[ch] += length;
                    total++;
                }
                else if (filled[ch] <= lowest)
                {
                    if (filled[ch] < lowest)
                    {
                        waiting = 0;
                        lowest = filled[ch];
                    }

                    waiting++;
                }
            }

            if (reader.Overrun)
            {
                throw new InvalidDataException("The frame's subframe layout runs past its length.");
            }
        }
        while (lowest < FrameSamples);

        return total;
    }

    // ------------------------------------------------------------------ subframes

    private void DecodeSubframe(ref XmaBitReader reader)
    {
        // The next subframe is the earliest one not yet decoded; every channel with one of the
        // same start and length shares it.
        int start = FrameSamples, length = 0;
        foreach (Channel c in _channels)
        {
            if (c.Done < start)
            {
                start = c.Done;
                length = c.Lengths[c.Cursor];
            }
        }

        int members = 0;
        for (int ch = 0; ch < _channels.Length; ch++)
        {
            Channel c = _channels[ch];
            if (c.Done == start && c.Cursor < c.Count && c.Lengths[c.Cursor] == length)
            {
                c.Done += length;
                _members[members++] = ch;
            }
        }

        int size = int.Log2(FrameSamples / length);
        int[] edges = _bandEdges[size];
        int bands = edges.Length - 1;

        if (reader.Bit())
        {
            // Fill bits.
            int fill = (int)reader.Read(2);
            if (fill == 0)
            {
                int bits = (int)reader.Read(4);
                fill = (int)reader.Read(bits) + 1;
            }

            reader.Skip(fill);
        }

        if (reader.Bit())
        {
            throw new InvalidDataException("A subframe sets a reserved bit.");
        }

        bool transform = false, allBands = false;
        if (_channels.Length > 1)
        {
            (transform, allBands) = ReadChannelTransform(ref reader, members, bands);
        }

        bool any = false;
        for (int i = 0; i < members; i++)
        {
            Channel c = _channels[_members[i]];
            c.Transmit = reader.Bit();
            any |= c.Transmit;
        }

        bool vectorCounts = false;
        if (any)
        {
            vectorCounts = reader.Bit();
            for (int i = 0; i < members; i++)
            {
                Channel c = _channels[_members[i]];
                c.VectorEnd = length;
                if (vectorCounts)
                {
                    c.VectorEnd = (int)reader.Read(int.Log2((length + 3) / 4) + 1) << 2;
                    if (c.VectorEnd > length)
                    {
                        throw new InvalidDataException("A subframe has more vector-coded coefficients than samples.");
                    }
                }
            }

            int quant = 90 + ReadQuantStep(ref reader);
            if (members == 1)
            {
                _channels[_members[0]].QuantStep = quant;
            }
            else
            {
                int modifierBits = (int)reader.Read(3);
                for (int i = 0; i < members; i++)
                {
                    Channel c = _channels[_members[i]];
                    c.QuantStep = quant;
                    if (reader.Bit())
                    {
                        c.QuantStep += modifierBits == 0 ? 1 : (int)reader.Read(modifierBits) + 1;
                    }
                }
            }

            ReadScaleFactors(ref reader, members, size, bands);
        }

        for (int i = 0; i < members; i++)
        {
            Channel c = _channels[_members[i]];
            Array.Clear(c.Coefficients, 0, length);
            if (c.Transmit && !reader.Overrun)
            {
                ReadCoefficients(ref reader, c, length, vectorCounts);
            }
        }

        if (any && transform)
        {
            float[] a = _channels[_members[0]].Coefficients, b = _channels[_members[1]].Coefficients;
            for (int band = 0; band < bands; band++)
            {
                int end = Math.Min(edges[band + 1], length);
                for (int k = edges[band]; k < end; k++)
                {
                    if (allBands || _bandTransform[band])
                    {
                        // Sum and difference.
                        float x = a[k], y = b[k];
                        a[k] = x - y;
                        b[k] = x + y;
                    }
                    else
                    {
                        a[k] *= 181f / 128f;
                        b[k] *= 181f / 128f;
                    }
                }
            }
        }

        // 16-bit full scale to ±1, and 2/n for the transform pair. The sign is that of the
        // common decoders (FFmpeg's inverse MDCT is negated), so waveforms compare directly.
        float scale = -2f / length / 32768f;
        for (int i = 0; i < members; i++)
        {
            Channel c = _channels[_members[i]];
            Span<float> block = _block.AsSpan(0, 2 * length);
            if (any)
            {
                // Dequantise: each band's step is the subframe's, lowered by its distance below the loudest band.
                for (int band = 0; band < bands; band++)
                {
                    int exponent = c.QuantStep - ((c.MaxFactor - c.Factors[band]) * c.FactorStep);
                    float gain = (float)Math.Pow(10, exponent / 20.0);
                    int end = Math.Min(edges[band + 1], length);
                    for (int k = edges[band]; k < end; k++)
                    {
                        c.Coefficients[k] *= gain;
                    }
                }

                _imdct[size].Inverse(c.Coefficients.AsSpan(0, length), block, scale);
            }
            else
            {
                block.Clear();
            }

            Mix(c, start, length, block);
            c.Cursor++;
        }
    }

    /// <summary>
    /// Overlap-adds a block's inverse MDCT (2·<paramref name="length"/> samples, centred on the
    /// block) with the tail of the block before it, through a sine window as wide as the smaller
    /// of the two; outside the window each side counts fully or not at all. Keeps this block's
    /// tail for the next one.
    /// </summary>
    private static void Mix(Channel c, int start, int length, ReadOnlySpan<float> block)
    {
        int window = Math.Min(c.TailLength, length);
        int half = window / 2;
        ReadOnlySpan<float> rise = XmaWindows.Rise(window);
        float[] timeline = c.Timeline;
        int boundary = Lead + start;

        // The previous block's tail: full weight before the window, falling through it, nothing after.
        int tailFrom = boundary - (c.TailLength / 2);
        for (int i = 0; i < c.TailLength; i++)
        {
            int at = tailFrom + i;
            int d = at - (boundary - half);
            float w = d < 0 ? 1f : d < window ? rise[window - 1 - d] : 0f;
            timeline[at] += c.Tail[i] * w;
        }

        // This block's head: nothing before the window, rising through it, full weight after.
        int headFrom = boundary - (length / 2);
        for (int i = 0; i < length; i++)
        {
            int at = headFrom + i;
            int d = at - (boundary - half);
            float w = d < 0 ? 0f : d < window ? rise[d] : 1f;
            timeline[at] += block[i] * w;
        }

        block.Slice(length, length).CopyTo(c.Tail);
        c.TailLength = length;
    }

    private static int ReadQuantStep(ref XmaBitReader reader)
    {
        int step = reader.Signed(6);
        if (step is not (-32 or 31))
        {
            return step;
        }

        // At either end of the range, 5-bit increments follow until one is below 31.
        int extra = 0;
        int part;
        while ((part = (int)reader.Read(5)) == 31 && !reader.Overrun)
        {
            extra += 31;
        }

        return step + (step > 0 ? extra + part : -(extra + part));
    }

    /// <summary>Reads how a subframe's two channels are coupled. Returns whether they are (as sum and difference) and whether in every band.</summary>
    private (bool Transform, bool AllBands) ReadChannelTransform(ref XmaBitReader reader, int members, int bands)
    {
        if (reader.Bit())
        {
            throw new InvalidDataException("A subframe uses a channel transform XMA does not define.");
        }

        if (members < 2)
        {
            return (false, false);
        }

        if (reader.Bit())
        {
            if (reader.Bit())
            {
                throw new InvalidDataException("A subframe uses an unknown channel transform.");
            }

            return (false, false);
        }

        if (reader.Bit())
        {
            return (true, true);
        }

        for (int b = 0; b < bands; b++)
        {
            _bandTransform[b] = reader.Bit();
        }

        return (true, false);
    }

    /// <summary>
    /// Reads the members' scale factors. The first subframe of a frame sends them as deltas from
    /// band to band; later ones reuse the last sent, mapped to their band layout, and may send
    /// run-level changes to them.
    /// </summary>
    private void ReadScaleFactors(ref XmaBitReader reader, int members, int size, int bands)
    {
        for (int i = 0; i < members; i++)
        {
            Channel c = _channels[_members[i]];
            int[] current = c.Saved[1 - c.SavedIndex];
            if (c.Reuse)
            {
                int[] last = c.Saved[c.SavedIndex];
                for (int b = 0; b < bands; b++)
                {
                    current[b] = last[_bandMap[size, c.SavedSize, b]];
                }
            }

            if (c.Cursor == 0 || reader.Bit())
            {
                if (!c.Reuse)
                {
                    c.FactorStep = (int)reader.Read(2) + 1;
                    int value = 45 / c.FactorStep;
                    for (int b = 0; b < bands; b++)
                    {
                        int symbol = ScaleVlc.Read(ref reader);
                        if (symbol < 0)
                        {
                            throw new InvalidDataException("A scale factor code is not in the table.");
                        }

                        value += symbol - 60;
                        current[b] = value;
                    }
                }
                else
                {
                    for (int b = 0; b < bands; b++)
                    {
                        int symbol = ScaleRunVlc.Read(ref reader);
                        int level;
                        bool positive;
                        if (symbol == 0)
                        {
                            uint code = reader.Read(14);
                            level = (int)(code >> 6);
                            b += (int)((code & 0x3F) >> 1);
                            positive = (code & 1) != 0;
                        }
                        else if (symbol == 1)
                        {
                            break;
                        }
                        else if (symbol > 1)
                        {
                            b += XmaTables.ScaleRunRuns[symbol];
                            level = XmaTables.ScaleRunLevels[symbol];
                            positive = reader.Bit();
                        }
                        else
                        {
                            throw new InvalidDataException("A scale factor change code is not in the table.");
                        }

                        if (b >= bands)
                        {
                            throw new InvalidDataException("A scale factor change runs past the last band.");
                        }

                        current[b] += positive ? level : -level;
                    }
                }

                c.SavedIndex = 1 - c.SavedIndex;
                c.SavedSize = size;
                c.Reuse = true;
            }

            c.Factors = current;
            int max = current[0];
            for (int b = 1; b < bands; b++)
            {
                max = Math.Max(max, current[b]);
            }

            c.MaxFactor = max;
        }
    }

    /// <summary>
    /// Reads a channel's quantised coefficients: groups of four by vector codes while they pay
    /// (until a run of zeros, unless the count is sent), then the rest as runs of zeros and levels.
    /// </summary>
    private void ReadCoefficients(ref XmaBitReader reader, Channel c, int length, bool vectorCounts)
    {
        bool second = reader.Bit();
        XmaVlc runLevel = second ? Coef1Vlc : Coef0Vlc;
        float[] coefs = c.Coefficients;
        Span<int> values = stackalloc int[4];
        int at = 0, zeros = 0;
        bool runMode = false;
        int zeroLimit = length >> 8;
        while ((vectorCounts || !runMode) && at + 3 < c.VectorEnd)
        {
            int symbol = Vec4Vlc.Read(ref reader);
            if (symbol < 0)
            {
                throw new InvalidDataException("A coefficient vector code is not in the table.");
            }

            if (symbol == XmaTables.Vec4Values.Length - 1)
            {
                for (int pair = 0; pair < 4; pair += 2)
                {
                    int two = Vec2Vlc.Read(ref reader);
                    if (two < 0)
                    {
                        throw new InvalidDataException("A coefficient pair code is not in the table.");
                    }

                    if (two == XmaTables.Vec2Values.Length - 1)
                    {
                        values[pair] = ReadSingle(ref reader);
                        values[pair + 1] = ReadSingle(ref reader);
                    }
                    else
                    {
                        int packed = XmaTables.Vec2Values[two];
                        values[pair] = packed >> 4;
                        values[pair + 1] = packed & 15;
                    }
                }
            }
            else
            {
                int packed = XmaTables.Vec4Values[symbol];
                values[0] = packed >> 12;
                values[1] = (packed >> 8) & 15;
                values[2] = (packed >> 4) & 15;
                values[3] = packed & 15;
            }

            for (int i = 0; i < 4; i++, at++)
            {
                if (values[i] != 0)
                {
                    coefs[at] = reader.Bit() ? values[i] : -values[i];
                    zeros = 0;
                }
                else if (++zeros > zeroLimit)
                {
                    runMode = true;
                }
            }
        }

        if (at < length)
        {
            ReadRunLevel(ref reader, runLevel, second, coefs, at, length);
        }
    }

    private static int ReadSingle(ref XmaBitReader reader)
    {
        int value = Vec1Vlc.Read(ref reader);
        if (value < 0)
        {
            throw new InvalidDataException("A coefficient code is not in the table.");
        }

        return value == XmaTables.Vec1Lengths.Length - 1 ? value + (int)ReadLong(ref reader) : value;
    }

    /// <summary>A long value: 8, 16, 24 or 31 bits, the width given by up to three flag bits before it.</summary>
    private static uint ReadLong(ref XmaBitReader reader)
    {
        int bits = 8;
        if (reader.Bit())
        {
            bits += 8;
            if (reader.Bit())
            {
                bits += 8;
                if (reader.Bit())
                {
                    bits += 7;
                }
            }
        }

        return reader.Read(bits);
    }

    private void ReadRunLevel(ref XmaBitReader reader, XmaVlc vlc, bool second, float[] coefs, int at, int length)
    {
        ReadOnlySpan<ushort> runs = second ? XmaTables.Coef1Runs : XmaTables.Coef0Runs;
        ReadOnlySpan<byte> levels = second ? XmaTables.Coef1Levels : XmaTables.Coef0Levels;
        int mask = length - 1;
        int escapeBits = int.Log2(length - 1) + 1;
        int position = at;
        for (; position < length; position++)
        {
            int symbol = vlc.Read(ref reader);
            if (symbol > 1)
            {
                position += runs[symbol];
                coefs[position & mask] = reader.Bit() ? levels[symbol] : -levels[symbol];
            }
            else if (symbol == 1)
            {
                break; // end of block
            }
            else if (symbol == 0)
            {
                // Escape: a long level, then an optional run in one of two widths.
                float level = ReadLong(ref reader);
                if (reader.Bit())
                {
                    if (reader.Bit())
                    {
                        if (reader.Bit())
                        {
                            throw new InvalidDataException("A coefficient escape is malformed.");
                        }

                        position += (int)reader.Read(escapeBits) + 4;
                    }
                    else
                    {
                        position += (int)reader.Read(2) + 1;
                    }
                }

                coefs[position & mask] = reader.Bit() ? level : -level;
            }
            else
            {
                throw new InvalidDataException("A coefficient run-level code is not in the table.");
            }

            if (reader.Overrun)
            {
                throw new InvalidDataException("A subframe's coefficients run past the frame.");
            }
        }

        if (position > length)
        {
            _overflows++;
        }
    }

    /// <summary>One channel's state: this frame's subframes, scale factors, and the overlap carried between blocks.</summary>
    private sealed class Channel
    {
        public readonly int[] Starts = new int[MaxSubframes];
        public readonly int[] Lengths = new int[MaxSubframes];
        public int Count;          // subframes in this frame
        public int Cursor;         // next subframe to decode
        public int Done;           // samples of this frame decoded

        public readonly int[][] Saved = [new int[MaxBands], new int[MaxBands]];
        public int SavedIndex;     // which of Saved was sent last
        public int SavedSize;      // the block size it was sent for
        public bool Reuse;         // scale factors were sent earlier in this frame
        public int[] Factors = new int[MaxBands];
        public int FactorStep = 1;
        public int MaxFactor;
        public int QuantStep;
        public bool Transmit;
        public int VectorEnd;

        public readonly float[] Coefficients = new float[FrameSamples];
        public readonly float[] Timeline = new float[TimelineLength];
        public readonly float[] Tail = new float[FrameSamples]; // the last block's second half, not yet windowed
        public int TailLength = FrameSamples;
    }
}
