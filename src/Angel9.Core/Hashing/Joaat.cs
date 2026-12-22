using System.Text;

namespace Angel9.Core.Hashing;

/// <summary>
/// Jenkins one-at-a-time hash ("joaat"), the 32-bit name hash used across RAGE formats.
/// </summary>
public static class Joaat
{
    /// <summary>Hashes the bytes exactly as given.</summary>
    public static uint Hash(ReadOnlySpan<byte> data, uint seed = 0)
    {
        uint hash = seed;
        foreach (byte value in data)
        {
            hash = Mix(hash, value);
        }

        return Finish(hash);
    }

    /// <summary>
    /// Hashes a name case-insensitively: ASCII A–Z are folded to lower case, everything
    /// else is hashed as its UTF-8 bytes.
    /// </summary>
    public static uint HashName(ReadOnlySpan<char> name, uint seed = 0)
    {
        uint hash = seed;
        Span<byte> utf8 = stackalloc byte[4];
        foreach (Rune rune in name.EnumerateRunes())
        {
            if (rune.IsAscii)
            {
                byte value = (byte)rune.Value;
                hash = Mix(hash, value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value | 0x20) : value);
                continue;
            }

            int length = rune.EncodeToUtf8(utf8);
            for (int i = 0; i < length; i++)
            {
                hash = Mix(hash, utf8[i]);
            }
        }

        return Finish(hash);
    }

    private static uint Mix(uint hash, byte value)
    {
        hash += value;
        hash += hash << 10;
        hash ^= hash >> 6;
        return hash;
    }

    private static uint Finish(uint hash)
    {
        hash += hash << 3;
        hash ^= hash >> 11;
        hash += hash << 15;
        return hash;
    }
}
