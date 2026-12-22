using Angel9.Core.IO;

namespace Angel9.Formats.Media;

/// <summary>How audio streams are written out.</summary>
public enum AudioFileFormat
{
    /// <summary>Decoded to 16-bit PCM.</summary>
    Wav,

    /// <summary>Opus packets as they are, in an Ogg Opus file.</summary>
    Ogg,

    /// <summary>XMA2 as it is, in a RIFF file.</summary>
    Xma,
}

/// <summary>Writes AWC streams out as WAV, Ogg Opus or XMA files.</summary>
public static class AudioExport
{
    public static string Extension(AudioFileFormat format) => format switch
    {
        AudioFileFormat.Ogg => ".ogg",
        AudioFileFormat.Xma => ".xma",
        _ => ".wav",
    };

    /// <summary>
    /// What a stream is written as when <paramref name="wanted"/> is asked for, or null if it
    /// cannot be written: XMA2 as it is unless WAV is asked for (then decoded), PCM always as
    /// WAV, a multi-channel sound only as WAV (its channel rows each have their own Opus stream).
    /// </summary>
    public static AudioFileFormat? Effective(AwcContainer awc, AwcStream stream, AudioFileFormat wanted)
    {
        if (stream.Format is { Codec: AwcAudio.XmaCodec } && stream.Data is not null && stream.Substream is null)
        {
            return wanted == AudioFileFormat.Wav ? AudioFileFormat.Wav : AudioFileFormat.Xma;
        }

        if (AwcAudio.Unsupported(awc, stream) is not null)
        {
            return null;
        }

        return wanted == AudioFileFormat.Ogg && stream.HasOpus ? AudioFileFormat.Ogg
            : wanted == AudioFileFormat.Ogg && stream.IsMultiChannel ? null
            : AudioFileFormat.Wav;
    }

    /// <summary>Writes a stream to the file <paramref name="path"/> gives for the extension used. Returns that path, or null if the stream cannot be written.</summary>
    /// <exception cref="InvalidDataException">The stream's data is not laid out as expected.</exception>
    public static string? Write(IByteSource container, AwcContainer awc, AwcStream stream, AudioFileFormat wanted, Func<string, string> path, CancellationToken cancellationToken = default)
    {
        if (Effective(awc, stream, wanted) is not { } format)
        {
            return null;
        }

        string file = path(Extension(format));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);
        Write(output, container, awc, stream, format, cancellationToken);
        return file;
    }

    /// <summary>Writes a stream in <paramref name="format"/>, which must be what <see cref="Effective"/> allows.</summary>
    /// <exception cref="InvalidDataException">The stream cannot be written that way, or its data is not laid out as expected.</exception>
    public static void Write(Stream output, IByteSource container, AwcContainer awc, AwcStream stream, AudioFileFormat format, CancellationToken cancellationToken = default)
    {
        switch (format)
        {
            case AudioFileFormat.Xma:
                AwcChunk data = stream.Data ?? throw new InvalidDataException("The stream has no data.");
                AwcFormat xma = stream.Format!.Value;
                byte[] bytes = new byte[data.Size];
                container.Read(data.Offset, bytes);
                XmaWriter.Write(output, bytes, Math.Max(1, xma.Channels), xma.SampleRate, xma.Samples);
                break;
            case AudioFileFormat.Ogg:
                List<byte[]> packets = AwcContainer.Packets(container, stream) is { Count: > 0 } found ? found : throw new InvalidDataException("The stream holds no Opus packets.");
                AwcFormat opus = stream.Format!.Value;
                OggOpusWriter.Write(output, packets, opus.Channels, opus.SampleRate, stream.Id);
                break;
            default:
                using (IPcmSource pcm = AwcAudio.Open(container, awc, stream))
                {
                    WavWriter.Write(output, pcm, cancellationToken);
                }

                break;
        }
    }
}
