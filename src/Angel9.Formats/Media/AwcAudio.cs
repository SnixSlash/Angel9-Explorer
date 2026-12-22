using System.Buffers.Binary;
using Concentus;
using Angel9.Core.IO;

namespace Angel9.Formats.Media;

/// <summary>
/// Opens the audio of an AWC stream as PCM: Opus through Concentus (managed), XMA2 through
/// Angel9's own decoder (<see cref="Xma.Xma2Audio"/>), and PCM as it is.
/// Data is read as it plays, so a long music stream starts at once. A multi-channel stream
/// plays all its channels together; one of its channel rows plays alone.
/// </summary>
public static class AwcAudio
{
    /// <summary>Opus always decodes at this rate.</summary>
    public const int OpusRate = 48000;

    /// <summary>Why a stream cannot be decoded here, or null if it can.</summary>
    public static string? Unsupported(AwcContainer awc, AwcStream stream)
    {
        if (stream.IsMultiChannel)
        {
            IReadOnlyList<AwcStream> channels = awc.ChannelsOf(stream);
            return channels.Count == 0 ? "Its channels are not listed."
                : channels.FirstOrDefault(c => Unsupported(awc, c) is not null) is { } bad ? Unsupported(awc, bad)
                : null;
        }

        return stream.Format switch
        {
            null => "It has no format chunk.",
            { Codec: AwcContainer.OpusCodec } when stream.HasOpus => null,
            { Codec: 0 or 2 or XmaCodec } when stream.Data is not null && stream.Substream is null => null,
            { } format => $"{format.CodecName} cannot be decoded here.",
        };
    }

    /// <summary>The AWC codec number of XMA2.</summary>
    public const int XmaCodec = 5;

    /// <summary>Opens a stream for reading as PCM.</summary>
    /// <param name="container">The container's bytes (its header at 0).</param>
    /// <param name="awc">The container, as read from <paramref name="container"/>.</param>
    /// <exception cref="InvalidDataException">The stream cannot be decoded, or its data is not laid out as expected.</exception>
    public static IPcmSource Open(IByteSource container, AwcContainer awc, AwcStream stream)
    {
        if (Unsupported(awc, stream) is { } reason)
        {
            throw new InvalidDataException(reason);
        }

        if (stream.IsMultiChannel)
        {
            return new InterleavedSource([.. awc.ChannelsOf(stream).Select(c => (IPcmSource)OpenOpus(container, awc, c))]);
        }

        AwcFormat format = stream.Format!.Value;
        // A channel row of a multi-channel sound has no data chunk of its own: only Opus reaches here so.
        return format.Codec switch
        {
            AwcContainer.OpusCodec => OpenOpus(container, awc, stream),
            XmaCodec => Xma.Xma2Audio.Open(new SliceByteSource(container, stream.Data!.Value.Offset, stream.Data.Value.Size), Math.Max(1, format.Channels), format.SampleRate, format.Samples, awc.SeekTable(stream)),
            _ => new RawPcmSource(container, stream.Data!.Value, format),
        };
    }

    private static OpusSource OpenOpus(IByteSource container, AwcContainer awc, AwcStream stream)
    {
        AwcFormat format = stream.Format!.Value;
        int channels = Math.Clamp(format.Channels, 1, 2);
        List<OpusSource.Block> blocks = stream.Substream is { } sub ? SuperblockBlocks(container, sub, channels) : PlainBlocks(container, awc, stream, channels);
        return new OpusSource(container, blocks, channels, format.Samples);
    }

    /// <summary>A plain stream's data blocks, with the frame each starts at.</summary>
    private static List<OpusSource.Block> PlainBlocks(IByteSource container, AwcContainer awc, AwcStream stream, int channels)
    {
        AwcChunk data = stream.Data!.Value;
        int count = (data.Size + AwcContainer.OpusBlock - 1) / AwcContainer.OpusBlock;
        var blocks = new List<OpusSource.Block>(count);
        // The seek table has a start per block and one for the end, in samples of all channels.
        if (awc.SeekTable(stream) is { } table && table.Length >= count && IsAscending(table.AsSpan(0, count)))
        {
            for (int i = 0; i < count; i++)
            {
                blocks.Add(new OpusSource.Block(data.Offset + ((long)i * AwcContainer.OpusBlock), table[i] / (uint)channels));
            }

            return blocks;
        }

        // Without one, count the frames from the packets' table-of-contents bytes.
        byte[] bytes = new byte[data.Size];
        container.Read(data.Offset, bytes);
        long start = 0;
        for (int i = 0; i < count; i++)
        {
            int at = i * AwcContainer.OpusBlock;
            ReadOnlySpan<byte> block = bytes.AsSpan(at, Math.Min(AwcContainer.OpusBlock, bytes.Length - at));
            blocks.Add(new OpusSource.Block(data.Offset + at, start));
            foreach (Range packet in AwcContainer.BlockPackets(block, i))
            {
                start += OggOpusWriter.PacketSamples(block[packet]);
            }
        }

        return blocks;
    }

    /// <summary>A channel row's blocks across the parent's superblocks, from each superblock's directory.</summary>
    private static List<OpusSource.Block> SuperblockBlocks(IByteSource container, AwcSubstream sub, int channels)
    {
        var blocks = new List<OpusSource.Block>();
        byte[] head = new byte[AwcContainer.OpusBlock * 2];
        for (long at = 0; at < sub.Data.Size; at += sub.SuperblockSize)
        {
            long offset = sub.Data.Offset + at;
            int size = (int)Math.Min(sub.SuperblockSize, sub.Data.Size - at);
            int read = container.Read(offset, head.AsSpan(0, Math.Min(head.Length, size)));
            AwcSuperblock? directory = AwcSuperblock.TryRead(head.AsSpan(0, read), sub.Count);
            if (directory is not null && directory.DirectoryBlocks * AwcContainer.OpusBlock > read)
            {
                byte[] whole = new byte[Math.Min(directory.DirectoryBlocks * AwcContainer.OpusBlock, size)];
                container.Read(offset, whole);
                directory = AwcSuperblock.TryRead(whole, sub.Count);
            }

            if (directory is null)
            {
                throw new InvalidDataException($"The superblock at {at:N0} of the stream's data has no channel markers.");
            }

            (int from, int to) = directory.Blocks(sub.Index);
            IReadOnlyList<uint> starts = directory.BlockStarts(sub.Index);
            to = Math.Min(to, size / AwcContainer.OpusBlock);
            for (int b = from; b < to; b++)
            {
                blocks.Add(new OpusSource.Block(offset + ((long)b * AwcContainer.OpusBlock), starts[b - from] / (uint)channels));
            }
        }

        // Starts that do not rise cannot be used to seek; fall back to spacing the blocks evenly.
        if (!IsAscending([.. blocks.Select(b => (uint)Math.Min(uint.MaxValue, b.Start))]))
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                blocks[i] = blocks[i] with { Start = -1 };
            }
        }

        return blocks;
    }

    private static bool IsAscending(ReadOnlySpan<uint> values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < values[i - 1])
            {
                return false;
            }
        }

        return values.Length == 0 || values[0] == 0;
    }

    /// <summary>
    /// One Opus stream (mono or stereo) in 2 KiB blocks of [u16 length][packet]. Blocks are read a
    /// run at a time as playing reaches them. The decoder runs straight through all blocks; a seek
    /// restarts it 80 ms early (as RFC 7845 advises) and drops what comes before the target.
    /// </summary>
    private sealed class OpusSource : IPcmSource
    {
        private const int MaxPacketFrames = 5760;
        private const int PreRoll = 3840;
        private const int ReadAheadBlocks = 32;

        private readonly IByteSource _container;
        private readonly List<Block> _blocks;
        private readonly float[] _decoded;
        private readonly byte[] _run = new byte[ReadAheadBlocks * AwcContainer.OpusBlock];
        private readonly IOpusDecoder _decoder;
        private int _runFirst = -1;
        private int _runCount;
        private int _block;
        private List<Range> _packets = [];
        private int _packet;
        private int _decodedFrames;
        private int _decodedAt;
        private long _discard;

        public OpusSource(IByteSource container, List<Block> blocks, int channels, long stated)
        {
            _container = container;
            _blocks = blocks;
            Channels = channels;
            _decoded = new float[MaxPacketFrames * channels];
            _decoder = OpusCodecFactory.CreateDecoder(OpusRate, channels);
            Length = stated > 0 ? stated : EstimateLength();
        }

        public readonly record struct Block(long Offset, long Start);

        public int Channels { get; }

        public int SampleRate => OpusRate;

        public long Length { get; }

        public long Position { get; private set; }

        /// <summary>Packets that failed to decode and were played as silence.</summary>
        public int Errors { get; private set; }

        public int Read(Span<float> destination)
        {
            int wanted = (int)Math.Min(destination.Length / Channels, Length - Position);
            int written = 0;
            while (written < wanted)
            {
                if (_decodedAt == _decodedFrames && !DecodeNextPacket())
                {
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
            int block = 0;
            long blockStart = 0;
            if (_blocks.Count > 0 && _blocks[0].Start >= 0)
            {
                long target = Math.Max(0, frame - PreRoll);
                int lo = 0, hi = _blocks.Count - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (_blocks[mid].Start <= target)
                    {
                        lo = mid;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                block = lo;
                blockStart = _blocks[lo].Start;
            }
            else if (_blocks.Count > 0)
            {
                block = (int)Math.Clamp(frame * _blocks.Count / Math.Max(1, Length), 0, _blocks.Count - 1);
                blockStart = frame;
            }

            _decoder.ResetState();
            _block = block;
            _packets = [];
            _packet = 0;
            _decodedAt = _decodedFrames = 0;
            _discard = frame - blockStart;
            Position = frame;
        }

        public void Dispose() => (_decoder as IDisposable)?.Dispose();

        private bool DecodeNextPacket()
        {
            while (_packet >= _packets.Count)
            {
                if (_block >= _blocks.Count)
                {
                    return false;
                }

                _packets = AwcContainer.BlockPackets(BlockBytes(_block), _block);
                _packet = 0;
                _block++;
            }

            ReadOnlySpan<byte> packet = BlockBytes(_block - 1)[_packets[_packet++]];
            try
            {
                _decodedFrames = _decoder.Decode(packet, _decoded, MaxPacketFrames, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A packet the decoder rejects plays as silence of its length, so timing holds.
                Errors++;
                _decodedFrames = Math.Min(MaxPacketFrames, OggOpusWriter.PacketSamples(packet));
                Array.Clear(_decoded, 0, _decodedFrames * Channels);
            }

            _decodedAt = 0;
            return _decodedFrames > 0 || DecodeNextPacket();
        }

        /// <summary>The bytes of a block, reading it and the blocks after it that follow on in the file.</summary>
        private ReadOnlySpan<byte> BlockBytes(int block)
        {
            if (block < _runFirst || block >= _runFirst + _runCount)
            {
                int count = 1;
                while (count < ReadAheadBlocks && block + count < _blocks.Count
                    && _blocks[block + count].Offset == _blocks[block].Offset + ((long)count * AwcContainer.OpusBlock))
                {
                    count++;
                }

                int bytes = (int)Math.Min(count * AwcContainer.OpusBlock, Math.Max(0, _container.Length - _blocks[block].Offset));
                int read = _container.Read(_blocks[block].Offset, _run.AsSpan(0, bytes));
                _run.AsSpan(read, (count * AwcContainer.OpusBlock) - read).Clear();
                _runFirst = block;
                _runCount = count;
            }

            return _run.AsSpan((block - _runFirst) * AwcContainer.OpusBlock, AwcContainer.OpusBlock);
        }

        private long EstimateLength()
        {
            if (_blocks.Count == 0)
            {
                return 0;
            }

            long frames = Math.Max(0, _blocks[^1].Start);
            foreach (Range packet in AwcContainer.BlockPackets(BlockBytes(_blocks.Count - 1)))
            {
                frames += OggOpusWriter.PacketSamples(BlockBytes(_blocks.Count - 1)[packet]);
            }

            return frames;
        }
    }

    /// <summary>PCM16 or PCM float as stored, read whole when opened.</summary>
    private sealed class RawPcmSource : IPcmSource
    {
        private readonly float[] _samples;

        public RawPcmSource(IByteSource container, AwcChunk data, AwcFormat format)
        {
            Channels = Math.Max(1, format.Channels);
            SampleRate = format.SampleRate > 0 ? format.SampleRate : OpusRate;
            byte[] bytes = new byte[data.Size];
            container.Read(data.Offset, bytes);
            int bytesPerSample = format.Codec == 0 ? 2 : 4;
            int count = bytes.Length / bytesPerSample / Channels * Channels;
            _samples = new float[count];
            for (int i = 0; i < count; i++)
            {
                _samples[i] = format.Codec == 0
                    ? BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2)) / 32768f
                    : Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4)), -1f, 1f);
            }

            long frames = count / Channels;
            Length = format.Samples > 0 ? Math.Min(format.Samples, frames) : frames;
        }

        public int Channels { get; }

        public int SampleRate { get; }

        public long Length { get; }

        public long Position { get; private set; }

        public int Read(Span<float> destination)
        {
            int frames = (int)Math.Min(destination.Length / Channels, Length - Position);
            _samples.AsSpan((int)(Position * Channels), frames * Channels).CopyTo(destination);
            Position += frames;
            return frames;
        }

        public void Seek(long frame) => Position = Math.Clamp(frame, 0, Length);

        public void Dispose()
        {
        }
    }

    /// <summary>Several sources played together, their channels side by side; a shorter one is padded with silence.</summary>
    private sealed class InterleavedSource : IPcmSource
    {
        private readonly IPcmSource[] _parts;
        private float[] _buffer = [];

        public InterleavedSource(IPcmSource[] parts)
        {
            _parts = parts;
            Channels = parts.Sum(p => p.Channels);
            Length = parts.Max(p => p.Length);
        }

        public int Channels { get; }

        public int SampleRate => _parts[0].SampleRate;

        public long Length { get; }

        public long Position { get; private set; }

        public int Read(Span<float> destination)
        {
            int frames = (int)Math.Min(destination.Length / Channels, Length - Position);
            if (frames == 0)
            {
                return 0;
            }

            int channel = 0;
            foreach (IPcmSource part in _parts)
            {
                int width = part.Channels;
                if (_buffer.Length < frames * width)
                {
                    _buffer = new float[frames * width];
                }

                int got = 0;
                while (got < frames)
                {
                    int n = part.Read(_buffer.AsSpan(got * width, (frames - got) * width));
                    if (n == 0)
                    {
                        break;
                    }

                    got += n;
                }

                _buffer.AsSpan(got * width, (frames - got) * width).Clear();
                for (int f = 0; f < frames; f++)
                {
                    _buffer.AsSpan(f * width, width).CopyTo(destination[((f * Channels) + channel)..]);
                }

                channel += width;
            }

            Position += frames;
            return frames;
        }

        public void Seek(long frame)
        {
            Position = Math.Clamp(frame, 0, Length);
            foreach (IPcmSource part in _parts)
            {
                part.Seek(Math.Min(Position, part.Length));
            }
        }

        public void Dispose()
        {
            foreach (IPcmSource part in _parts)
            {
                part.Dispose();
            }
        }
    }
}
