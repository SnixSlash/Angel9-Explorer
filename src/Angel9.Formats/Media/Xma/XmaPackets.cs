using System.Buffers.Binary;
using Angel9.Core.IO;

namespace Angel9.Formats.Media.Xma;

/// <summary>
/// The 32-bit big-endian header in front of every 2 KiB XMA2 packet: how many frames start in
/// the packet (6 bits), where the first of them starts in bits after the header (15 bits),
/// a metadata field (3 bits), and how many packets of other streams follow before this
/// stream's next one (8 bits).
/// </summary>
public readonly record struct XmaPacketHeader(int Frames, int FirstFrame, int Metadata, int Skip)
{
    public static XmaPacketHeader Read(ReadOnlySpan<byte> packet)
    {
        uint word = BinaryPrimitives.ReadUInt32BigEndian(packet);
        return new XmaPacketHeader((int)(word >> 26), (int)((word >> 11) & 0x7FFF), (int)((word >> 8) & 7), (int)(word & 0xFF));
    }
}

/// <summary>
/// A place in an XMA stream: a packet and a bit in its payload (after the header), and whether
/// a frame starts there (the trailer bit of the frame before; true at a packet's first frame).
/// </summary>
internal readonly record struct XmaCursor(int Packet, int Bit, bool More = true);

/// <summary>
/// Reads the frames of one XMA stream out of its packets. Frames follow one another bit to bit
/// through a packet's payload. The last bit of each frame says whether another starts after it
/// in the same packet; if not, the rest of the packet is padding (all ones) unless the next
/// packet's header says that its first bits finish a frame, which then starts here and continues
/// past the next packet's header. Packets are read from the source as needed, a run at a time.
/// Not thread-safe.
/// </summary>
internal sealed class XmaPackets
{
    public const int PacketSize = 2048;
    public const int HeaderBits = 32;
    public const int PayloadBits = (PacketSize * 8) - HeaderBits;

    /// <summary>A frame length of all ones marks the end of the frames.</summary>
    public const int EndMarker = 0x7FFF;

    private const int RunPackets = 16;

    private readonly IByteSource _data;
    private readonly byte[] _run = new byte[RunPackets * PacketSize];
    private int _runFirst = -1;
    private int _runCount;

    public XmaPackets(IByteSource data)
    {
        _data = data;
        Count = (int)Math.Min(int.MaxValue, data.Length / PacketSize);
    }

    /// <summary>Whole packets in the data.</summary>
    public int Count { get; }

    public XmaPacketHeader Header(int packet) => XmaPacketHeader.Read(Packet(packet));

    /// <summary>The packet after <paramref name="packet"/> that belongs to the same stream.</summary>
    public int Next(int packet) => packet + 1 + Header(packet).Skip;

    /// <summary>Where the first frame that starts in <paramref name="packet"/> starts, or null if the header says none does.</summary>
    public XmaCursor? FirstFrame(int packet)
    {
        XmaPacketHeader header = Header(packet);
        return header.Frames == 0 || header.FirstFrame >= PayloadBits ? null : new XmaCursor(packet, header.FirstFrame);
    }

    /// <summary>
    /// Copies the frame at <paramref name="at"/> into <paramref name="frame"/> from bit 0, zero-padded,
    /// and moves <paramref name="at"/> past it. Returns its length in bits, or 0 at the end of the
    /// frames (the end marker, a length too short to be a frame, or the data running out).
    /// </summary>
    /// <param name="frame">At least 4 KiB + 8 bytes.</param>
    public int ReadFrame(ref XmaCursor at, Span<byte> frame) => ReadFrame(ref at, frame, out _);

    /// <inheritdoc cref="ReadFrame(ref XmaCursor, Span{byte})"/>
    /// <param name="start">Where the frame read starts.</param>
    public int ReadFrame(ref XmaCursor at, Span<byte> frame, out XmaCursor start)
    {
        start = at;
        Span<byte> head = stackalloc byte[4];
        while (at.Packet < Count)
        {
            if (at.Bit >= PayloadBits || !(at.More || ContinuesIntoNext(at.Packet)))
            {
                // Nothing more starts in this packet: go to the first frame of the next one that has one.
                if (NextStart(at.Packet) is not { } next)
                {
                    return 0;
                }

                at = next;
                continue;
            }

            head.Clear();
            XmaCursor probe = at;
            if (!Copy(ref probe, head, XmaFrameDecoder.LengthBits))
            {
                return 0;
            }

            int length = (int)(BinaryPrimitives.ReadUInt32BigEndian(head) >> (32 - XmaFrameDecoder.LengthBits));
            if (length == EndMarker || length <= XmaFrameDecoder.LengthBits)
            {
                // Padding where a frame could have started.
                at = at with { More = false, Bit = PayloadBits };
                continue;
            }

            frame[..Math.Min(frame.Length, ((length + 7) / 8) + 8)].Clear();
            probe = at;
            if (!Copy(ref probe, frame, length))
            {
                return 0;
            }

            bool more = ((frame[(length - 1) >> 3] >> (7 - ((length - 1) & 7))) & 1) != 0;
            start = at;
            at = probe with { More = more };
            return length;
        }

        return 0;
    }

    /// <summary>True if the bits from <paramref name="at"/> to the end of its packet are all ones, or start a frame that the next packet finishes.</summary>
    public bool PaddedWithOnes(XmaCursor at)
    {
        if (at.Bit >= PayloadBits || ContinuesIntoNext(at.Packet))
        {
            return true;
        }

        var reader = new XmaBitReader(Packet(at.Packet), -1, HeaderBits + at.Bit);
        for (int left = PayloadBits - at.Bit; left > 0; left -= 32)
        {
            int n = Math.Min(32, left);
            if (reader.Read(n) != (n == 32 ? uint.MaxValue : (1u << n) - 1))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True if the packet after <paramref name="packet"/> starts by finishing a frame begun in this one.</summary>
    private bool ContinuesIntoNext(int packet)
    {
        int next = Next(packet);
        return next < Count && Header(next).FirstFrame > 0;
    }

    /// <summary>The first frame of the first packet after <paramref name="packet"/> in which one starts, or null if none does.</summary>
    private XmaCursor? NextStart(int packet)
    {
        for (int p = Next(packet); p < Count; p = Next(p))
        {
            if (FirstFrame(p) is { } start)
            {
                return start;
            }
        }

        return null;
    }

    /// <summary>The bytes of a packet, reading it and the ones after it if needed.</summary>
    public ReadOnlySpan<byte> Packet(int packet)
    {
        if (packet < _runFirst || packet >= _runFirst + _runCount)
        {
            int count = Math.Min(RunPackets, Count - packet);
            int read = _data.Read((long)packet * PacketSize, _run.AsSpan(0, count * PacketSize));
            _run.AsSpan(read, (count * PacketSize) - read).Clear();
            _runFirst = packet;
            _runCount = count;
        }

        return _run.AsSpan((packet - _runFirst) * PacketSize, PacketSize);
    }

    /// <summary>Copies <paramref name="bits"/> payload bits from <paramref name="at"/> into <paramref name="destination"/>, crossing packets. False if the packets run out.</summary>
    private bool Copy(ref XmaCursor at, Span<byte> destination, int bits)
    {
        int written = 0;
        int packet = at.Packet, bit = at.Bit;
        while (written < bits)
        {
            if (bit >= PayloadBits)
            {
                packet = Next(packet);
                bit = 0;
            }

            if (packet >= Count)
            {
                return false;
            }

            int take = Math.Min(bits - written, PayloadBits - bit);
            var reader = new XmaBitReader(Packet(packet), -1, HeaderBits + bit);
            int left = take;
            while (left > 0)
            {
                int n = Math.Min(32, left);
                Put(destination, written, reader.Read(n), n);
                written += n;
                left -= n;
            }

            bit += take;
        }

        at = new XmaCursor(packet, bit, at.More);
        return true;
    }

    /// <summary>Writes the low <paramref name="n"/> bits of <paramref name="value"/> at bit <paramref name="at"/>, most significant first; the destination must be zero there.</summary>
    private static void Put(Span<byte> destination, int at, uint value, int n)
    {
        ulong v = (ulong)value << (64 - n); // left-aligned
        int shift = at & 7;
        int index = at >> 3;
        v >>= shift;
        int bytes = (shift + n + 7) >> 3;
        for (int i = 0; i < bytes; i++)
        {
            destination[index + i] |= (byte)(v >> (56 - (8 * i)));
        }
    }
}
