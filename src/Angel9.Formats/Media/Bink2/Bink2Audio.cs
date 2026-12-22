// Written for Angel9 from bink2-decoder's description of Bink Audio (docs/AUDIO.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md); the run and critical frequency tables are carried over as data.

using System.Buffers.Binary;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// Bink Audio, DCT codec, as carried in Bink 2 files: mono or stereo, version 1 (before
/// revision n) and 2 (revision n). Each frame holds one packet per track; a packet is a u32
/// decoded size, then blocks of N coefficients per channel that turn into N − N/16 samples.
/// </summary>
public static class Bink2Audio
{
    /// <summary>
    /// Decodes a whole track up front (cheap: a fraction of a second for minutes of audio).
    /// Sample 0 plays at video time 0.
    /// </summary>
    /// <returns>Interleaved samples in [−1, 1] (16-bit values / 32768).</returns>
    /// <exception cref="NotSupportedException">The track uses the RDFT codec.</exception>
    /// <exception cref="InvalidDataException">A packet does not decode.</exception>
    public static float[] DecodeTrack(Bink2Video video, int track, out int channels, out int sampleRate)
    {
        short[] pcm = DecodeTrackPcm(video, track, out channels, out sampleRate);
        var samples = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            samples[i] = pcm[i] / 32768f;
        }

        return samples;
    }

    /// <summary>As <see cref="DecodeTrack"/>, as 16-bit samples.</summary>
    public static short[] DecodeTrackPcm(Bink2Video video, int track, out int channels, out int sampleRate)
    {
        Bink2AudioResult result = Decode(video, track);
        channels = result.Channels;
        sampleRate = result.SampleRate;
        return result.Samples;
    }

    /// <summary>Decodes a track as 16-bit samples and says how well the packets agreed with their stated sizes.</summary>
    /// <exception cref="NotSupportedException">The track uses the RDFT codec.</exception>
    /// <exception cref="InvalidDataException">A packet does not decode.</exception>
    public static Bink2AudioResult Decode(Bink2Video video, int track)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(track, video.AudioTracks.Count);
        Bink2AudioTrack info = video.AudioTracks[track];
        if (!info.IsDct)
        {
            throw new NotSupportedException("Bink Audio with the RDFT codec is not supported.");
        }

        if (info.SampleRate <= 0)
        {
            throw new InvalidDataException("Bink 2: audio track with no sample rate.");
        }

        List<byte[]> packets = ReadPackets(video, track, out long total);

        // Revision n uses version 2. Older revisions should use version 1, which has not been
        // checked against RAD; so if a packet fails to come out at its stated size, the other
        // version is tried, and the one that fits more packets wins.
        bool version2 = video.Revision >= 'n';
        short[]? output = TryDecode(packets, info, version2, total, out int off);
        if (off != 0)
        {
            short[]? other = TryDecode(packets, info, !version2, total, out int otherOff);
            if (other is not null && (output is null || otherOff < off))
            {
                (output, off, version2) = (other, otherOff, !version2);
            }
        }

        return output is null
            ? throw new InvalidDataException("Bink 2: the audio track does not decode.")
            : new Bink2AudioResult(output, info.Channels, info.SampleRate, version2 ? 2 : 1, packets.Count, off);
    }

    /// <summary>The packets of one track, without their u32 size, and the sum of their decoded sizes in samples.</summary>
    private static List<byte[]> ReadPackets(Bink2Video video, int track, out long totalSamples)
    {
        var packets = new List<byte[]>(video.FrameCount);
        totalSamples = 0;
        byte[] buffer = new byte[4096];
        for (int f = 0; f < video.FrameCount; f++)
        {
            int size = video.ReadAudioPayload(f, track, ref buffer);
            if (size < 4)
            {
                continue;
            }

            totalSamples += BinaryPrimitives.ReadUInt32LittleEndian(buffer) / 2;
            packets.Add(buffer.AsSpan(0, size).ToArray());
        }

        return packets;
    }

    /// <summary>
    /// Decodes all packets, each cut to its stated size; null if one does not parse.
    /// <paramref name="off"/> counts packets that give fewer samples than they state, or more
    /// when they are not the last one.
    /// </summary>
    private static short[]? TryDecode(List<byte[]> packets, Bink2AudioTrack info, bool version2, long total, out int off)
    {
        var decoder = new Bink2AudioDecoder(info.SampleRate, info.Channels, version2);
        int block = decoder.BlockSamples * info.Channels;
        var output = new short[total + block];
        int written = 0;
        off = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            byte[] packet = packets[i];
            int expected = (int)(BinaryPrimitives.ReadUInt32LittleEndian(packet) / 2);
            if (output.Length - written < expected + block)
            {
                Array.Resize(ref output, Math.Max(output.Length * 2, written + expected + (4 * block)));
            }

            int produced;
            try
            {
                produced = decoder.Decode(packet.AsSpan(4), output.AsSpan(written));
            }
            catch (InvalidDataException)
            {
                off = packets.Count;
                return null;
            }

            // The last packet's stated size cuts its last block short to the track's true
            // length; in the game's files that is the only packet whose size differs.
            if (produced < expected || (produced > expected && i < packets.Count - 1))
            {
                off++;
            }

            written += Math.Min(produced, expected);
        }

        Array.Resize(ref output, written);
        return output;
    }
}

/// <summary>A decoded audio track.</summary>
/// <param name="Samples">Interleaved 16-bit samples.</param>
/// <param name="Version">The Bink Audio version used: 2 for revision n, else 1 unless only 2 fits.</param>
/// <param name="Packets">Non-empty packets in the track.</param>
/// <param name="PacketsOffSize">Packets whose output differs from the size they state (0 when all is well).</param>
public sealed record Bink2AudioResult(short[] Samples, int Channels, int SampleRate, int Version, int Packets, int PacketsOffSize);

/// <summary>Decodes the packets of one Bink Audio track (DCT codec) one after the other.</summary>
internal sealed class Bink2AudioDecoder
{
    /// <summary>Band edges in Hz.</summary>
    private static ReadOnlySpan<int> CriticalFrequencies =>
    [
        100, 200, 300, 400, 510, 630, 770, 920, 1080, 1270, 1480, 1720, 2000,
        2320, 2700, 3150, 3700, 4400, 5300, 6400, 7700, 9500, 12000, 15500, 24500,
    ];

    /// <summary>Run lengths, in units of 8 coefficients.</summary>
    private static ReadOnlySpan<byte> Runs => [2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 15, 16, 32, 64];

    private readonly int _channels;
    private readonly bool _version2;
    private readonly int _n;
    private readonly int _overlap;
    private readonly int[] _bands;
    private readonly double[] _quant = new double[96];
    private readonly double _gain;
    private readonly Bink2Dct _dct;
    private readonly int[][] _previous;
    private readonly int[][] _samples;
    private readonly double[] _coefficients;
    private readonly double[] _time;
    private readonly uint[] _magnitudes;
    private readonly double[] _bandQuant;
    private bool _first = true;

    public Bink2AudioDecoder(int sampleRate, int channels, bool version2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, 2);
        _channels = channels;
        _version2 = version2;
        _n = sampleRate < 22050 ? 512 : sampleRate < 44100 ? 1024 : 2048;
        _overlap = _n / 16;
        _bands = BandStarts(sampleRate, _n);
        for (int i = 0; i < _quant.Length; i++)
        {
            _quant[i] = Math.Exp(i * 0.15289164787221953823);
        }

        _gain = 2.0 / Math.Sqrt(_n);
        _dct = new Bink2Dct(_n);
        _previous = [new int[_overlap], new int[_overlap]];
        _samples = [new int[_n], new int[_n]];
        _coefficients = new double[_n];
        _time = new double[_n];
        _magnitudes = new uint[_n];
        _bandQuant = new double[_bands.Length - 1];
    }

    /// <summary>Samples per channel that one block gives.</summary>
    public int BlockSamples => _n - _overlap;

    /// <summary>Band starts for a sample rate and transform size: band[0] = 2, …, band[NB] = N.</summary>
    internal static int[] BandStarts(int sampleRate, int n)
    {
        ReadOnlySpan<int> frequencies = CriticalFrequencies;
        long half = (sampleRate + 1) / 2;
        int count = 25;
        for (int i = 1; i <= 24; i++)
        {
            if (half <= frequencies[i - 1])
            {
                count = i;
                break;
            }
        }

        var bands = new int[count + 1];
        bands[0] = 2;
        for (int i = 1; i < count; i++)
        {
            bands[i] = (int)((frequencies[i - 1] * (long)n / half) & ~1L);
        }

        bands[count] = n;
        return bands;
    }

    /// <summary>Forgets the overlap with the previous block.</summary>
    public void Reset()
    {
        _first = true;
        foreach (int[] p in _previous)
        {
            Array.Clear(p);
        }
    }

    /// <summary>Decodes the blocks of one packet (after its u32 decoded size) and returns how many samples it wrote, all channels.</summary>
    public int Decode(ReadOnlySpan<byte> blocks, Span<short> output)
    {
        var br = new Bink2BitReader(blocks);
        int written = 0;
        int samples = _n - _overlap;
        while (br.Remaining > 0)
        {
            br.Skip(2);
            for (int ch = 0; ch < _channels; ch++)
            {
                ReadChannel(ref br);
                if (br.Overrun)
                {
                    throw new InvalidDataException("Bink 2: an audio block runs past its packet.");
                }

                _dct.Transform(_coefficients, _time);
                int[] s = _samples[ch];
                for (int i = 0; i < _n; i++)
                {
                    s[i] = (int)Math.Clamp(Math.Round(_gain * _time[i], MidpointRounding.ToEven), -32768, 32767);
                }
            }

            // Blocks end on a 32-bit boundary; a boundary past the packet's end just ends it.
            long rest = br.Position % 32;
            if (rest != 0)
            {
                br.Skip(Math.Min(32 - rest, br.Remaining));
            }

            int weights = _overlap * _channels;
            for (int ch = 0; ch < _channels; ch++)
            {
                int[] s = _samples[ch];
                int[] p = _previous[ch];
                if (!_first)
                {
                    for (int j = 0; j < _overlap; j++)
                    {
                        long w = ch + (j * _channels);
                        s[j] = (int)Math.Floor(((p[j] * (weights - w)) + (s[j] * w)) / (double)weights);
                    }
                }

                Array.Copy(s, samples, p, 0, _overlap);
            }

            _first = false;
            if (output.Length - written < samples * _channels)
            {
                throw new InvalidDataException("Bink 2: an audio packet holds more than it says.");
            }

            for (int i = 0; i < samples; i++)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    output[written++] = (short)_samples[ch][i];
                }
            }
        }

        return written;
    }

    private void ReadChannel(ref Bink2BitReader br)
    {
        double[] x = _coefficients;
        x[0] = ReadFloat29(ref br);
        x[1] = ReadFloat29(ref br);
        int bandCount = _bands.Length - 1;
        int quantBits = _version2 ? 7 : 8;
        for (int b = 0; b < bandCount; b++)
        {
            _bandQuant[b] = _quant[Math.Min((int)br.Bits(quantBits), _quant.Length - 1)];
        }

        int k = 0;
        double q = _bandQuant[0];
        int i = 2;
        while (i < _n)
        {
            int length = br.Bit() ? 8 * Runs[(int)br.Bits(4)] : 8;
            int end = Math.Min(i + length, _n);
            int width = (int)br.Bits(4);
            if (width == 0)
            {
                Array.Clear(x, i, end - i);
                i = end;
                while (_bands[k] < i)
                {
                    q = _bandQuant[k];
                    k++;
                }

                continue;
            }

            if (_version2)
            {
                for (int p = i; p < end; p++)
                {
                    _magnitudes[p] = br.Bits(width);
                }
            }

            for (int p = i; p < end; p++)
            {
                if (_bands[k] == p)
                {
                    q = _bandQuant[k];
                    k++;
                }

                uint magnitude = _version2 ? _magnitudes[p] : br.Bits(width);
                x[p] = magnitude == 0 ? 0 : br.Bit() ? -(magnitude * q) : magnitude * q;
            }

            i = end;
        }
    }

    /// <summary>5 bits exponent, 23 bits mantissa, sign: mantissa × 2^(exponent − 23).</summary>
    private static double ReadFloat29(ref Bink2BitReader br)
    {
        int exponent = (int)br.Bits(5);
        uint mantissa = br.Bits(23);
        double value = Math.ScaleB(mantissa, exponent - 23);
        return br.Bit() ? -value : value;
    }
}

/// <summary>
/// y[n] = X[0] + Σ X[k] cos(π k (n + ½) / N) for k = 1 … N − 1 (a DCT-III without the ½ on the
/// first term), through one complex FFT of size N.
/// </summary>
internal sealed class Bink2Dct
{
    private readonly int _n;
    private readonly double[] _preRe;
    private readonly double[] _preIm;
    private readonly double[] _twiddleRe;
    private readonly double[] _twiddleIm;
    private readonly int[] _reverse;
    private readonly double[] _re;
    private readonly double[] _im;

    public Bink2Dct(int n)
    {
        if (n < 2 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("The size must be a power of two.", nameof(n));
        }

        _n = n;
        _preRe = new double[n];
        _preIm = new double[n];
        for (int k = 0; k < n; k++)
        {
            double a = Math.PI * k / (2.0 * n);
            _preRe[k] = 0.5 * Math.Cos(a);
            _preIm[k] = 0.5 * Math.Sin(a);
        }

        _twiddleRe = new double[n / 2];
        _twiddleIm = new double[n / 2];
        for (int k = 0; k < n / 2; k++)
        {
            double a = 2.0 * Math.PI * k / n;
            _twiddleRe[k] = Math.Cos(a);
            _twiddleIm[k] = Math.Sin(a);
        }

        int bits = System.Numerics.BitOperations.Log2((uint)n);
        _reverse = new int[n];
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
            {
                r |= ((i >> b) & 1) << (bits - 1 - b);
            }

            _reverse[i] = r;
        }

        _re = new double[n];
        _im = new double[n];
    }

    /// <summary>
    /// With X[N] = 0: V[k] = e^(iπk/2N) (X'[k] − i X[N − k]) where X'[0] = 2 X[0]; v = ½ Σ V[k] e^(2πikn/N);
    /// then y[2n] = Re v[n] and y[2n + 1] = Re v[N − 1 − n].
    /// </summary>
    public void Transform(ReadOnlySpan<double> x, Span<double> y)
    {
        int n = _n;
        double[] re = _re, im = _im;
        for (int k = 0; k < n; k++)
        {
            double a = k == 0 ? 2 * x[0] : x[k];
            double b = k == 0 ? 0 : -x[n - k];
            int to = _reverse[k];
            re[to] = (a * _preRe[k]) - (b * _preIm[k]);
            im[to] = (a * _preIm[k]) + (b * _preRe[k]);
        }

        for (int length = 2; length <= n; length <<= 1)
        {
            int half = length >> 1;
            int step = n / length;
            for (int start = 0; start < n; start += length)
            {
                for (int k = 0; k < half; k++)
                {
                    int i = start + k, j = i + half;
                    double wr = _twiddleRe[k * step], wi = _twiddleIm[k * step];
                    double tr = (re[j] * wr) - (im[j] * wi);
                    double ti = (re[j] * wi) + (im[j] * wr);
                    re[j] = re[i] - tr;
                    im[j] = im[i] - ti;
                    re[i] += tr;
                    im[i] += ti;
                }
            }
        }

        for (int i = 0; i < n / 2; i++)
        {
            y[2 * i] = re[i];
            y[(2 * i) + 1] = re[n - 1 - i];
        }
    }
}
