using Angel9.Core.Compression;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>
/// Decodes entries of one archive. Holds its buffers so decoding many entries does not
/// allocate per entry. Not thread-safe; use one per thread.
/// </summary>
public sealed class EntryDecoder(IByteSource archive, int readBufferSize = 256 * 1024)
{
    private readonly ByteReader _reader = new(archive, readBufferSize);
    private readonly ZlibInflater _inflater = new();
    private InflateSink? _appendToBuffer;
    private byte[] _buffer = [];
    private int _bufferLength;

    /// <summary>The chunk most recently decoded by <see cref="DecodeChunk"/>.</summary>
    public ReadOnlySpan<byte> LastChunk => _buffer.AsSpan(0, _bufferLength);

    /// <summary>Writes the decoded entry to <paramref name="destination"/> chunk by chunk.</summary>
    /// <exception cref="InvalidDataException">The archive no longer matches the index.</exception>
    public void CopyTo(ArchiveEntry entry, Stream destination, CancellationToken cancellationToken = default)
    {
        InflateSink sink = destination.Write;
        foreach (EntryChunk chunk in entry.Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Decode(chunk, sink);
        }
    }

    /// <summary>
    /// Decodes one chunk into a buffer owned by the decoder. The result stays valid, and
    /// available as <see cref="LastChunk"/>, until the next call.
    /// </summary>
    /// <exception cref="InvalidDataException">The archive no longer matches the index.</exception>
    public ReadOnlySpan<byte> DecodeChunk(EntryChunk chunk)
    {
        if (_buffer.Length < chunk.DecodedSize)
        {
            _buffer = new byte[chunk.DecodedSize];
        }

        _bufferLength = 0;
        Decode(chunk, _appendToBuffer ??= AppendToBuffer);
        return LastChunk;
    }

    private void AppendToBuffer(ReadOnlySpan<byte> data)
    {
        data.CopyTo(_buffer.AsSpan(_bufferLength));
        _bufferLength += data.Length;
    }

    private byte[]? _storedBuffer;

    private void Decode(EntryChunk chunk, InflateSink sink)
    {
        if (chunk.Stored)
        {
            CopyStored(chunk, sink);
            return;
        }

        _reader.Seek(chunk.Offset);
        InflateResult result = _inflater.Inflate(_reader, sink, chunk.DecodedSize);
        if (!result.IsOk || result.StoredSize != chunk.StoredSize || result.DecodedSize != chunk.DecodedSize)
        {
            throw new InvalidDataException(
                $"The data at offset 0x{chunk.Offset:X} no longer decodes as indexed ({result.Status}). "
                + "The archive may have changed since it was scanned.");
        }
    }

    /// <summary>Passes a stored chunk's bytes on as they are, a piece at a time.</summary>
    private void CopyStored(EntryChunk chunk, InflateSink sink)
    {
        _storedBuffer ??= new byte[256 * 1024];
        long position = chunk.Offset;
        int left = chunk.DecodedSize;
        while (left > 0)
        {
            int read = archive.Read(position, _storedBuffer.AsSpan(0, Math.Min(left, _storedBuffer.Length)));
            if (read <= 0)
            {
                throw new InvalidDataException($"The data at offset 0x{position:X} ends before the stored entry does. The archive may have changed since it was scanned.");
            }

            sink(_storedBuffer.AsSpan(0, read));
            position += read;
            left -= read;
        }
    }
}
