using System.Runtime.CompilerServices;

namespace Angel9.Core.IO;

/// <summary>
/// A buffered forward cursor over an <see cref="IByteSource"/>. Seeking inside the
/// buffered range is free, so backing up a short distance after a failed parse is cheap.
/// Not thread-safe.
/// </summary>
public sealed class ByteReader
{
    private readonly IByteSource _source;
    private readonly byte[] _buffer;
    private long _bufferOffset;
    private int _bufferLength;
    private int _position;

    public ByteReader(IByteSource source, int bufferSize = 256 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 16);
        _source = source;
        _buffer = new byte[bufferSize];
    }

    public long Length => _source.Length;

    public long Position => _bufferOffset + _position;

    public void Seek(long offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= _bufferOffset && offset <= _bufferOffset + _bufferLength)
        {
            _position = (int)(offset - _bufferOffset);
            return;
        }

        _bufferOffset = offset;
        _bufferLength = 0;
        _position = 0;
    }

    /// <summary>Returns the next byte, or -1 at the end of the data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadByte()
    {
        if (_position == _bufferLength && !FillFromPosition())
        {
            return -1;
        }

        return _buffer[_position++];
    }

    /// <summary>
    /// Returns the bytes buffered at the current position without consuming them. The
    /// span holds at least <paramref name="minimum"/> bytes unless the data ends first.
    /// </summary>
    public ReadOnlySpan<byte> Peek(int minimum)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimum, _buffer.Length);
        if (_bufferLength - _position < minimum)
        {
            FillFromPosition();
        }

        return _buffer.AsSpan(_position, _bufferLength - _position);
    }

    private bool FillFromPosition()
    {
        _bufferOffset += _position;
        _position = 0;
        _bufferLength = _source.Read(_bufferOffset, _buffer);
        return _bufferLength > 0;
    }
}
