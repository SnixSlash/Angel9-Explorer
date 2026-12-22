namespace Angel9.Core.Compression;

/// <summary>
/// Canonical Huffman decoder for deflate. Codes of up to <see cref="FastBits"/> bits are
/// resolved with one table lookup; longer codes fall back to a search by length.
/// </summary>
internal sealed class HuffmanTable(int maxSymbols)
{
    public const int MaxCodeLength = 15;

    private const int FastBits = 9;
    private const int FastMask = (1 << FastBits) - 1;

    // (length << 9) | symbol, or 0 when the code is longer than FastBits or unassigned.
    private readonly ushort[] _fast = new ushort[1 << FastBits];
    private readonly ushort[] _firstCode = new ushort[MaxCodeLength + 1];
    private readonly ushort[] _firstSymbol = new ushort[MaxCodeLength + 1];

    // First code past those of each length, left-aligned to 16 bits.
    private readonly int[] _maxCode = new int[MaxCodeLength + 1];
    private readonly byte[] _size = new byte[maxSymbols];
    private readonly ushort[] _value = new ushort[maxSymbols];
    private int _count;

    /// <summary>
    /// Builds the table from one code length per symbol (0 = unused). Returns false for a
    /// set of lengths that zlib would reject.
    /// </summary>
    /// <param name="allowSingleCode">
    /// Accept an incomplete code when it has just one 1-bit code, as zlib does for the
    /// literal and distance alphabets.
    /// </param>
    public bool Build(ReadOnlySpan<byte> lengths, bool allowSingleCode)
    {
        Span<int> perLength = stackalloc int[MaxCodeLength + 1];
        perLength.Clear();
        foreach (byte length in lengths)
        {
            perLength[length]++;
        }

        perLength[0] = 0;
        Array.Clear(_fast);
        _count = 0;

        int longest = MaxCodeLength;
        while (longest > 0 && perLength[longest] == 0)
        {
            longest--;
        }

        if (longest == 0)
        {
            // No codes at all. Legal; any attempt to decode then fails.
            Array.Fill(_maxCode, 0);
            return true;
        }

        int unused = 1;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            unused = (unused << 1) - perLength[length];
            if (unused < 0)
            {
                return false; // over-subscribed
            }
        }

        if (unused > 0 && !(allowSingleCode && longest == 1))
        {
            return false; // incomplete
        }

        Span<int> nextCode = stackalloc int[MaxCodeLength + 1];
        int code = 0;
        int symbolIndex = 0;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            nextCode[length] = code;
            _firstCode[length] = (ushort)code;
            _firstSymbol[length] = (ushort)symbolIndex;
            code += perLength[length];
            _maxCode[length] = code << (16 - length);
            code <<= 1;
            symbolIndex += perLength[length];
        }

        _count = symbolIndex;

        for (int symbol = 0; symbol < lengths.Length; symbol++)
        {
            int length = lengths[symbol];
            if (length == 0)
            {
                continue;
            }

            int index = nextCode[length] - _firstCode[length] + _firstSymbol[length];
            _size[index] = (byte)length;
            _value[index] = (ushort)symbol;

            if (length <= FastBits)
            {
                ushort entry = (ushort)((length << 9) | symbol);
                for (int slot = Reverse(nextCode[length], length); slot < _fast.Length; slot += 1 << length)
                {
                    _fast[slot] = entry;
                }
            }

            nextCode[length]++;
        }

        return true;
    }

    /// <summary>
    /// Decodes the symbol at the low end of <paramref name="bits"/>. Returns -1 when the
    /// bits match no code; otherwise <paramref name="length"/> is how many bits it used.
    /// </summary>
    public int Decode(ulong bits, out int length)
    {
        int entry = _fast[(int)bits & FastMask];
        if (entry != 0)
        {
            length = entry >> 9;
            return entry & 0x1FF;
        }

        // Deflate sends codes most significant bit first, so reverse to compare numerically.
        int code = Reverse((int)bits & 0xFFFF, 16);
        for (length = FastBits + 1; length <= MaxCodeLength; length++)
        {
            if (code < _maxCode[length])
            {
                int index = (code >> (16 - length)) - _firstCode[length] + _firstSymbol[length];
                if ((uint)index < (uint)_count && _size[index] == length)
                {
                    return _value[index];
                }

                break;
            }
        }

        length = 0;
        return -1;
    }

    private static int Reverse(int value, int bitCount)
    {
        int result = 0;
        for (int i = 0; i < bitCount; i++)
        {
            result = (result << 1) | (value & 1);
            value >>= 1;
        }

        return result;
    }
}
