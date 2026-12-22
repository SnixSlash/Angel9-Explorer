// The header walk and the Opus packet layout (2 KiB blocks of [u16 length][packet], and
// "superblocks" for multi-stream data) are ported from OpenRPF9's AwcTools.cs (MIT, see
// THIRD-PARTY-NOTICES.md). The marker layout follows GTA-VI-RadioSimulator's Awc.cs (MIT).

using System.Buffers.Binary;
using Angel9.Core.IO;

namespace Angel9.Formats.Media;

/// <summary>One chunk of an AWC stream: its type, and where it is relative to the container's start.</summary>
public readonly record struct AwcChunk(byte Type, int Offset, int Size);

/// <summary>What the format chunk says about a stream.</summary>
/// <param name="Samples">Samples of one channel (frames).</param>
/// <param name="Codec">11 is Opus; others reported: 0 PCM16, 1 ADPCM, 2 PCM32F, 5 XMA2.</param>
public readonly record struct AwcFormat(uint Samples, int SampleRate, int Codec, int Channels)
{
    /// <summary>
    /// How long the stream plays. Opus runs at 48 kHz and its sample counts are at that rate; the
    /// sample rate field is then the source's rate (32 kHz for most speech), as in an Ogg Opus header.
    /// Checked on real speech: 136 packets of 20 ms for 128,640 samples at a stated 32 kHz.
    /// </summary>
    public TimeSpan Duration => Codec == AwcContainer.OpusCodec ? TimeSpan.FromSeconds(Samples / 48000.0)
        : SampleRate > 0 ? TimeSpan.FromSeconds(Samples / (double)SampleRate) : TimeSpan.Zero;

    public string CodecName => Codec switch
    {
        0 => "PCM 16-bit",
        1 => "ADPCM",
        2 => "PCM float",
        5 => "XMA2",
        11 => "Opus",
        _ => $"codec {Codec}",
    };
}

/// <summary>
/// Where a channel of a multi-channel stream keeps its data: substream <paramref name="Index"/>
/// of <paramref name="Count"/> in the parent's data chunk, which is cut into superblocks.
/// </summary>
/// <param name="ParentId">The id of the stream whose data and 0x48 chunk hold this channel.</param>
public readonly record struct AwcSubstream(AwcChunk Data, int Index, int Count, int SuperblockSize, uint ParentId = 0);

/// <summary>A marker (event) of a stream: a type hash, a value, and the sample it is at.</summary>
/// <param name="Value">A float for some types (TRACKID: the track number), a hash for others.</param>
public readonly record struct AwcMarker(uint Type, uint Value, uint Sample, uint Flags)
{
    public float FloatValue => BitConverter.UInt32BitsToSingle(Value);
}

/// <summary>One stream of an AWC container: a sound, or one channel of a multi-channel sound.</summary>
/// <param name="Id">A 29-bit hash of the stream's name.</param>
/// <param name="Substream">Set for a channel whose data lies in a multi-channel stream's superblocks.</param>
public sealed record AwcStream(uint Id, IReadOnlyList<AwcChunk> Chunks, AwcFormat? Format, AwcSubstream? Substream = null)
{
    /// <summary>The audio data chunk, if the stream has one.</summary>
    public AwcChunk? Data => Find(AwcContainer.DataChunk);

    /// <summary>True for a multi-channel stream: its channels follow as rows of their own.</summary>
    public bool IsMultiChannel => Find(AwcContainer.StreamFormatChunk) is not null;

    /// <summary>True if the stream holds Opus audio of its own or as a channel.</summary>
    public bool HasOpus => Format is { Codec: AwcContainer.OpusCodec } && (Substream is not null || (Data is not null && !IsMultiChannel));

    /// <summary>The first chunk of <paramref name="type"/>, if any.</summary>
    public AwcChunk? Find(byte type)
    {
        foreach (AwcChunk chunk in Chunks)
        {
            if (chunk.Type == type)
            {
                return chunk;
            }
        }

        return null;
    }
}

/// <summary>
/// An AWC audio container ("ADAT"): a table of streams, each a list of typed chunks. Checked
/// on a real install: the format chunk is type 0x76 (32 bytes: samples of all channels at +0 and of one at +12, sample rate as
/// u16 at +8, codec at +28, channels at +29), the data chunk type 0x55. The game's 1.6 million
/// streams are Opus, apart from 1,818 XMA2, 227 PCM float and 19 PCM16 ones.
/// </summary>
public sealed class AwcContainer
{
    public const byte DataChunk = 0x55;
    public const byte FormatChunk = 0x76;

    /// <summary>
    /// A multi-channel stream's format: u32 superblock count, u32 superblock size (0x80000 seen),
    /// u32 channel count, then 16 bytes per channel: id, samples (of all its channels), headroom
    /// (i16), sample rate (u16), codec (u8), channels (u8), and two more bytes. Each channel also
    /// has a row in the stream table.
    /// </summary>
    public const byte StreamFormatChunk = 0x48;

    /// <summary>
    /// Per 2 KiB data block, the sample (of all channels) it starts at. Checked on the game:
    /// 0, 23040, 48000… for a stream of three blocks.
    /// </summary>
    public const byte SeekTableChunk = 0xA3;

    /// <summary>Markers: 16-byte records of a u32 type hash, a u32 value, a u32 sample and u32 flags.</summary>
    public const byte MarkersChunk = 0xBD;

    public const int OpusCodec = 11;

    /// <summary>Opus data is laid out in blocks of this many bytes.</summary>
    public const int OpusBlock = 2048;

    /// <summary>Chunks up to this size are kept with the header when reading from a byte source.</summary>
    public const int SmallChunk = 1 << 20;

    private static readonly byte[] SmallTypes = [FormatChunk, StreamFormatChunk, SeekTableChunk, MarkersChunk];

    private readonly Dictionary<int, ReadOnlyMemory<byte>> _small;

    private AwcContainer(uint flags, IReadOnlyList<AwcStream> streams, Dictionary<int, ReadOnlyMemory<byte>> small)
    {
        Flags = flags;
        Streams = streams;
        _small = small;
    }

    public uint Flags { get; }

    public IReadOnlyList<AwcStream> Streams { get; }

    /// <summary>Reads the stream table, or returns null if <paramref name="data"/> is not an AWC container.</summary>
    public static AwcContainer? TryRead(ReadOnlySpan<byte> data)
    {
        if (!TryReadTable(data, out uint flags, out List<AwcStream>? streams))
        {
            return null;
        }

        var small = new Dictionary<int, ReadOnlyMemory<byte>>();
        foreach (AwcChunk chunk in SmallChunks(streams!))
        {
            if ((long)chunk.Offset + chunk.Size <= data.Length)
            {
                small[chunk.Offset] = data.Slice(chunk.Offset, chunk.Size).ToArray();
            }
        }

        return Finish(flags, streams!, small);
    }

    /// <summary>
    /// Reads the stream table and the small chunks (formats, multi-channel tables, seek tables,
    /// markers) from <paramref name="container"/>, without reading the audio data. Returns null if
    /// it is not an AWC container.
    /// </summary>
    /// <param name="chunkTypes">Which small chunks to read; null for all four kinds. Reading formats is what
    /// takes time over many containers (the game has 1.6 million).</param>
    public static AwcContainer? TryRead(IByteSource container, IReadOnlyCollection<byte>? chunkTypes = null)
    {
        Span<byte> head = stackalloc byte[16];
        if (container.Read(0, head) < 16 || !head.StartsWith("ADAT"u8))
        {
            return null;
        }

        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        if (headerLength < 16 || headerLength > Math.Min(container.Length, 16 << 20))
        {
            return null;
        }

        byte[] header = new byte[headerLength];
        container.Read(0, header);
        if (!TryReadTable(header, out uint flags, out List<AwcStream>? streams))
        {
            return null;
        }

        var small = new Dictionary<int, ReadOnlyMemory<byte>>();
        foreach (AwcChunk chunk in SmallChunks(streams!))
        {
            if ((long)chunk.Offset + chunk.Size <= container.Length && (chunkTypes is null || chunkTypes.Contains(chunk.Type)))
            {
                byte[] bytes = new byte[chunk.Size];
                container.Read(chunk.Offset, bytes);
                small[chunk.Offset] = bytes;
            }
        }

        return Finish(flags, streams!, small);
    }

    /// <summary>The bytes of a small chunk (format, multi-channel table, seek table or markers), if it was read.</summary>
    public ReadOnlyMemory<byte>? ChunkBytes(AwcChunk chunk) => _small.TryGetValue(chunk.Offset, out ReadOnlyMemory<byte> bytes) && bytes.Length == chunk.Size ? bytes : null;

    /// <summary>The stream whose superblocks hold a channel, or the stream itself.</summary>
    public AwcStream ParentOf(AwcStream stream) =>
        stream.Substream is { } sub ? Streams.FirstOrDefault(s => s.IsMultiChannel && s.Data == sub.Data) ?? stream : stream;

    /// <summary>The channel rows of a multi-channel stream, in its table's order.</summary>
    public IReadOnlyList<AwcStream> ChannelsOf(AwcStream parent) =>
        parent.IsMultiChannel && parent.Data is { } data
            ? [.. Streams.Where(s => s.Substream is { } sub && sub.Data == data).OrderBy(s => s.Substream!.Value.Index)]
            : [];

    /// <summary>A stream's markers (chunk 0xBD), in stored order.</summary>
    public IReadOnlyList<AwcMarker> Markers(AwcStream stream)
    {
        var markers = new List<AwcMarker>();
        foreach (AwcChunk chunk in stream.Chunks)
        {
            if (chunk.Type == MarkersChunk && ChunkBytes(chunk) is { } bytes)
            {
                markers.AddRange(ReadMarkers(bytes.Span));
            }
        }

        return markers;
    }

    /// <summary>The markers in the bytes of a 0xBD chunk.</summary>
    public static List<AwcMarker> ReadMarkers(ReadOnlySpan<byte> span)
    {
        var markers = new List<AwcMarker>(span.Length / 16);
        for (int at = 0; at + 16 <= span.Length; at += 16)
        {
            markers.Add(new AwcMarker(
                BinaryPrimitives.ReadUInt32LittleEndian(span[at..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 4)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 8)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 12)..])));
        }

        return markers;
    }

    /// <summary>The sample each 2 KiB data block starts at (chunk 0xA3), or null if the stream has none.</summary>
    public uint[]? SeekTable(AwcStream stream)
    {
        if (stream.Find(SeekTableChunk) is not { } chunk || ChunkBytes(chunk) is not { } bytes)
        {
            return null;
        }

        uint[] table = new uint[bytes.Length / 4];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Span[(i * 4)..]);
        }

        return table;
    }

    private static IEnumerable<AwcChunk> SmallChunks(List<AwcStream> streams) =>
        streams.SelectMany(s => s.Chunks).Where(c => c.Size <= SmallChunk && SmallTypes.Contains(c.Type)).Distinct();

    private static bool TryReadTable(ReadOnlySpan<byte> data, out uint flags, out List<AwcStream>? streams)
    {
        flags = 0;
        streams = null;
        if (data.Length < 16 || !data.StartsWith("ADAT"u8))
        {
            return false;
        }

        flags = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (count is 0 or > 100_000 || headerLength < 16 || headerLength > data.Length)
        {
            return false;
        }

        int position = 16 + ((flags & 0x0040_0000) != 0 ? 4 : 0);
        if ((flags & 0x0001_0000) != 0)
        {
            position += (int)count * 2;
        }

        if ((flags & 0x0020_0000) != 0)
        {
            position += ((int)count + 1) * 4;
        }

        int table = position;
        int chunk = table + ((int)count * 4);
        if (chunk > headerLength)
        {
            return false;
        }

        streams = new List<AwcStream>((int)count);
        for (int i = 0; i < count; i++)
        {
            uint info = BinaryPrimitives.ReadUInt32LittleEndian(data[(table + (i * 4))..]);
            int chunks = (int)(info >> 29);
            if (chunk + (chunks * 8) > headerLength)
            {
                return false;
            }

            var list = new List<AwcChunk>(chunks);
            for (int c = 0; c < chunks; c++, chunk += 8)
            {
                ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(data[chunk..]);
                list.Add(new AwcChunk((byte)(raw >> 56), (int)(raw & 0x0FFF_FFFF), (int)((raw >> 28) & 0x0FFF_FFFF)));
            }

            streams.Add(new AwcStream(info & 0x1FFF_FFFF, list, null));
        }

        return true;
    }

    private static AwcContainer Finish(uint flags, List<AwcStream> streams, Dictionary<int, ReadOnlyMemory<byte>> small)
    {
        for (int i = 0; i < streams.Count; i++)
        {
            if (streams[i].Find(FormatChunk) is { Size: >= 32 } chunk && small.TryGetValue(chunk.Offset, out ReadOnlyMemory<byte> bytes))
            {
                ReadOnlySpan<byte> f = bytes.Span;
                // +0 counts the samples of all channels together, +12 those of one channel.
                streams[i] = streams[i] with { Format = new AwcFormat(BinaryPrimitives.ReadUInt32LittleEndian(f[12..]), BinaryPrimitives.ReadUInt16LittleEndian(f[8..]), f[28], f[29]) };
            }
        }

        LinkChannels(streams, small);
        return new AwcContainer(flags, streams, small);
    }

    /// <summary>Gives each channel of a multi-channel stream its format and where its data lies.</summary>
    private static void LinkChannels(List<AwcStream> streams, Dictionary<int, ReadOnlyMemory<byte>> small)
    {
        foreach (AwcStream parent in streams.ToArray())
        {
            if (parent.Find(StreamFormatChunk) is not { Size: >= 12 } table
                || parent.Data is not { } payload
                || !small.TryGetValue(table.Offset, out ReadOnlyMemory<byte> bytes))
            {
                continue;
            }

            ReadOnlySpan<byte> f = bytes.Span;
            int superblockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(f[4..]);
            int channels = (int)BinaryPrimitives.ReadUInt32LittleEndian(f[8..]);
            if (channels is < 1 or > 64 || superblockSize < OpusBlock || 12 + (channels * 16) > f.Length)
            {
                continue;
            }

            for (int c = 0; c < channels; c++)
            {
                ReadOnlySpan<byte> entry = f.Slice(12 + (c * 16), 16);
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(entry) & 0x1FFF_FFFF;
                // +13 is the channel count (1 or 2; 2,488 of the game's 3,116 rows are stereo,
                // and their packets say so), and the samples at +4 count every channel.
                int rowChannels = entry[13] is 1 or 2 ? entry[13] : 1;
                var format = new AwcFormat(BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) / (uint)rowChannels, BinaryPrimitives.ReadUInt16LittleEndian(entry[10..]), entry[12], rowChannels);
                var substream = new AwcSubstream(payload, c, channels, superblockSize, parent.Id);
                int row = streams.FindIndex(s => s.Id == id && s.Substream is null && !s.IsMultiChannel);
                if (row >= 0)
                {
                    streams[row] = streams[row] with { Format = format, Substream = substream };
                }
                else
                {
                    streams.Add(new AwcStream(id, [], format, substream));
                }
            }
        }
    }

    /// <summary>The Opus packets of a stream or channel, or null if it holds none.</summary>
    /// <param name="container">The whole container, as <see cref="TryRead(ReadOnlySpan{byte})"/> was given it.</param>
    /// <exception cref="InvalidDataException">The data is not laid out as expected.</exception>
    public static List<byte[]>? Packets(ReadOnlySpan<byte> container, AwcStream stream)
    {
        if (!stream.HasOpus)
        {
            return null;
        }

        if (stream.Substream is { } sub)
        {
            return SubstreamPackets(container.Slice(sub.Data.Offset, sub.Data.Size), sub);
        }

        AwcChunk data = stream.Data!.Value;
        return OpusPackets(container.Slice(data.Offset, data.Size));
    }

    /// <summary>The Opus packets of a stream or channel, reading only its data chunk; null if it holds none.</summary>
    /// <exception cref="InvalidDataException">The data is not laid out as expected.</exception>
    public static List<byte[]>? Packets(IByteSource container, AwcStream stream)
    {
        if (!stream.HasOpus)
        {
            return null;
        }

        AwcChunk data = stream.Substream is { } sub ? sub.Data : stream.Data!.Value;
        byte[] bytes = new byte[data.Size];
        if (container.Read(data.Offset, bytes) < bytes.Length)
        {
            throw new InvalidDataException("The stream's data runs past the end of the container.");
        }

        return stream.Substream is { } channel ? SubstreamPackets(bytes, channel) : OpusPackets(bytes);
    }

    /// <summary>
    /// A channel's packets from superblocks: each starts with a directory (per channel a
    /// 0xFFFFFFFF marker and a u32 block count in 24 bytes, then a u32 per block), padded to
    /// 2 KiB; then each channel's 2 KiB blocks in channel order.
    /// </summary>
    private static List<byte[]> SubstreamPackets(ReadOnlySpan<byte> data, AwcSubstream sub)
    {
        var packets = new List<byte[]>();
        for (int start = 0; start < data.Length; start += sub.SuperblockSize)
        {
            ReadOnlySpan<byte> block = data.Slice(start, Math.Min(sub.SuperblockSize, data.Length - start));
            if (AwcSuperblock.TryRead(block, sub.Count) is not { } directory)
            {
                throw new InvalidDataException($"Superblock at {start:N0} has no channel markers.");
            }

            (int from, int to) = directory.Blocks(sub.Index);
            to = Math.Min(to, block.Length / OpusBlock);
            if (from < to)
            {
                packets.AddRange(OpusPackets(block[(from * OpusBlock)..(to * OpusBlock)]));
            }
        }

        return packets;
    }

    /// <summary>The Opus packets of a stream's data: 2 KiB blocks of [u16 length][packet], zero-padded.</summary>
    /// <exception cref="InvalidDataException">The data is not laid out that way.</exception>
    public static List<byte[]> OpusPackets(ReadOnlySpan<byte> data)
    {
        var packets = new List<byte[]>();
        for (int block = 0; block < data.Length; block += OpusBlock)
        {
            ReadOnlySpan<byte> span = data.Slice(block, Math.Min(OpusBlock, data.Length - block));
            foreach (Range packet in BlockPackets(span, block / OpusBlock))
            {
                packets.Add(span[packet].ToArray());
            }
        }

        return packets;
    }

    /// <summary>Where the packets of one 2 KiB block lie in it.</summary>
    /// <exception cref="InvalidDataException">The block is not laid out as [u16 length][packet], zero-padded.</exception>
    public static List<Range> BlockPackets(ReadOnlySpan<byte> block, int blockNumber = 0)
    {
        var packets = new List<Range>(24);
        int p = 0;
        while (p + 2 <= block.Length)
        {
            int length = block[p] | (block[p + 1] << 8);
            if (length == 0)
            {
                break;
            }

            if (length > 1275 || p + 2 + length > block.Length)
            {
                throw new InvalidDataException($"An Opus packet length of {length} at block {blockNumber} does not fit.");
            }

            packets.Add((p + 2)..(p + 2 + length));
            p += 2 + length;
        }

        if (block[p..].IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException($"Block {blockNumber} has data after its last packet.");
        }

        return packets;
    }
}

/// <summary>
/// The directory at the start of a superblock of a multi-channel stream. Per channel 24 bytes:
/// a 0xFFFFFFFF marker, the channel's block count, a skip count, a sample count (both of all its
/// channels), and two zero words; then, per channel, a u32 per block giving the sample (of all its
/// channels, from the stream's start) the block starts at; padded to 2 KiB. Then each channel's
/// 2 KiB blocks, in channel order. Checked on the game: a channel's packets run on as one Opus
/// stream from superblock to superblock (decoding straight through joins them seamlessly, and
/// resetting the decoder at each superblock does not).
/// </summary>
public sealed class AwcSuperblock
{
    private readonly int[] _counts;
    private readonly int[] _firstBlock;
    private readonly uint[][] _starts;

    private AwcSuperblock(int[] counts, int[] firstBlock, uint[][] starts, int directoryBlocks)
    {
        _counts = counts;
        _firstBlock = firstBlock;
        _starts = starts;
        DirectoryBlocks = directoryBlocks;
    }

    /// <summary>2 KiB blocks the directory takes.</summary>
    public int DirectoryBlocks { get; }

    /// <summary>Bytes needed to read the directory of a superblock of <paramref name="channels"/> with <paramref name="totalBlocks"/> blocks in all.</summary>
    public static int DirectoryBytes(int channels, int totalBlocks) => Math.Max(1, ((channels * 24) + (totalBlocks * 4) + AwcContainer.OpusBlock - 1) / AwcContainer.OpusBlock) * AwcContainer.OpusBlock;

    /// <summary>Reads a directory, or returns null if the markers are missing or it does not fit.</summary>
    public static AwcSuperblock? TryRead(ReadOnlySpan<byte> data, int channels)
    {
        if (channels < 1 || data.Length < channels * 24)
        {
            return null;
        }

        int[] counts = new int[channels];
        int total = 0;
        for (int c = 0; c < channels; c++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[(c * 24)..]) != 0xFFFF_FFFF)
            {
                return null;
            }

            counts[c] = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[((c * 24) + 4)..]);
            if (counts[c] is < 0 or > 1 << 16)
            {
                return null;
            }

            total += counts[c];
        }

        int directory = DirectoryBytes(channels, total) / AwcContainer.OpusBlock;
        int[] first = new int[channels];
        uint[][] starts = new uint[channels][];
        int table = channels * 24;
        int block = directory;
        for (int c = 0; c < channels; c++)
        {
            first[c] = block;
            block += counts[c];
            starts[c] = new uint[counts[c]];
            for (int i = 0; i < counts[c]; i++, table += 4)
            {
                starts[c][i] = table + 4 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data[table..]) : 0;
            }
        }

        return new AwcSuperblock(counts, first, starts, directory);
    }

    /// <summary>The blocks (in 2 KiB units from the superblock's start) channel <paramref name="channel"/> takes.</summary>
    public (int From, int To) Blocks(int channel) => (_firstBlock[channel], _firstBlock[channel] + _counts[channel]);

    /// <summary>The sample (of all the channel's channels, from the stream's start) each of a channel's blocks starts at.</summary>
    public IReadOnlyList<uint> BlockStarts(int channel) => _starts[channel];
}
