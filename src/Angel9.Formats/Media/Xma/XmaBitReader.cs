using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Angel9.Formats.Media.Xma;

/// <summary>
/// Reads bits most significant first: bit 7 of byte 0 comes first, as XMA packets and frames
/// store them. Past the end of the data it reads zeros; <see cref="Overrun"/> then says so.
/// </summary>
internal ref struct XmaBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly long _limit;  // bits that may be read
    private ulong _cache;          // the next bits, first one in bit 63
    private int _count;            // valid bits in the cache
    private int _next;             // next byte to load

    /// <param name="data">The bytes to read.</param>
    /// <param name="bitLength">Bits that belong to the data; reading past them sets <see cref="Overrun"/>. Negative: all of <paramref name="data"/>.</param>
    /// <param name="startBit">Where to start, in bits from the start of <paramref name="data"/>.</param>
    public XmaBitReader(ReadOnlySpan<byte> data, long bitLength = -1, long startBit = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startBit);
        _data = data;
        _limit = bitLength < 0 ? data.Length * 8L : bitLength;
        _next = checked((int)(startBit >> 3));
        Refill();
        Skip((int)(startBit & 7));
    }

    /// <summary>Bits read so far, counted from the start of the data.</summary>
    public readonly long Position => (_next * 8L) - _count;

    /// <summary>True once more bits were read than the data holds.</summary>
    public readonly bool Overrun => Position > _limit;

    /// <summary>Bits left before the end of the data (0 when past it).</summary>
    public readonly long Remaining => Math.Max(0, _limit - Position);

    /// <summary>Reads <paramref name="n"/> bits, 0 … 32; the first bit read is the highest bit of the result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        if (n == 0)
        {
            return 0;
        }

        if (_count < n)
        {
            Refill();
        }

        uint value = (uint)(_cache >> (64 - n));
        _cache <<= n;
        _count -= n;
        return value;
    }

    /// <summary>The next <paramref name="n"/> bits (1 … 32) without consuming them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Peek(int n)
    {
        if (_count < n)
        {
            Refill();
        }

        return (uint)(_cache >> (64 - n));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Bit()
    {
        if (_count < 1)
        {
            Refill();
        }

        bool value = (long)_cache < 0;
        _cache <<= 1;
        _count--;
        return value;
    }

    /// <summary>Reads <paramref name="n"/> bits (1 … 32) as a two's complement number.</summary>
    public int Signed(int n) => (int)(Read(n) << (32 - n)) >> (32 - n);

    /// <summary>Skips <paramref name="n"/> bits, any number.</summary>
    public void Skip(long n)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        if (n <= _count)
        {
            _cache = n == 64 ? 0 : _cache << (int)n;
            _count -= (int)n;
            return;
        }

        long target = Position + n;
        _next = (int)Math.Min(int.MaxValue - 16, target >> 3);
        _cache = 0;
        _count = 0;
        Refill();
        int rest = (int)(target - Position);
        _cache <<= rest;
        _count -= rest;
    }

    /// <summary>Tops the cache up to at least 57 bits, reading zeros past the end of the data.</summary>
    private void Refill()
    {
        if (_next + 8 <= _data.Length)
        {
            // Load eight bytes at once; the bits beyond the whole bytes taken are loaded again
            // by the next refill at the same place, so they may sit in the cache already.
            ulong word = BinaryPrimitives.ReadUInt64BigEndian(_data[_next..]);
            _cache |= word >> _count;
            int take = (63 - _count) >> 3;
            _next += take;
            _count += take * 8;
            return;
        }

        while (_count <= 56)
        {
            ulong b = _next < _data.Length ? _data[_next] : 0UL;
            _cache |= b << (56 - _count);
            _next++;
            _count += 8;
        }
    }
}
