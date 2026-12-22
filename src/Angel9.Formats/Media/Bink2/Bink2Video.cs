// Written for Angel9 from bink2-decoder's description of the format (docs/SPEC.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md).

using System.Buffers.Binary;
using Angel9.Core.IO;

namespace Angel9.Formats.Media.Bink2;

/// <summary>One audio track of a Bink 2 video, as the header lists it.</summary>
/// <param name="SampleRate">In Hz.</param>
/// <param name="Channels">1 or 2 (flag 0x2000 is stereo).</param>
/// <param name="IsDct">True for the DCT codec (flag 0x1000), the only one decoded here.</param>
/// <param name="Id">The track id from the header.</param>
public sealed record Bink2AudioTrack(int SampleRate, int Channels, bool IsDct, int Id)
{
    /// <summary>The raw audio flags (high half of the rate word).</summary>
    public int Flags { get; init; }

    /// <summary>The largest decoded size the header gives for the track, in bytes.</summary>
    public long MaxDecodedSize { get; init; }
}

/// <summary>
/// A Bink 2 file (<c>KB2</c> plus a revision letter): the header, the audio track table and the
/// frame index. Frames are read from the source on demand.
/// </summary>
/// <remarks>
/// Layout: u32 file size − 8 at +4, frames at +8, largest frame at +12, width and height at +20
/// and +24, frame rate at +28 / +32, video flags at +36 (0x00100000 = alpha plane, bits 0–1
/// choose the slice count), audio track count at +40. Revisions i and later add a u32 at +44.
/// Then per track: largest decoded size, then u16 sample rate and u16 flags, then the id. Then
/// one u32 per frame: bit 0 marks a keyframe, the rest is the frame's offset in the file. Each
/// frame holds, per audio track, a u32 size and that many bytes, and then the video packet.
/// </remarks>
public sealed class Bink2Video
{
    /// <summary>Alpha plane present (video flags).</summary>
    public const int AlphaFlag = 0x0010_0000;

    private const int MaxFrames = 1_000_000;
    private const int MaxTracks = 256;

    private readonly IByteSource _source;
    private readonly long[] _offsets;   // FrameCount + 1 entries; the last is the end of the last frame
    private readonly int[] _keyframes;  // ascending

    private Bink2Video(IByteSource source, char revision, int width, int height, int rateNumerator, int rateDenominator,
        int videoFlags, int largestFrame, IReadOnlyList<Bink2AudioTrack> tracks, long[] offsets, bool[] keyframe)
    {
        _source = source;
        Revision = revision;
        Width = width;
        Height = height;
        RateNumerator = rateNumerator;
        RateDenominator = rateDenominator;
        VideoFlags = videoFlags;
        LargestFrameSize = largestFrame;
        AudioTracks = tracks;
        _offsets = offsets;
        Keyframes = keyframe;
        var list = new List<int>();
        for (int i = 0; i < keyframe.Length; i++)
        {
            if (keyframe[i])
            {
                list.Add(i);
            }
        }

        _keyframes = [.. list];
    }

    public int Width { get; }

    public int Height { get; }

    public int FrameCount => _offsets.Length - 1;

    public int RateNumerator { get; }

    public int RateDenominator { get; }

    public double FramesPerSecond => RateNumerator / (double)RateDenominator;

    public TimeSpan Duration => TimeSpan.FromSeconds(FrameCount / FramesPerSecond);

    /// <summary>The revision letter after <c>KB2</c>.</summary>
    public char Revision { get; }

    /// <summary>The video flags word at +36.</summary>
    public int VideoFlags { get; }

    public bool HasAlpha => (VideoFlags & AlphaFlag) != 0;

    /// <summary>The largest frame size the header gives, in bytes.</summary>
    public int LargestFrameSize { get; }

    public IReadOnlyList<Bink2AudioTrack> AudioTracks { get; }

    /// <summary>Per frame, whether the index marks it as a keyframe.</summary>
    internal bool[] Keyframes { get; }

    /// <summary>The frames the index marks as keyframes, in order.</summary>
    public ReadOnlySpan<int> KeyframeList => _keyframes;

    /// <summary>Reads the header and frame index.</summary>
    /// <param name="source">The video's bytes alone: offset 0 is the <c>KB2</c> signature.</param>
    /// <exception cref="InvalidDataException">Not a Bink 2 file, or the header or index is broken.</exception>
    public static Bink2Video Open(IByteSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Span<byte> head = stackalloc byte[48];
        int read = source.Read(0, head);
        if (read < 44 || !head.StartsWith("KB2"u8) || head[3] is < (byte)'a' or > (byte)'z')
        {
            throw new InvalidDataException("Not a Bink 2 video (no KB2 signature).");
        }

        char revision = (char)head[3];
        long fileSize = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) + 8L;
        uint frames = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]);
        uint largest = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(head[20..]);
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(head[24..]);
        uint rateNumerator = BinaryPrimitives.ReadUInt32LittleEndian(head[28..]);
        uint rateDenominator = BinaryPrimitives.ReadUInt32LittleEndian(head[32..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(head[36..]);
        uint trackCount = BinaryPrimitives.ReadUInt32LittleEndian(head[40..]);
        if (frames is 0 or > MaxFrames)
        {
            throw new InvalidDataException($"Bink 2: implausible frame count {frames}.");
        }

        if (width is 0 or > 7680 || height is 0 or > 4800)
        {
            throw new InvalidDataException($"Bink 2: implausible picture size {width}x{height}.");
        }

        if (rateNumerator == 0 || rateDenominator == 0 || rateNumerator > int.MaxValue || rateDenominator > int.MaxValue)
        {
            throw new InvalidDataException("Bink 2: no frame rate.");
        }

        if (trackCount > MaxTracks)
        {
            throw new InvalidDataException($"Bink 2: implausible audio track count {trackCount}.");
        }

        int position = 44 + (revision >= 'i' ? 4 : 0);
        int tracks = (int)trackCount;
        int tableLength = (12 * tracks) + (4 * (int)frames);
        byte[] table = new byte[tableLength];
        if (source.Read(position, table) != tableLength)
        {
            throw new InvalidDataException("Bink 2: the header is cut short.");
        }

        var list = new Bink2AudioTrack[tracks];
        for (int t = 0; t < tracks; t++)
        {
            uint maxSize = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(4 * t));
            uint rateAndFlags = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan((4 * tracks) + (4 * t)));
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan((8 * tracks) + (4 * t)));
            int audioFlags = (int)(rateAndFlags >> 16);
            list[t] = new Bink2AudioTrack((int)(rateAndFlags & 0xFFFF), (audioFlags & 0x2000) != 0 ? 2 : 1, (audioFlags & 0x1000) != 0, (int)id)
            {
                Flags = audioFlags,
                MaxDecodedSize = maxSize,
            };
        }

        long headerEnd = position + tableLength;
        var offsets = new long[frames + 1];
        bool[] keyframe = new bool[frames];
        ReadOnlySpan<byte> index = table.AsSpan(12 * tracks);
        for (int i = 0; i < frames; i++)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(index[(4 * i)..]);
            long offset = value & ~1u;
            keyframe[i] = (value & 1) != 0;
            if (offset < headerEnd || (i > 0 && offset <= offsets[i - 1]) || offset > fileSize)
            {
                throw new InvalidDataException($"Bink 2: frame {i} has a bad offset 0x{offset:X}.");
            }

            offsets[i] = offset;
        }

        offsets[frames] = fileSize;
        return new Bink2Video(source, revision, (int)width, (int)height, (int)rateNumerator, (int)rateDenominator,
            (int)flags, (int)Math.Min(largest, int.MaxValue), list, offsets, keyframe);
    }

    public bool IsKeyframe(int frame) => Keyframes[CheckFrame(frame)];

    /// <summary>The last keyframe at or before <paramref name="frame"/>, or 0 if the index marks none there.</summary>
    public int KeyframeAtOrBefore(int frame)
    {
        CheckFrame(frame);
        int i = Array.BinarySearch(_keyframes, frame);
        if (i >= 0)
        {
            return frame;
        }

        i = ~i - 1;
        return i >= 0 ? _keyframes[i] : 0;
    }

    /// <summary>Where frame <paramref name="frame"/> starts in the file.</summary>
    public long FrameOffset(int frame) => _offsets[CheckFrame(frame)];

    /// <summary>The size of frame <paramref name="frame"/> in bytes, audio included.</summary>
    public int FrameSize(int frame)
    {
        CheckFrame(frame);
        return (int)(_offsets[frame + 1] - _offsets[frame]);
    }

    /// <summary>Copies frame <paramref name="frame"/> (audio and video) into <paramref name="destination"/>, which must hold <see cref="FrameSize"/> bytes.</summary>
    /// <exception cref="InvalidDataException">The source ends before the frame does.</exception>
    public void ReadFrame(int frame, Span<byte> destination)
    {
        int size = FrameSize(frame);
        if (_source.Read(_offsets[frame], destination[..size]) != size)
        {
            throw new InvalidDataException($"Bink 2: frame {frame} is cut short.");
        }
    }

    /// <summary>Finds the video packet inside a frame read with <see cref="ReadFrame"/>: it follows one sized payload per audio track.</summary>
    /// <exception cref="InvalidDataException">An audio payload runs past the frame.</exception>
    public int VideoPacketStart(ReadOnlySpan<byte> frameBytes)
    {
        int position = 0;
        for (int t = 0; t < AudioTracks.Count; t++)
        {
            if (position + 4 > frameBytes.Length)
            {
                throw new InvalidDataException("Bink 2: an audio payload runs past the frame.");
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(frameBytes[position..]);
            if (size > (uint)(frameBytes.Length - position - 4))
            {
                throw new InvalidDataException("Bink 2: an audio payload runs past the frame.");
            }

            position += 4 + (int)size;
        }

        return position;
    }

    /// <summary>The payload of audio track <paramref name="track"/> inside a frame read with <see cref="ReadFrame"/> (empty if it has none).</summary>
    public ReadOnlySpan<byte> AudioPayload(ReadOnlySpan<byte> frameBytes, int track)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(track, AudioTracks.Count);
        int position = 0;
        for (int t = 0; ; t++)
        {
            if (position + 4 > frameBytes.Length)
            {
                throw new InvalidDataException("Bink 2: an audio payload runs past the frame.");
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(frameBytes[position..]);
            if (size > (uint)(frameBytes.Length - position - 4))
            {
                throw new InvalidDataException("Bink 2: an audio payload runs past the frame.");
            }

            if (t == track)
            {
                return frameBytes.Slice(position + 4, (int)size);
            }

            position += 4 + (int)size;
        }
    }

    /// <summary>
    /// Reads only the payload of audio track <paramref name="track"/> of frame <paramref name="frame"/>
    /// into <paramref name="buffer"/> (made larger when needed) and returns its length.
    /// </summary>
    /// <exception cref="InvalidDataException">The payloads run past the frame, or the source ends early.</exception>
    public int ReadAudioPayload(int frame, int track, ref byte[] buffer)
    {
        CheckFrame(frame);
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(track, AudioTracks.Count);
        long position = _offsets[frame], end = _offsets[frame + 1];
        Span<byte> word = stackalloc byte[4];
        for (int t = 0; ; t++)
        {
            if (position + 4 > end || _source.Read(position, word) != 4)
            {
                throw new InvalidDataException($"Bink 2: the audio of frame {frame} runs past the frame.");
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(word);
            if (size > end - position - 4)
            {
                throw new InvalidDataException($"Bink 2: the audio of frame {frame} runs past the frame.");
            }

            if (t == track)
            {
                if (buffer.Length < size)
                {
                    buffer = new byte[size];
                }

                if (_source.Read(position + 4, buffer.AsSpan(0, (int)size)) != size)
                {
                    throw new InvalidDataException($"Bink 2: frame {frame} is cut short.");
                }

                return (int)size;
            }

            position += 4 + size;
        }
    }

    /// <summary>The size of the largest frame, from the index.</summary>
    public int MaxFrameSize
    {
        get
        {
            long max = 0;
            for (int i = 0; i < FrameCount; i++)
            {
                max = Math.Max(max, _offsets[i + 1] - _offsets[i]);
            }

            return (int)max;
        }
    }

    private int CheckFrame(int frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frame, FrameCount);
        return frame;
    }
}
