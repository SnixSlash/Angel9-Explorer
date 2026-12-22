// The AWC header walk (flags, stream table, chunk records) is ported from OpenRPF9's
// AwcTools.cs (MIT, see THIRD-PARTY-NOTICES.md).

using System.Buffers.Binary;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>
/// Audio and video kept in archives as they are, not as zlib streams, so carving cannot see
/// them. Their headers say how long they are: a Bink 2 header holds the file size, and an AWC
/// container's chunk table says where its last chunk ends. Seen in a real install: Bink 2
/// videos in movies.rpf and AWC containers in audio.rpf, each at a 4 KiB boundary after 16
/// zero bytes.
/// </summary>
public static class StoredMedia
{
    /// <summary>AWC headers larger than this are not read.</summary>
    public const int MaxAwcHeader = 4 << 20;

    /// <summary>
    /// True if a Bink 2 video or an AWC container starts at <paramref name="offset"/> and fits
    /// in the source; <paramref name="length"/> is then its size in bytes.
    /// </summary>
    public static bool TryMeasure(IByteSource source, long offset, out FileKind kind, out long length)
    {
        kind = FileKind.Unknown;
        length = 0;
        Span<byte> head = stackalloc byte[36];
        if (offset < 0 || source.Read(offset, head) < head.Length)
        {
            return false;
        }

        long remaining = source.Length - offset;
        if (IsBink2(head) && TryMeasureBink2(head, remaining, out length))
        {
            kind = FileKind.Video;
            return true;
        }

        if (head.StartsWith("ADAT"u8) && TryMeasureAwc(source, offset, remaining, out length))
        {
            kind = FileKind.Audio;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The entry's bytes: read in place from the archive when the entry is stored in one piece
    /// (as media is), otherwise decoded chunk by chunk.
    /// </summary>
    public static IByteSource Bytes(IByteSource archive, ArchiveEntry entry)
    {
        bool inPlace = true;
        long next = entry.Offset;
        foreach (EntryChunk chunk in entry.Chunks)
        {
            inPlace &= chunk.Stored && chunk.Offset == next;
            next = chunk.Offset + chunk.StoredSize;
        }

        return inPlace ? new SliceByteSource(archive, entry.Offset, entry.DecodedSize) : new EntryByteSource(archive, entry);
    }

    public static bool IsBink2(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && head.StartsWith("KB2"u8) && head[3] is >= (byte)'a' and <= (byte)'z';

    /// <summary>
    /// "KB2" and a revision letter, then the file size less 8, the frame count, the largest
    /// frame's size, the frame count again, width, height, and the frame rate as a fraction.
    /// </summary>
    private static bool TryMeasureBink2(ReadOnlySpan<byte> head, long remaining, out long length)
    {
        length = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) + 8L;
        uint frames = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]);
        uint largest = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(head[20..]);
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(head[24..]);
        return length >= 64 && length <= remaining
            && frames is > 0 and < 10_000_000
            && largest > 0 && largest <= length
            && width is > 0 and <= 16384 && height is > 0 and <= 16384;
    }

    /// <summary>The end of the furthest chunk, from the AWC header's stream and chunk tables.</summary>
    private static bool TryMeasureAwc(IByteSource source, long offset, long remaining, out long length)
    {
        length = 0;
        Span<byte> fixedPart = stackalloc byte[16];
        source.Read(offset, fixedPart);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(fixedPart[4..]);
        uint streams = BinaryPrimitives.ReadUInt32LittleEndian(fixedPart[8..]);
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(fixedPart[12..]);
        if (streams is 0 or > 100_000 || headerLength < 16 || headerLength > MaxAwcHeader || headerLength > remaining)
        {
            return false;
        }

        byte[] header = new byte[headerLength];
        if (source.Read(offset, header) < header.Length)
        {
            return false;
        }

        int position = 16;
        if ((flags & 0x0040_0000) != 0)
        {
            position += 4;
        }

        int firstChunks = position;
        bool hasFirstChunks = (flags & 0x0001_0000) != 0;
        if (hasFirstChunks)
        {
            position += (int)streams * 2;
        }

        if ((flags & 0x0020_0000) != 0)
        {
            position += ((int)streams + 1) * 4;
        }

        int table = position;
        if (table + ((long)streams * 4) > headerLength)
        {
            return false;
        }

        // Each stream: an id (29 bits) and a chunk count (3 bits); then 8 bytes per chunk.
        int chunkTotal = 0;
        for (int i = 0; i < streams; i++)
        {
            uint info = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(table + (i * 4)));
            if (hasFirstChunks && BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(firstChunks + (i * 2))) != chunkTotal)
            {
                return false;
            }

            chunkTotal += (int)(info >> 29);
        }

        int chunks = table + ((int)streams * 4);
        if (chunks + ((long)chunkTotal * 8) != headerLength)
        {
            return false;
        }

        long end = headerLength;
        for (int i = 0; i < chunkTotal; i++)
        {
            ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(chunks + (i * 8)));
            long size = (long)((raw >> 28) & 0x0FFF_FFFF);
            long start = (long)(raw & 0x0FFF_FFFF);
            end = Math.Max(end, start + size);
        }

        length = end;
        return end <= remaining;
    }
}
