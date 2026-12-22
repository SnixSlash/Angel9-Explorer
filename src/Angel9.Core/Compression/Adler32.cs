namespace Angel9.Core.Compression;

/// <summary>The checksum that ends every zlib stream.</summary>
public static class Adler32
{
    public const uint Seed = 1;

    private const uint Modulus = 65521;

    // The most bytes that can be summed before the 32-bit accumulators could overflow.
    private const int BlockSize = 5552;

    public static uint Compute(ReadOnlySpan<byte> data) => Update(Seed, data);

    public static uint Update(uint adler, ReadOnlySpan<byte> data)
    {
        uint a = adler & 0xFFFF;
        uint b = adler >> 16;

        while (!data.IsEmpty)
        {
            ReadOnlySpan<byte> block = data[..Math.Min(BlockSize, data.Length)];
            foreach (byte value in block)
            {
                a += value;
                b += a;
            }

            a %= Modulus;
            b %= Modulus;
            data = data[block.Length..];
        }

        return (b << 16) | a;
    }
}
