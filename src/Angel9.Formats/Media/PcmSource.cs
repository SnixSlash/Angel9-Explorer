namespace Angel9.Formats.Media;

/// <summary>
/// Decoded audio that is read in order and can seek: interleaved float samples in [-1, 1].
/// Not thread-safe: one reader at a time.
/// </summary>
public interface IPcmSource : IDisposable
{
    /// <summary>Channels in each frame, as stored (a multi-channel sound can have more than two).</summary>
    int Channels { get; }

    int SampleRate { get; }

    /// <summary>Frames in the whole sound.</summary>
    long Length { get; }

    /// <summary>The frame the next <see cref="Read"/> starts at.</summary>
    long Position { get; }

    /// <summary>Fills <paramref name="destination"/> with whole frames. Returns the frames read; 0 at the end.</summary>
    /// <exception cref="InvalidDataException">The data is not laid out as expected.</exception>
    int Read(Span<float> destination);

    /// <summary>Moves to <paramref name="frame"/> (clamped to the sound).</summary>
    void Seek(long frame);
}

/// <summary>Helpers over <see cref="IPcmSource"/>.</summary>
public static class PcmSource
{
    /// <summary>Duration of <paramref name="frames"/> at the source's rate.</summary>
    public static TimeSpan Time(this IPcmSource source, long frames) =>
        source.SampleRate > 0 ? TimeSpan.FromSeconds(frames / (double)source.SampleRate) : TimeSpan.Zero;

    /// <summary>
    /// The loudest sample of each of <paramref name="buckets"/> equal stretches of the sound,
    /// over all channels, for drawing a waveform. Reads the source from the start; on return
    /// it is at its end. <paramref name="progress"/> gets the peaks found so far.
    /// </summary>
    public static float[] Peaks(IPcmSource source, int buckets, IProgress<float[]>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(buckets, 1);
        float[] peaks = new float[buckets];
        long length = Math.Max(1, source.Length);
        int channels = source.Channels;
        float[] buffer = new float[4096 * channels];
        source.Seek(0);
        long frame = 0;
        long nextReport = length / 8;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int frames = source.Read(buffer);
            if (frames == 0)
            {
                break;
            }

            for (int f = 0; f < frames; f++, frame++)
            {
                int bucket = (int)Math.Min(buckets - 1, frame * buckets / length);
                float peak = peaks[bucket];
                for (int c = 0; c < channels; c++)
                {
                    peak = MathF.Max(peak, MathF.Abs(buffer[(f * channels) + c]));
                }

                peaks[bucket] = peak;
            }

            if (progress is not null && frame >= nextReport)
            {
                nextReport += length / 8;
                progress.Report((float[])peaks.Clone());
            }
        }

        return peaks;
    }
}
