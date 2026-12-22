namespace Angel9.Core.Compression;

public static class Zlib
{
    /// <summary>
    /// True for the two-byte header of a zlib stream this library can decode: deflate, a
    /// window of at most 32 KiB, no preset dictionary, and valid check bits.
    /// </summary>
    public static bool IsValidHeader(byte cmf, byte flg) =>
        (cmf & 0x0F) == 8
        && (cmf >> 4) <= 7
        && (flg & 0x20) == 0
        && ((cmf << 8) | flg) % 31 == 0;
}
