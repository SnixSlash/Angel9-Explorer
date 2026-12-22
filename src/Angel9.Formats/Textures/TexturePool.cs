// The RDS5/ETPF layout follows OpenRPF9's TtpfReader (MIT, see THIRD-PARTY-NOTICES.md),
// cross-checked against what rpf9-explorer and PercyStar report, and checked against the full
// game. How arrays and cubes are laid out was worked out here (docs/format-notes.md).

using System.Buffers.Binary;
using Angel9.Core.Compression;
using Angel9.Core.IO;
using Angel9.Formats.Imaging;

namespace Angel9.Formats.Textures;

/// <summary>Codecs a texture pool chunk can use.</summary>
public enum PoolCodec
{
    Stored = 0,

    /// <summary>1–7: Xbox BCPack for BC1 to BC7 (decoded for BC1, BC3, BC4, BC5 and BC7; BC6H only in part).</summary>
    BcPack1 = 1,
    BcPack7 = 7,
    Zlib = 8,
}

/// <summary>One stretch of a pool's virtual space and where its bytes are stored.</summary>
public readonly record struct PoolChunk(long FileOffset, long StoredLength, long VirtualOffset, long VirtualLength, int Codec);

/// <summary>
/// A <c>.ttpf</c> texture pool: an "RDS5" chunk table mapping a virtual address space onto
/// stored chunks, then an "ETPF" table of 16-byte texture records whose pixels live, tiled,
/// in that virtual space. Reads only what it needs, so pools of any size cost little memory.
/// </summary>
/// <remarks>
/// RDS5: "RDS5", u32 entry count N, u64 virtual size (low 40 bits), u32, u32, then N-1 u64
/// entries: bits 0–25 file offset / 256, 26–29 codec, 30–51 virtual offset / 4096, 52–63
/// trailing padding. Chunk i runs from entry i to entry i+1. ETPF, at the next 256-byte
/// boundary: "ETPF", u32 version (634), u32 count, u32 area size, then the records and,
/// after them, a u64 asset key per texture. Record: u0 = width-1 (14 bits), height-1
/// (14 bits), tail mips (4 bits); u1 = streamed mips (3 bits), DXGI format (7 bits),
/// depth-1 (11 bits), dimension (2 bits), mode (9 bits); u2 bits 0–20 = base page (×4096).
/// </remarks>
public sealed class TexturePool : ITextureSource
{
    public const uint ExpectedVersion = 634;
    private const int RecordBytes = 16;
    private const int CachedChunks = 4;
    private const uint UnmappedPage = 0x1FFFFF;

    private readonly IByteSource _file;
    private readonly PoolChunk[] _chunks;
    private readonly Lock _gate = new();
    private readonly LinkedList<(int Index, byte[] Data)> _cache = [];

    private TexturePool(IByteSource file, PoolChunk[] chunks, long virtualSize, uint version, IReadOnlyList<TextureInfo> textures, IReadOnlyList<string> notes)
    {
        _file = file;
        _chunks = chunks;
        VirtualSize = virtualSize;
        Version = version;
        Textures = textures;
        Notes = notes;
    }

    public IReadOnlyList<TextureInfo> Textures { get; }

    public IReadOnlyList<PoolChunk> Chunks => _chunks;

    public long VirtualSize { get; }

    public uint Version { get; }

    /// <summary>Anything odd about the file that did not stop it being read.</summary>
    public IReadOnlyList<string> Notes { get; }

    public static bool HasMagic(ReadOnlySpan<byte> head) => head.StartsWith("RDS5"u8);

    /// <exception cref="InvalidDataException">Not a readable texture pool.</exception>
    public static TexturePool Open(IByteSource file)
    {
        var notes = new List<string>();
        Span<byte> head = stackalloc byte[24];
        if (file.Read(0, head) < 24 || !HasMagic(head))
        {
            throw new InvalidDataException(head.IndexOfAnyExcept((byte)0) < 0
                ? "The pool's header is all zeros: that part of the file has not been downloaded yet, and without it the textures cannot be found."
                : "Not a texture pool: no RDS5 header.");
        }

        uint entries = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        long virtualSize = (long)(BinaryPrimitives.ReadUInt64LittleEndian(head[8..]) & 0xFF_FFFF_FFFF);
        if (entries is < 3 or > 1_000_002)
        {
            throw new InvalidDataException($"An RDS5 table of {entries} entries is out of range.");
        }

        long tableEnd = 24 + ((long)(entries - 1) * 8);
        if (tableEnd > file.Length)
        {
            throw new InvalidDataException("The RDS5 chunk table runs past the end of the file.");
        }

        byte[] table = new byte[tableEnd - 24];
        file.Read(24, table);
        PoolChunk[] chunks = ReadChunks(table, file.Length, virtualSize, notes);

        long etpf = FindEtpf(file, tableEnd, BinaryPrimitives.ReadUInt32LittleEndian(head[16..]));
        Span<byte> etpfHead = stackalloc byte[16];
        file.Read(etpf, etpfHead);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(etpfHead[4..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(etpfHead[8..]);
        uint area = BinaryPrimitives.ReadUInt32LittleEndian(etpfHead[12..]);
        if (version != ExpectedVersion)
        {
            notes.Add($"ETPF version {version}; only {ExpectedVersion} has been described.");
        }

        if (count is < 1 or > 250_000 || area < count * RecordBytes || etpf + 16 + ((long)count * RecordBytes) > file.Length)
        {
            throw new InvalidDataException($"The ETPF table ({count} textures, {area} bytes) does not fit the file.");
        }

        byte[] records = new byte[count * RecordBytes];
        file.Read(etpf + 16, records);
        byte[] keys = new byte[count * 8];
        bool haveKeys = file.Read(etpf + 16 + records.Length, keys) == keys.Length;
        TextureInfo[] textures = ReadRecords(records, haveKeys ? keys : null, virtualSize);
        return new TexturePool(file, chunks, virtualSize, version, textures, notes);
    }

    public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules)
    {
        if (texture.Problem is { } problem)
        {
            throw new NotSupportedException(problem);
        }

        TextureLayout layout = TextureDictionary.Layout(texture, rules);
        if (texture.Shape == TextureShape.Volume)
        {
            // One allocation holds every slice; volumes are small, so read it whole.
            byte[] volume = ReadVirtual(texture.DataOffset, checked((int)layout.SliceBytes));
            return layout.Detile(volume, mip, slice);
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slice, texture.Slices);
        if (texture.Shape == TextureShape.Cube)
        {
            // The full cube comes last, after its smaller copies, face after face (see CubeFacesOffset).
            (long levelOffset, long levelLength) = layout.LevelRange(mip);
            long face = texture.DataOffset + CubeFacesOffset(texture, rules) + (slice * layout.SliceBytes);
            return layout.Detile(ReadVirtual(face + levelOffset, checked((int)levelLength)), mip, 0, levelOffset);
        }

        // Arrays in pools go level by level: each block of the one-slice layout (the tail tile,
        // then each larger level) is stored for every slice before the next block. A block's
        // offset in one slice is the size of the blocks before it, so its start for all slices
        // is that offset times the slice count. Checked on real pools: each slice's mip 0 halved
        // matches its stored mip 1.
        (long offset, long length) = layout.LevelRange(mip);
        byte[] data = ReadVirtual(texture.DataOffset + (offset * texture.Slices) + (slice * length), checked((int)length));
        return layout.Detile(data, mip, 0, offset);
    }

    /// <summary>
    /// Where a pool cube's full-size faces start in its allocation. A cube is stored as a chain
    /// of copies, smallest first: one at the size of its mip tail, then one more for each
    /// streamed mip, each twice as large with one more level. Every copy holds its faces one
    /// after another, each face laid out as a one-slice texture, and a copy whose faces' top
    /// level is 16 KiB or more is padded to a whole number of 64 KiB. The full cube is the last
    /// copy. Worked out on the full game: the predicted copies fill each cube's allocation, the
    /// faces' levels agree with each other, and neighbouring faces meet at their edges.
    /// </summary>
    internal static long CubeFacesOffset(TextureInfo texture, TilingRules rules)
    {
        int streamed = Math.Clamp(texture.StreamedMips, 0, texture.MipCount - 1);
        int tail = texture.MipCount - streamed;
        long offset = 0;
        for (int copy = 0; copy < streamed; copy++)
        {
            int width = Math.Max(1, texture.Width >> (streamed - copy));
            int height = Math.Max(1, texture.Height >> (streamed - copy));
            TextureLayout layout = TextureLayout.Compute(texture.Format, width, height, tail + copy, texture.TileBytes, rules: rules);
            long size = texture.Depth * layout.SliceBytes;
            long top = (long)texture.Format.ElementsAcross(width) * texture.Format.ElementsAcross(height) * texture.Format.ElementBytes;
            if (top >= CubePaddingThreshold)
            {
                size = (size + TextureLayout.LargeTile - 1) / TextureLayout.LargeTile * TextureLayout.LargeTile;
            }

            offset += size;
        }

        return offset;
    }

    private const long CubePaddingThreshold = 16 * 1024;

    /// <summary>Reads bytes from the pool's virtual space, decoding the chunks that hold them.</summary>
    /// <exception cref="InvalidDataException">A byte is not mapped, or a chunk is damaged.</exception>
    /// <exception cref="NotSupportedException">A chunk uses BC6H BCPack, whose blocks cannot be rebuilt yet.</exception>
    public byte[] ReadVirtual(long offset, int length)
    {
        byte[] output = new byte[length];
        long end = offset + length;
        long covered = offset;
        int first = FirstChunkEndingAfter(offset);
        for (int i = first; i < _chunks.Length && _chunks[i].VirtualOffset < end; i++)
        {
            PoolChunk chunk = _chunks[i];
            if (chunk.VirtualOffset > covered)
            {
                break; // a hole
            }

            byte[] data = Decode(i);
            long from = Math.Max(offset, chunk.VirtualOffset);
            long to = Math.Min(end, chunk.VirtualOffset + data.Length);
            data.AsSpan((int)(from - chunk.VirtualOffset), (int)(to - from)).CopyTo(output.AsSpan((int)(from - offset)));
            covered = Math.Max(covered, to);
        }

        if (covered < end)
        {
            throw new InvalidDataException($"Bytes 0x{covered:X} to 0x{end:X} of the pool are not in its chunk table.");
        }

        return output;
    }

    private static PoolChunk[] ReadChunks(byte[] table, long fileLength, long virtualSize, List<string> notes)
    {
        int count = table.Length / 8;
        var chunks = new List<PoolChunk>(count);
        for (int i = 0; i + 1 < count; i++)
        {
            ulong entry = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(i * 8));
            ulong next = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan((i + 1) * 8));
            long start = (long)(entry & 0x3FF_FFFF) * 256;
            long stop = (long)(next & 0x3FF_FFFF) * 256;
            long virtualStart = (long)((entry >> 30) & 0x3F_FFFF) * 4096;
            long virtualStop = (long)((next >> 30) & 0x3F_FFFF) * 4096;
            long stored = stop - start - (long)(entry >> 52);
            if (stored < 1 || virtualStop <= virtualStart)
            {
                continue;
            }

            // Chunks past the end of a short file are kept, so reading them can say why they fail.
            chunks.Add(new PoolChunk(start, stored, virtualStart, virtualStop - virtualStart, (int)((entry >> 26) & 0xF)));
        }

        ulong sentinel = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan((count - 1) * 8));
        long expected = (long)(sentinel & 0x3FF_FFFF) * 256;
        if (expected > fileLength)
        {
            notes.Add($"The file is {fileLength:N0} bytes, but its chunk table goes on to {expected:N0}: it looks incomplete, "
                + $"so the textures in the missing {100.0 * (expected - fileLength) / expected:0}% cannot be shown.");
        }
        else if (expected != fileLength)
        {
            notes.Add($"The chunk table ends at {expected:N0} bytes; the file goes on to {fileLength:N0}.");
        }

        if ((long)((sentinel >> 30) & 0x3F_FFFF) * 4096 != virtualSize)
        {
            notes.Add("The chunk table and the header disagree about the virtual size.");
        }

        if (chunks.Count == 0)
        {
            throw new InvalidDataException("The RDS5 chunk table has no usable chunks.");
        }

        chunks.Sort((a, b) => a.VirtualOffset.CompareTo(b.VirtualOffset));
        return [.. chunks];
    }

    /// <summary>The ETPF header follows the chunk table at a 256-byte boundary (or where header word +16 says).</summary>
    private static long FindEtpf(IByteSource file, long tableEnd, uint headerWord)
    {
        Span<byte> magic = stackalloc byte[4];
        foreach (long candidate in (long[])[(tableEnd + 255) / 256 * 256, (long)headerWord * 256])
        {
            if (candidate >= tableEnd && file.Read(candidate, magic) == 4 && magic.SequenceEqual("ETPF"u8))
            {
                return candidate;
            }
        }

        throw new InvalidDataException("No ETPF texture table after the chunk table.");
    }

    private static TextureInfo[] ReadRecords(byte[] records, byte[]? keys, long virtualSize)
    {
        int count = records.Length / RecordBytes;
        var raw = new (uint U0, uint U1, uint U2)[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = records.AsSpan(i * RecordBytes);
            raw[i] = (BinaryPrimitives.ReadUInt32LittleEndian(r), BinaryPrimitives.ReadUInt32LittleEndian(r[4..]), BinaryPrimitives.ReadUInt32LittleEndian(r[8..]));
        }

        // A texture's allocation runs to the next texture's start.
        long[] starts = [.. raw.Select(r => r.U2 & UnmappedPage).Where(page => page is not (0 or UnmappedPage)).Distinct().Order().Select(page => (long)page * 4096)];

        var textures = new TextureInfo[count];
        for (int i = 0; i < count; i++)
        {
            (uint u0, uint u1, uint u2) = raw[i];
            int width = (int)(u0 & 0x3FFF) + 1;
            int height = (int)((u0 >> 14) & 0x3FFF) + 1;
            int streamed = (int)(u1 & 7);
            int mips = (int)(u0 >> 28) + streamed;
            DxgiFormatInfo format = DxgiFormats.Get((int)((u1 >> 3) & 0x7F));
            int depth = (int)((u1 >> 10) & 0x7FF) + 1;
            int dimension = (int)((u1 >> 21) & 3);
            int mode = (int)(u1 >> 23);
            uint page = u2 & UnmappedPage;
            long start = (long)page * 4096;
            int next = Array.BinarySearch(starts, start + 1);
            long end = next >= 0 ? starts[next] : ~next < starts.Length ? starts[~next] : virtualSize;

            TextureShape shape = dimension switch
            {
                2 => TextureShape.Cube,
                3 => TextureShape.Volume,
                _ => TextureShape.Flat,
            };

            var info = new TextureInfo
            {
                Index = i,
                Name = $"texture_{i:D6}",
                AssetKey = keys is null ? null : BinaryPrimitives.ReadUInt64LittleEndian(keys.AsSpan(i * 8)),
                Width = width,
                Height = height,
                Depth = depth,
                Shape = shape,
                MipCount = mips,
                StreamedMips = streamed,
                Format = format,
                TileBytes = ((mode >> 1) & 0xF) == 0 ? TextureLayout.LargeTile : TextureLayout.SmallTile,
                DataOffset = start,
                DataLength = Math.Max(0, end - start),
            };

            textures[i] = info with { Problem = Check(info, page), Note = CheckSpan(info) };
        }

        return textures;
    }

    private static string? Check(TextureInfo texture, uint page)
    {
        if (page is 0 or UnmappedPage)
        {
            return "Its pixels are not in this file (stored in another pool file).";
        }

        if (!DxgiFormats.IsKnown(texture.Format.Code))
        {
            return $"Format {texture.Format.Code} is not a known DXGI format.";
        }

        try
        {
            TextureDictionary.Layout(texture, TilingRules.Default);
            if (texture.Shape == TextureShape.Cube)
            {
                CubeFacesOffset(texture, TilingRules.Default);
            }

            return null;
        }
        catch (InvalidDataException ex)
        {
            return ex.Message;
        }
    }

    private static string? CheckSpan(TextureInfo texture)
    {
        try
        {
            // Only a shortfall matters: the span runs to the next texture, so it may include padding.
            TextureLayout layout = TextureDictionary.Layout(texture, TilingRules.Default);
            long size = texture.Shape switch
            {
                TextureShape.Volume => layout.SliceBytes,
                TextureShape.Cube => CubeFacesOffset(texture, TilingRules.Default) + (layout.SliceBytes * texture.Slices),
                _ => layout.SliceBytes * texture.Slices,
            };
            return size <= texture.DataLength ? null : $"Only {texture.DataLength:N0} bytes until the next texture; the tiling layout needs {size:N0}.";
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private int FirstChunkEndingAfter(long offset)
    {
        int low = 0, high = _chunks.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_chunks[middle].VirtualOffset + _chunks[middle].VirtualLength <= offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private byte[] Decode(int index)
    {
        lock (_gate)
        {
            for (LinkedListNode<(int Index, byte[] Data)>? node = _cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Index == index)
                {
                    _cache.Remove(node);
                    _cache.AddFirst(node);
                    return node.Value.Data;
                }
            }

            byte[] data = DecodeUncached(_chunks[index]);
            _cache.AddFirst((index, data));
            if (_cache.Count > CachedChunks)
            {
                _cache.RemoveLast();
            }

            return data;
        }
    }

    private byte[] DecodeUncached(PoolChunk chunk)
    {
        if (chunk.VirtualLength > int.MaxValue || chunk.StoredLength > int.MaxValue)
        {
            throw new InvalidDataException("A pool chunk is too large.");
        }

        if (chunk.FileOffset + chunk.StoredLength > _file.Length && chunk.Codec is (int)PoolCodec.Stored or (int)PoolCodec.Zlib)
        {
            throw new InvalidDataException(chunk.FileOffset >= _file.Length
                ? $"Its pixels are stored at 0x{chunk.FileOffset:X}, past the end of the {_file.Length:N0}-byte file: that part has not been downloaded."
                : $"Its pixels run past the end of the {_file.Length:N0}-byte file: the file is cut short.");
        }

        switch (chunk.Codec)
        {
            case (int)PoolCodec.Stored:
                byte[] stored = new byte[chunk.VirtualLength];
                if (_file.Read(chunk.FileOffset, stored) < stored.Length)
                {
                    throw new InvalidDataException("A stored chunk runs past the end of the file.");
                }

                return stored;
            case (int)PoolCodec.Zlib:
                byte[] output = new byte[chunk.VirtualLength];
                int written = 0;
                var reader = new ByteReader(_file, 64 * 1024);
                reader.Seek(chunk.FileOffset);
                InflateResult result = new ZlibInflater().Inflate(
                    reader,
                    data =>
                    {
                        data.CopyTo(output.AsSpan(written));
                        written += data.Length;
                    },
                    chunk.VirtualLength);
                if (!result.IsOk || result.DecodedSize != chunk.VirtualLength)
                {
                    throw new InvalidDataException(IsAllZero(chunk)
                        ? "A chunk is all zeros; the file may not be fully downloaded."
                        : $"A zlib chunk at 0x{chunk.FileOffset:X} does not decode ({result.Status}).");
                }

                return output;
            case >= 1 and <= 7 when BcPack.BcPackDecoder.ModeOfPoolCodec(chunk.Codec) is { } mode:
                byte[] packed = new byte[chunk.StoredLength];
                if (_file.Read(chunk.FileOffset, packed) < packed.Length)
                {
                    throw new InvalidDataException("A BCPack chunk runs past the end of the file.");
                }

                if (packed.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                {
                    throw new InvalidDataException("A chunk is all zeros; the file may not be fully downloaded.");
                }

                return BcPack.BcPackDecoder.Decode(mode, packed, packed.Length, (int)chunk.VirtualLength).Data;
            default:
                throw new NotSupportedException($"Pool chunk codec {chunk.Codec} is unknown.");
        }
    }

    private bool IsAllZero(PoolChunk chunk)
    {
        byte[] sample = new byte[(int)Math.Min(chunk.StoredLength, 4096)];
        int read = _file.Read(chunk.FileOffset, sample);
        return sample.AsSpan(0, read).IndexOfAnyExcept((byte)0) < 0;
    }
}
