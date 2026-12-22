using Angel9.Core.IO;

namespace Angel9.Formats.Media.Xma;

/// <summary>
/// One XMA2 stream as PCM. Frames are decoded in order as reading reaches them, packets read
/// from the source a run at a time. Decoded sample <c>n + </c><see cref="Xma2Audio.Delay"/> is
/// output sample <c>n</c>. A seek restarts the decoder at the packet whose first frame lies at
/// least one frame before the target (the frame before is needed for the overlap) and drops
/// what comes before it, so the samples after a seek are those of decoding straight through.
/// </summary>
internal sealed class Xma2PcmSource : IPcmSource
{
    private const int FrameSamples = XmaFrameDecoder.FrameSamples;

    private readonly XmaPackets _packets;
    private readonly XmaFrameDecoder _decoder;
    private readonly long[] _firstFrames;   // index of the first frame starting in each packet, or -1
    private readonly byte[] _frame = new byte[((1 << XmaFrameDecoder.LengthBits) / 8) + 16];
    private readonly float[] _decoded;
    private XmaCursor _cursor;
    private bool _ended;         // no more frames; the tail has been flushed
    private int _decodedFrames;  // frames in _decoded (0 or 512)
    private int _decodedAt;
    private long _discard;       // decoded samples still to drop before Position

    public Xma2PcmSource(IByteSource data, int channels, int sampleRate, long samples, uint[]? seekTable)
    {
        _packets = new XmaPackets(data);
        Channels = channels;
        SampleRate = sampleRate;
        _decoder = new XmaFrameDecoder(channels, XmaFrameDecoder.BandRate(sampleRate));
        _decoded = new float[FrameSamples * channels];

        // Where each packet's first frame sits in the stream, from the frame counts in the headers,
        // following the stream's own packets (others interleaved with it stay at -1).
        _firstFrames = new long[_packets.Count];
        Array.Fill(_firstFrames, -1);
        long frames = 0;
        for (int p = 0; p < _packets.Count; p = _packets.Next(p))
        {
            XmaPacketHeader header = _packets.Header(p);
            _firstFrames[p] = header.Frames > 0 && header.FirstFrame < XmaPackets.PayloadBits ? frames : -1;
            frames += header.Frames;
        }

        // A seek table that disagrees with the headers is not used: the headers are what the
        // decoder follows. One that agrees changes nothing, so it is only checked.
        if (seekTable is not null && seekTable.Length >= _packets.Count)
        {
            for (int p = 0; p < _packets.Count; p++)
            {
                if (_firstFrames[p] >= 0 && seekTable[p] != _firstFrames[p] * FrameSamples)
                {
                    SeekTableDisagrees = true;
                    break;
                }
            }
        }

        // Decoded frames, plus the tail flushed after the last, less the delay.
        long decodable = Math.Max(0, ((frames + 1) * FrameSamples) - Xma2Audio.Delay);
        Length = samples > 0 ? samples : decodable;
        Seek(0);
    }

    public int Channels { get; }

    public int SampleRate { get; }

    public long Length { get; }

    public long Position { get; private set; }

    /// <summary>The seek table given does not match the packet headers (it is then ignored).</summary>
    public bool SeekTableDisagrees { get; }

    /// <summary>Frames the decoder rejected; each played as silence.</summary>
    public int Errors { get; private set; }

    /// <summary>Output samples past the frames' end, played as silence to reach <see cref="Length"/>.</summary>
    public long Padded { get; private set; }

    public int Read(Span<float> destination)
    {
        int wanted = (int)Math.Min(destination.Length / Channels, Length - Position);
        int written = 0;
        while (written < wanted)
        {
            if (_decodedAt == _decodedFrames && !DecodeNext())
            {
                // The frames ran out before the stated length: silence to the end.
                int rest = wanted - written;
                destination.Slice(written * Channels, rest * Channels).Clear();
                Padded += rest;
                written = wanted;
                break;
            }

            int available = _decodedFrames - _decodedAt;
            if (_discard > 0)
            {
                int skip = (int)Math.Min(_discard, available);
                _discard -= skip;
                _decodedAt += skip;
                continue;
            }

            int take = Math.Min(available, wanted - written);
            _decoded.AsSpan(_decodedAt * Channels, take * Channels).CopyTo(destination[(written * Channels)..]);
            _decodedAt += take;
            written += take;
        }

        Position += written;
        return written;
    }

    public void Seek(long frame)
    {
        frame = Math.Clamp(frame, 0, Length);
        long target = frame + Xma2Audio.Delay;            // in decoded samples
        long needed = Math.Max(0, (target / FrameSamples) - 1); // the frame before the target's, for the overlap
        (int packet, long first) = Xma2Audio.PacketBefore(_firstFrames, needed);
        _decoder.Reset();
        _cursor = _packets.FirstFrame(packet) ?? new XmaCursor(packet, 0);
        _ended = false;
        _decodedAt = _decodedFrames = 0;
        _discard = target - (first * FrameSamples);
        Position = frame;
    }

    public void Dispose()
    {
    }

    private bool DecodeNext()
    {
        if (_ended)
        {
            return false;
        }

        int length = _packets.ReadFrame(ref _cursor, _frame);
        if (length == 0)
        {
            _decoder.Flush(_decoded);
            _ended = true;
        }
        else
        {
            try
            {
                _decoder.Decode(_frame, _decoded);
            }
            catch (InvalidDataException)
            {
                // A frame that does not decode plays as silence of its length, so timing holds.
                Errors++;
                _decoder.Reset();
                Array.Clear(_decoded);
            }
        }

        _decodedAt = 0;
        _decodedFrames = FrameSamples;
        return true;
    }
}
