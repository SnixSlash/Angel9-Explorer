using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// Reads bits least significant first: bit 0 of byte 0 comes first, then bit 1, and so on.
/// Past the end of the data it reads zeros; <see cref="Overrun"/> then says so, and the caller
/// decides whether that is an error (it checks once per macroblock row, not per read).
/// </summary>
internal ref struct Bink2BitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _cache;   // the next bits, lowest first
    private int _count;     // valid bits in the cache
    private int _next;      // next byte to load
    private long _loaded;   // bits loaded so far, counted from bit 0 of the data, zero padding included

    /// <param name="data">The bytes to read.</param>
    /// <param name="startBit">Where to start, in bits from the start of <paramref name="data"/>.</param>
    public Bink2BitReader(ReadOnlySpan<byte> data, long startBit = 0)
    {
        _data = data;
        ArgumentOutOfRangeException.ThrowIfNegative(startBit);
        _next = checked((int)(startBit >> 3));
        _loaded = _next * 8L;
        Refill();
        Skip((int)(startBit & 7));
    }

    /// <summary>Bits read so far, counted from the start of the data.</summary>
    public readonly long Position => _loaded - _count;

    /// <summary>True once more bits were read than the data holds.</summary>
    public readonly bool Overrun => Position > _data.Length * 8L;

    /// <summary>Bits left before the end of the data (0 when past it).</summary>
    public readonly long Remaining => Math.Max(0, (_data.Length * 8L) - Position);

    /// <summary>Reads <paramref name="n"/> bits, 0 … 32; the first bit read is bit 0 of the result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Bits(int n)
    {
        if (_count < n)
        {
            Refill();
        }

        uint value = (uint)(_cache & ((1UL << n) - 1));
        _cache >>= n;
        _count -= n;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Bit()
    {
        if (_count < 1)
        {
            Refill();
        }

        bool value = (_cache & 1) != 0;
        _cache >>= 1;
        _count--;
        return value;
    }

    /// <summary>Counts 1-bits up to a 0-bit, which is consumed; stops at <paramref name="max"/> (at most 32) without reading a terminator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Ones(int max)
    {
        if (_count < 33)
        {
            Refill();
        }

        int n = BitOperations.TrailingZeroCount(~_cache);
        if (n >= max)
        {
            _cache >>= max;
            _count -= max;
            return max;
        }

        _cache >>= n + 1;
        _count -= n + 1;
        return n;
    }

    /// <summary>Counts 0-bits up to a 1-bit, which is consumed; stops at <paramref name="max"/> (at most 32) without reading a terminator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Zeros(int max)
    {
        if (_count < 33)
        {
            Refill();
        }

        int n = BitOperations.TrailingZeroCount(_cache);
        if (n >= max)
        {
            _cache >>= max;
            _count -= max;
            return max;
        }

        _cache >>= n + 1;
        _count -= n + 1;
        return n;
    }

    /// <summary>Reads one code of <paramref name="table"/> and returns its symbol.</summary>
    /// <exception cref="InvalidDataException">The bits are not a code of the table.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Read(Bink2Vlc table)
    {
        if (_count < table.MaxLength)
        {
            Refill();
        }

        ushort entry = table.Lookup[(int)(_cache & table.Mask)];
        int length = entry >> 8;
        if (length == 0)
        {
            throw new InvalidDataException("Bink 2: invalid code in the bitstream.");
        }

        _cache >>= length;
        _count -= length;
        return entry & 0xFF;
    }

    /// <summary>Skips <paramref name="n"/> bits (any number).</summary>
    public void Skip(long n)
    {
        while (n > 0)
        {
            int step = (int)Math.Min(n, 32);
            Bits(step);
            n -= step;
        }
    }

    /// <summary>Skips to the next multiple of <paramref name="bits"/>, counted from the start of the data.</summary>
    public void Align(int bits)
    {
        long rest = Position % bits;
        if (rest != 0)
        {
            Skip(bits - rest);
        }
    }

    /// <summary>Tops the cache up to at least 56 bits, with zeros past the end of the data.</summary>
    private void Refill()
    {
        if (_next + 8 <= _data.Length)
        {
            // Load 8 bytes, keep the whole ones that fit; the bits above are the same data again
            // next time, so OR-ing them twice is harmless.
            _cache |= BinaryPrimitives.ReadUInt64LittleEndian(_data[_next..]) << _count;
            int take = (63 - _count) >> 3;
            _next += take;
            _count += take << 3;
            _loaded += take << 3;
            return;
        }

        while (_count <= 56)
        {
            ulong value = _next < _data.Length ? _data[_next] : 0UL;
            _cache |= value << _count;
            _next++;
            _count += 8;
            _loaded += 8;
        }
    }
}

/// <summary>A prefix code decoded with one table lookup on the next <see cref="MaxLength"/> bits.</summary>
internal sealed class Bink2Vlc
{
    /// <param name="codes">Code of each symbol as its bits in read order, e.g. "011".</param>
    public Bink2Vlc(IReadOnlyList<string> codes)
    {
        MaxLength = codes.Max(c => c.Length);
        if (MaxLength > 16 || codes.Count > 256)
        {
            throw new ArgumentException("Codes too long for a lookup table.", nameof(codes));
        }

        Mask = (1UL << MaxLength) - 1;
        Lookup = new ushort[1 << MaxLength];
        for (int symbol = 0; symbol < codes.Count; symbol++)
        {
            string code = codes[symbol];
            int value = 0;
            for (int i = 0; i < code.Length; i++)
            {
                if (code[i] == '1')
                {
                    value |= 1 << i;
                }
            }

            for (int i = value; i < Lookup.Length; i += 1 << code.Length)
            {
                if (Lookup[i] != 0)
                {
                    throw new ArgumentException("The codes are not prefix-free.", nameof(codes));
                }

                Lookup[i] = (ushort)(symbol | (code.Length << 8));
            }
        }
    }

    public int MaxLength { get; }

    public ulong Mask { get; }

    /// <summary>Per value of the next bits: symbol in the low byte, code length in the high byte (0 = no code).</summary>
    public ushort[] Lookup { get; }
}
