using System.Buffers.Binary;

namespace Angel9.Formats.Media;

/// <summary>Writes PCM as a 16-bit WAV file; more than two channels use WAVE_FORMAT_EXTENSIBLE.</summary>
public static class WavWriter
{
    /// <summary>Decodes <paramref name="source"/> from its start and writes it to <paramref name="output"/>.</summary>
    /// <returns>The frames written.</returns>
    /// <exception cref="InvalidDataException">The source's data is not laid out as expected.</exception>
    public static long Write(Stream output, IPcmSource source, CancellationToken cancellationToken = default)
    {
        int channels = source.Channels;
        long frames = source.Length;
        long dataBytes = frames * channels * 2;
        if (dataBytes > uint.MaxValue - 128)
        {
            throw new InvalidDataException("The sound is too long for a WAV file.");
        }

        output.Write(Header(channels, source.SampleRate, (uint)dataBytes));
        source.Seek(0);
        float[] buffer = new float[8192 * channels];
        byte[] bytes = new byte[buffer.Length * 2];
        long written = 0;
        while (written < frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, (frames - written) * channels)));
            if (read == 0)
            {
                break;
            }

            int samples = read * channels;
            for (int i = 0; i < samples; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), ToInt16(buffer[i]));
            }

            output.Write(bytes, 0, samples * 2);
            written += read;
        }

        // A source that ends early is padded with silence, so the header stays true.
        Array.Clear(bytes);
        for (long left = (frames - written) * channels * 2; left > 0; left -= bytes.Length)
        {
            output.Write(bytes, 0, (int)Math.Min(bytes.Length, left));
        }

        return frames;
    }

    /// <summary>The RIFF header for <paramref name="dataBytes"/> of 16-bit samples: 44 bytes, or 68 for more than two channels.</summary>
    public static byte[] Header(int channels, int sampleRate, uint dataBytes)
    {
        bool extensible = channels > 2;
        int format = extensible ? 40 : 16;
        byte[] header = new byte[12 + 8 + format + 8];
        Span<byte> h = header;
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], (uint)(header.Length - 8) + dataBytes);
        "WAVE"u8.CopyTo(h[8..]);
        "fmt "u8.CopyTo(h[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], (uint)format);
        BinaryPrimitives.WriteUInt16LittleEndian(h[20..], extensible ? (ushort)0xFFFE : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(h[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[28..], (uint)(sampleRate * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(h[32..], (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 16);
        if (extensible)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h[36..], 22);
            BinaryPrimitives.WriteUInt16LittleEndian(h[38..], 16); // valid bits
            BinaryPrimitives.WriteUInt32LittleEndian(h[40..], 0); // no speaker positions: the channels are stems
            new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(h[44..]); // KSDATAFORMAT_SUBTYPE_PCM
        }

        "data"u8.CopyTo(h[(20 + format)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[(24 + format)..], dataBytes);
        return header;
    }

    public static short ToInt16(float sample) => (short)Math.Clamp(MathF.Round(sample * 32767f), -32768f, 32767f);
}
