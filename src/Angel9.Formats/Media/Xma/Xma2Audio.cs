using Angel9.Core.IO;

namespace Angel9.Formats.Media.Xma;

/// <summary>
/// Decodes XMA2 audio: whole 2 KiB packets of one stream (mono or stereo) as stored in AWC
/// containers (codec 5). XMA2 is WMA Pro in fixed-size packets: frames of 512 samples follow one
/// another through the packets' payloads, each a 15-bit length and then the coded frame.
/// </summary>
public static class Xma2Audio
{
    /// <summary>Samples in each XMA frame.</summary>
    public const int FrameSamples = XmaFrameDecoder.FrameSamples;

    /// <summary>
    /// Decoded samples dropped at the start: sample 0 of the stream is sample 576 of what the
    /// frames decode to. The first frame's 512 samples overlap nothing before the stream and are
    /// never complete (its header's start skip says 512), and the encoder starts the sound 64
    /// samples after that: over the game's 1,818 streams the decoded output is silent before
    /// sample 448, carries only the transform's pre-echo up to 576, has most onsets at 576, and
    /// falls silent 576 + the stated count samples in. FFmpeg and vgmstream drop the same 576.
    /// </summary>
    public const int Delay = FrameSamples + 64;

    /// <summary>
    /// Opens an XMA2 stream (whole 2 KiB packets) as PCM. Opening reads every packet's header
    /// (to know where each packet's frames sit); frames are then decoded as reading reaches them.
    /// </summary>
    /// <param name="data">The stream's data: whole 2 KiB packets.</param>
    /// <param name="channels">1 or 2 (one XMA stream).</param>
    /// <param name="sampleRate">The stream's rate.</param>
    /// <param name="samples">Samples of one channel the stream plays (from the format chunk); the output is trimmed or padded to it. 0 or less: all the frames give.</param>
    /// <param name="seekTable">
    /// The AWC seek table (the sample each packet's first frame starts at; the game's have one
    /// entry per packet, no end entry), or null. Seeking follows the packet headers, which say the
    /// same; the table is only checked against them.
    /// </param>
    /// <exception cref="InvalidDataException">The stream has more than two channels, or its data is not whole XMA packets.</exception>
    public static IPcmSource Open(IByteSource data, int channels, int sampleRate, long samples, uint[]? seekTable = null)
    {
        if (channels is < 1 or > 2)
        {
            throw new InvalidDataException($"XMA2 with {channels} channels (several interleaved streams) cannot be decoded here.");
        }

        if (data.Length < XmaPackets.PacketSize)
        {
            throw new InvalidDataException("The XMA2 data is shorter than one packet.");
        }

        return new Xma2PcmSource(data, channels, sampleRate, samples, seekTable);
    }

    /// <summary>
    /// Walks every frame of a stream and decodes it, checking the structure: that each frame's
    /// coding ends where its length says, that packet headers agree with the frames found, and
    /// that the seek table agrees with the packets' first frames.
    /// </summary>
    public static XmaInspection Inspect(IByteSource data, int channels, int sampleRate, uint[]? seekTable = null, int? bandRate = null)
    {
        var packets = new XmaPackets(data);
        var decoder = new XmaFrameDecoder(channels, bandRate ?? XmaFrameDecoder.BandRate(sampleRate));
        var result = new XmaInspection { Packets = packets.Count };
        if (packets.Count == 0)
        {
            return result;
        }

        byte[] frame = new byte[(1 << XmaFrameDecoder.LengthBits) / 8 + 16];
        float[] output = new float[FrameSamples * channels];
        int[] starting = new int[packets.Count];   // frames found starting in each packet
        int[] firstAt = new int[packets.Count];    // bit where the first of them starts
        long[] firstIndex = new long[packets.Count];
        Array.Fill(firstAt, -1);
        Array.Fill(firstIndex, -1);

        XmaCursor at = packets.FirstFrame(0) ?? new XmaCursor(0, 0);
        while (true)
        {
            int length = packets.ReadFrame(ref at, frame, out XmaCursor start);
            if (length == 0)
            {
                break;
            }

            result.EndPacket = start.Packet;
            if (starting[start.Packet]++ == 0)
            {
                firstAt[start.Packet] = start.Bit;
                firstIndex[start.Packet] = result.Frames;
            }

            if (at.Packet != start.Packet)
            {
                result.SpanningFrames++;
            }

            if (!at.More)
            {
                // The last frame of its packet: what follows should be padding of ones, unless a frame continues into the next packet.
                result.LastInPacket++;
                if (!packets.PaddedWithOnes(at))
                {
                    result.OddPadding++;
                }
            }

            try
            {
                XmaFrameInfo info = decoder.Decode(frame, output);
                result.Count(info);
                if (info.StartSkip >= 0)
                {
                    result.StartSkips.Add((result.Frames, info.StartSkip));
                }

                if (info.EndSkip >= 0)
                {
                    result.EndSkips.Add((result.Frames, info.EndSkip));
                }

            }
            catch (InvalidDataException ex)
            {
                result.FrameErrors++;
                result.FirstError ??= $"frame {result.Frames}: {ex.Message}";
                decoder.Reset();
            }

            result.Frames++;
        }

        for (int p = 0; p < packets.Count; p = packets.Next(p))
        {
            XmaPacketHeader header = packets.Header(p);
            result.Metadata[header.Metadata] = result.Metadata.GetValueOrDefault(header.Metadata) + 1;
            if (header.Skip != 0)
            {
                result.SkippingPackets++;
            }

            if (p > result.EndPacket)
            {
                result.PacketsAfterEnd++;
                continue;
            }

            if (header.Frames != starting[p])
            {
                result.FrameCountMismatches++;
            }

            if (starting[p] > 0 && header.FirstFrame != firstAt[p])
            {
                result.OffsetMismatches++;
            }
        }

        if (seekTable is not null)
        {
            result.SeekTableChecked = true;
            result.SeekTableEntries = seekTable.Length;

            for (int p = 0; p < Math.Min(packets.Count, seekTable.Length); p++)
            {
                if (firstIndex[p] >= 0 && seekTable[p] != firstIndex[p] * FrameSamples)
                {
                    result.SeekTableMismatches++;
                }
            }

            if (seekTable.Length == packets.Count + 1)
            {
                result.SeekTableEnd = seekTable[^1];
            }
        }

        return result;
    }

    /// <summary>The packet to start decoding at so that frame <paramref name="frame"/> is reached, and the index of the frame it starts with.</summary>
    internal static (int Packet, long Frame) PacketBefore(IReadOnlyList<long> firstFrames, long frame)
    {
        int best = 0;
        long bestFrame = 0;
        for (int p = 0; p < firstFrames.Count; p++)
        {
            long f = firstFrames[p];
            if (f < 0)
            {
                continue;
            }

            if (f > frame)
            {
                break;
            }

            best = p;
            bestFrame = f;
        }

        return (best, bestFrame);
    }
}

/// <summary>What <see cref="Xma2Audio.Inspect"/> found in one stream.</summary>
public sealed class XmaInspection
{
    public int Packets { get; set; }

    public int Frames { get; set; }

    /// <summary>Frames whose coding did not end exactly 2 bits before their stated end (1 spare bit, then the trailer bit).</summary>
    public int LengthMismatches { get; set; }

    /// <summary>Frames by the bits left after their last subframe.</summary>
    public SortedDictionary<int, int> Spare { get; } = [];

    /// <summary>Frames the decoder rejected.</summary>
    public int FrameErrors { get; set; }

    public string? FirstError { get; set; }

    /// <summary>Run-level coefficient runs that went past the end of a subframe.</summary>
    public int Overflows { get; set; }

    public int Subframes { get; set; }

    /// <summary>Frames whose trailer bit says no other frame starts after them in their packet (one per packet expected).</summary>
    public int LastInPacket { get; set; }

    /// <summary>Packets whose bits after the last frame are not all ones (and do not start a frame that continues in the next packet).</summary>
    public int OddPadding { get; set; }

    /// <summary>Frames that do not end in the packet they start in.</summary>
    public int SpanningFrames { get; set; }

    /// <summary>The packet the last frame starts in.</summary>
    public int EndPacket { get; set; }

    /// <summary>Packets after the one where the frames end.</summary>
    public int PacketsAfterEnd { get; set; }

    /// <summary>Packets whose header frame count differs from the frames found starting in them.</summary>
    public int FrameCountMismatches { get; set; }

    /// <summary>Packets whose header's first-frame offset differs from where the first frame found in them starts.</summary>
    public int OffsetMismatches { get; set; }

    public int SkippingPackets { get; set; }

    /// <summary>Packets by the metadata field of their header.</summary>
    public SortedDictionary<int, int> Metadata { get; } = [];

    /// <summary>Frames that carry a start skip, and its value.</summary>
    public List<(int Frame, int Samples)> StartSkips { get; } = [];

    /// <summary>Frames that carry an end skip, and its value.</summary>
    public List<(int Frame, int Samples)> EndSkips { get; } = [];

    public bool SeekTableChecked { get; set; }

    /// <summary>Entries in the seek table: one per packet, sometimes with one more for the end.</summary>
    public int SeekTableEntries { get; set; }

    /// <summary>Packets whose seek table entry is not 512 × the index of the first frame starting in them.</summary>
    public int SeekTableMismatches { get; set; }

    /// <summary>The seek table's last entry (the end), if it has one per packet plus one.</summary>
    public long? SeekTableEnd { get; set; }

    internal void Count(XmaFrameInfo info)
    {
        Subframes += info.Subframes;
        Overflows += info.CoefficientOverflows;
        Spare[info.Spare] = Spare.GetValueOrDefault(info.Spare) + 1;
        if (info.Spare != 2)
        {
            LengthMismatches++;
        }
    }
}
