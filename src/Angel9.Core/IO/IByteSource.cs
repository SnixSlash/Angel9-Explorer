namespace Angel9.Core.IO;

/// <summary>
/// Random-access bytes with a 64-bit length. Implementations can be read from several
/// threads at once.
/// </summary>
public interface IByteSource
{
    long Length { get; }

    /// <summary>
    /// Copies bytes starting at <paramref name="offset"/> into <paramref name="destination"/>.
    /// Returns fewer bytes than requested only at the end of the data.
    /// </summary>
    int Read(long offset, Span<byte> destination);
}
