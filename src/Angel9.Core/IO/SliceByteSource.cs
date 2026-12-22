namespace Angel9.Core.IO;

/// <summary>A stretch of another byte source, read in place.</summary>
public sealed class SliceByteSource : IByteSource
{
    private readonly IByteSource _inner;
    private readonly long _offset;

    public SliceByteSource(IByteSource inner, long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _inner = inner;
        _offset = offset;
        Length = Math.Min(length, Math.Max(0, inner.Length - offset));
    }

    public long Length { get; }

    public int Read(long offset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length)
        {
            return 0;
        }

        return _inner.Read(_offset + offset, destination[..(int)Math.Min(destination.Length, Length - offset)]);
    }
}
