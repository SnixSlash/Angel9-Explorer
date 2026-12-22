// Ported from OpenRPF9's AwcTools.cs (OggOpusTool and OpusPacketTool; MIT, see
// THIRD-PARTY-NOTICES.md). The page layout and headers follow RFC 3533 and RFC 7845.

using System.Buffers.Binary;
using System.Text;

namespace Angel9.Formats.Media;

/// <summary>Wraps raw Opus packets in an Ogg Opus file, which common players open.</summary>
public static class OggOpusWriter
{
    /// <summary>The usual encoder delay, in samples at 48 kHz.</summary>
    public const int PreSkip = 312;

    private const int PacketsPerPage = 50;

    // Frame sizes in samples at 48 kHz: SILK-only configurations (0–11) and CELT-only ones (16–31).
    private static readonly int[] SilkFrames = [480, 960, 1920, 2880];
    private static readonly int[] CeltFrames = [120, 240, 480, 960];

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <param name="inputRate">The original sample rate, recorded for players; Opus itself always runs at 48 kHz.</param>
    /// <param name="serial">The logical stream's serial number.</param>
    public static void Write(Stream output, IReadOnlyList<byte[]> packets, int channels, int inputRate, uint serial)
    {
        ArgumentOutOfRangeException.ThrowIfZero(packets.Count);
        channels = Math.Clamp(channels, 1, 2);

        byte[] head = new byte[19];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1;
        head[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), PreSkip);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)inputRate);
        WritePage(output, serial, 0, 2, 0, [head]);

        byte[] vendor = Encoding.ASCII.GetBytes("Angel9");
        byte[] tags = new byte[8 + 4 + vendor.Length + 4];
        "OpusTags"u8.CopyTo(tags);
        BinaryPrimitives.WriteInt32LittleEndian(tags.AsSpan(8), vendor.Length);
        vendor.CopyTo(tags, 12);
        WritePage(output, serial, 1, 0, 0, [tags]);

        // A page holds at most 255 lacing values: one per packet, plus one per whole 255 bytes.
        ulong granule = PreSkip;
        uint sequence = 2;
        var page = new List<byte[]>(PacketsPerPage);
        int segments = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            byte[] packet = packets[i];
            int needed = (packet.Length / 255) + 1;
            if (page.Count == PacketsPerPage || segments + needed > 255)
            {
                WritePage(output, serial, sequence++, 0, granule, [.. page]);
                page.Clear();
                segments = 0;
            }

            page.Add(packet);
            segments += needed;
            granule += (ulong)PacketSamples(packet);
        }

        WritePage(output, serial, sequence, 4, granule, [.. page]); // 4: the last page
    }

    /// <summary>Samples at 48 kHz that a packet decodes to, from its table-of-contents byte.</summary>
    public static int PacketSamples(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
        {
            return 0;
        }

        int config = packet[0] >> 3;
        int frameSize = config < 12 ? SilkFrames[config & 3]
            : config < 16 ? ((config & 1) == 0 ? 480 : 960)
            : CeltFrames[config & 3];
        int frames = (packet[0] & 3) switch
        {
            0 => 1,
            1 or 2 => 2,
            _ => packet.Length < 2 ? 0 : packet[1] & 0x3F,
        };
        return frames * frameSize;
    }

    private static void WritePage(Stream output, uint serial, uint sequence, byte type, ulong granule, byte[][] packets)
    {
        var lacing = new List<byte>();
        int bodyLength = 0;
        foreach (byte[] packet in packets)
        {
            int left = packet.Length;
            while (left >= 255)
            {
                lacing.Add(255);
                left -= 255;
            }

            lacing.Add((byte)left);
            bodyLength += packet.Length;
        }

        byte[] page = new byte[27 + lacing.Count + bodyLength];
        "OggS"u8.CopyTo(page);
        page[5] = type;
        BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = (byte)lacing.Count;
        lacing.CopyTo(page, 27);
        int at = 27 + lacing.Count;
        foreach (byte[] packet in packets)
        {
            packet.CopyTo(page, at);
            at += packet.Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Crc(page));
        output.Write(page);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (byte b in data)
        {
            crc = (crc << 8) ^ CrcTable[((crc >> 24) ^ b) & 0xFF];
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i << 24;
            for (int k = 0; k < 8; k++)
            {
                value = (value & 0x8000_0000) != 0 ? (value << 1) ^ 0x04C1_1DB7 : value << 1;
            }

            table[i] = value;
        }

        return table;
    }
}
