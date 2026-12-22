using System.Buffers.Binary;

namespace Angel9.Formats.Media;

/// <summary>
/// Writes XMA2 data as a RIFF file with an XMA2WAVEFORMATEX header (format tag 0x166), which
/// FFmpeg and vgmstream read (FFmpeg n9.1 decodes the game's exports; Angel9 decodes XMA2 itself in
/// <see cref="Xma.Xma2Audio"/>, which is how they play and export as WAV). The game's
/// XMA2 streams (1,818, all mono at about 32 kHz) keep 2 KiB XMA packets as they are, each with
/// a valid packet header (14–16 frames, metadata 1).
/// </summary>
public static class XmaWriter
{
    public const int PacketSize = 2048;

    /// <summary>Packets per XMA block in the header; any multiple of the packet size will do.</summary>
    private const int BytesPerBlock = 32 * PacketSize;

    /// <param name="data">The stream's data chunk: whole 2 KiB packets.</param>
    /// <param name="samples">Samples of one channel the data decodes to.</param>
    public static void Write(Stream output, ReadOnlySpan<byte> data, int channels, int sampleRate, uint samples)
    {
        int length = data.Length / PacketSize * PacketSize;
        int blocks = Math.Max(1, (length + BytesPerBlock - 1) / BytesPerBlock);
        byte[] header = new byte[12 + 8 + 52 + 8];
        Span<byte> h = header;
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], (uint)(header.Length - 8 + length));
        "WAVE"u8.CopyTo(h[8..]);
        "fmt "u8.CopyTo(h[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 52);
        Span<byte> f = h[20..];
        BinaryPrimitives.WriteUInt16LittleEndian(f, 0x0166); // WAVE_FORMAT_XMA2
        BinaryPrimitives.WriteUInt16LittleEndian(f[2..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(f[4..], (uint)sampleRate);
        double seconds = sampleRate > 0 ? samples / (double)sampleRate : 0;
        BinaryPrimitives.WriteUInt32LittleEndian(f[8..], seconds > 0 ? (uint)(length / seconds) : 0); // average bytes per second
        BinaryPrimitives.WriteUInt16LittleEndian(f[12..], (ushort)(channels * 2)); // block align
        BinaryPrimitives.WriteUInt16LittleEndian(f[14..], 16); // bits per sample
        BinaryPrimitives.WriteUInt16LittleEndian(f[16..], 34); // extra bytes
        BinaryPrimitives.WriteUInt16LittleEndian(f[18..], (ushort)((channels + 1) / 2)); // streams of one or two channels
        BinaryPrimitives.WriteUInt32LittleEndian(f[20..], channels == 1 ? 0x4u : 0x3u); // front centre, or front left and right
        BinaryPrimitives.WriteUInt32LittleEndian(f[24..], samples); // samples encoded
        BinaryPrimitives.WriteUInt32LittleEndian(f[28..], BytesPerBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(f[32..], 0); // play begin
        BinaryPrimitives.WriteUInt32LittleEndian(f[36..], samples); // play length
        // Loop begin, loop length and loop count stay zero.
        f[49] = 4; // encoder version
        BinaryPrimitives.WriteUInt16LittleEndian(f[50..], (ushort)blocks);
        "data"u8.CopyTo(h[72..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[76..], (uint)length);
        output.Write(header);
        output.Write(data[..length]);
    }
}
