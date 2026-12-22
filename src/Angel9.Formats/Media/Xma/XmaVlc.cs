namespace Angel9.Formats.Media.Xma;

/// <summary>
/// A prefix code read through lookup tables: the first <see cref="RootBits"/> bits index a root
/// table, and codes longer than that continue in a second table chosen by those bits. Symbols
/// are the positions of the codes in the list it is built from.
/// </summary>
internal sealed class XmaVlc
{
    private const int RootBits = 10;
    private const uint Link = 1u << 6;

    // An entry is (symbol or second-table start) << 7 | flags << 6 | length. A length of 0 marks
    // bits that start no code. In the root a link entry's length is the second table's index bits;
    // second-table lengths count only the bits after the root's.
    private readonly uint[] _entries;

    /// <param name="codes">The code of each symbol, right-aligned.</param>
    /// <param name="lengths">The length in bits of each code, 1 … 32.</param>
    /// <exception cref="ArgumentException">The codes are not a prefix code.</exception>
    public XmaVlc(ReadOnlySpan<uint> codes, ReadOnlySpan<byte> lengths)
    {
        if (codes.Length != lengths.Length)
        {
            throw new ArgumentException("Codes and lengths differ in count.", nameof(lengths));
        }

        // Second tables: one per root prefix that long codes share, as wide as its longest code.
        var widths = new Dictionary<uint, int>();
        for (int s = 0; s < codes.Length; s++)
        {
            int length = lengths[s];
            if (length is < 1 or > 32)
            {
                throw new ArgumentException($"Symbol {s} has a code length of {length}.", nameof(lengths));
            }

            MaxLength = Math.Max(MaxLength, length);
            if (length > RootBits)
            {
                uint prefix = (uint)((ulong)codes[s] >> (length - RootBits));
                widths[prefix] = Math.Max(widths.GetValueOrDefault(prefix), length - RootBits);
            }
        }

        int size = 1 << RootBits;
        var starts = new Dictionary<uint, int>();
        foreach ((uint prefix, int width) in widths.OrderBy(p => p.Key))
        {
            starts[prefix] = size;
            size += 1 << width;
        }

        _entries = new uint[size];
        foreach ((uint prefix, int width) in widths)
        {
            _entries[prefix] = ((uint)starts[prefix] << 7) | Link | (uint)width;
        }

        for (int s = 0; s < codes.Length; s++)
        {
            int length = lengths[s];
            uint code = codes[s];
            if (length < 32 && code >> length != 0)
            {
                throw new ArgumentException($"Symbol {s}'s code has more bits than its length.", nameof(codes));
            }

            if (length <= RootBits)
            {
                int first = (int)(code << (RootBits - length));
                Fill(first, 1 << (RootBits - length), ((uint)s << 7) | (uint)length, s);
            }
            else
            {
                uint prefix = (uint)((ulong)code >> (length - RootBits));
                int width = widths[prefix];
                int tail = length - RootBits;
                uint rest = code & ((1u << tail) - 1);
                int first = starts[prefix] + (int)(rest << (width - tail));
                Fill(first, 1 << (width - tail), ((uint)s << 7) | (uint)tail, s);
            }
        }
    }

    /// <summary>The longest code, in bits.</summary>
    public int MaxLength { get; }

    /// <summary>Reads one code. Returns its symbol, or -1 if the bits start no code.</summary>
    public int Read(ref XmaBitReader reader)
    {
        uint entry = _entries[reader.Peek(RootBits)];
        if ((entry & Link) != 0)
        {
            reader.Skip(RootBits);
            entry = _entries[(int)(entry >> 7) + (int)reader.Peek((int)(entry & 63))];
        }

        int length = (int)(entry & 63);
        if (length == 0)
        {
            return -1;
        }

        reader.Skip(length);
        return (int)(entry >> 7);
    }

    private void Fill(int first, int count, uint entry, int symbol)
    {
        for (int i = first; i < first + count; i++)
        {
            if (_entries[i] != 0)
            {
                throw new ArgumentException($"Symbol {symbol}'s code overlaps another.");
            }

            _entries[i] = entry;
        }
    }
}
