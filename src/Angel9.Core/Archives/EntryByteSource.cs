using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>
/// The decoded bytes of one entry, readable at any position. Only the chunk being read is
/// decoded and kept, so a large entry costs no more memory than a small one.
/// </summary>
public sealed class EntryByteSource : IByteSource
{
    /// <summary>Chunks decoding to more than this cannot be viewed this way.</summary>
    public const int MaxChunkSize = 64 << 20;

    private readonly ArchiveEntry _entry;
    private readonly EntryDecoder _decoder;
    private readonly long[] _chunkStarts;
    private readonly Lock _gate = new();
    private int _decodedChunk = -1;

    public EntryByteSource(IByteSource archive, ArchiveEntry entry)
    {
        if (!Supports(entry))
        {
            throw new ArgumentException("The entry has a chunk too large to view.", nameof(entry));
        }

        _entry = entry;

        // These are created as the user clicks through entries, so keep them cheap.
        _decoder = new EntryDecoder(archive, readBufferSize: 64 * 1024);
        _chunkStarts = new long[entry.Chunks.Length];
        long start = 0;
        for (int i = 0; i < _chunkStarts.Length; i++)
        {
            _chunkStarts[i] = start;
            start += entry.Chunks[i].DecodedSize;
        }
    }

    public static bool Supports(ArchiveEntry entry)
    {
        foreach (EntryChunk chunk in entry.Chunks)
        {
            if (chunk.DecodedSize > MaxChunkSize)
            {
                return false;
            }
        }

        return true;
    }

    public long Length => _entry.DecodedSize;

    /// <exception cref="InvalidDataException">The archive no longer matches the index.</exception>
    public int Read(long offset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        int total = 0;
        lock (_gate)
        {
            while (total < destination.Length && offset < Length)
            {
                int index = FindChunk(offset);
                if (_decodedChunk != index)
                {
                    _decodedChunk = -1;
                    _decoder.DecodeChunk(_entry.Chunks[index]);
                    _decodedChunk = index;
                }

                ReadOnlySpan<byte> available = _decoder.LastChunk[(int)(offset - _chunkStarts[index])..];
                int count = Math.Min(available.Length, destination.Length - total);
                available[..count].CopyTo(destination[total..]);
                total += count;
                offset += count;
            }
        }

        return total;
    }

    /// <summary>The chunk holding <paramref name="offset"/>, which must be inside the entry.</summary>
    private int FindChunk(long offset)
    {
        int index = Array.BinarySearch(_chunkStarts, offset);
        if (index < 0)
        {
            return ~index - 1;
        }

        // Empty chunks share a start offset with the one after them; skip to the one with data.
        while (index + 1 < _chunkStarts.Length && _chunkStarts[index + 1] == offset)
        {
            index++;
        }

        return index;
    }
}
