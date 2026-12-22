using Angel9.Core.IO;

namespace Angel9.Core.Compression;

public enum InflateStatus
{
    Ok,
    InvalidHeader,
    InvalidData,
    Truncated,
    ChecksumMismatch,
    OutputLimitExceeded,
}

/// <param name="StoredSize">Exact length of the zlib stream in the source. Only set on success.</param>
/// <param name="DecodedSize">Bytes decoded, including any decoded before a failure.</param>
public readonly record struct InflateResult(InflateStatus Status, long StoredSize, long DecodedSize)
{
    public bool IsOk => Status == InflateStatus.Ok;
}

/// <summary>Receives decoded data in order. The span is only valid during the call.</summary>
public delegate void InflateSink(ReadOnlySpan<byte> data);

/// <summary>
/// A zlib decoder that reports exactly how many source bytes a stream occupies, which the
/// framework's streams do not. That is what lets a scanner find where one stream ends and
/// the next begins. Memory use is fixed regardless of stream size. Reusable, not thread-safe.
/// </summary>
public sealed class ZlibInflater
{
    // Twice the deflate window, so the last 32 KiB stay available for matches while up to
    // another 32 KiB wait to be handed to the sink.
    private const int WindowSize = 1 << 16;
    private const int WindowMask = WindowSize - 1;
    private const int FlushThreshold = 1 << 15;

    private const int MaxLiteralCodes = 286;
    private const int MaxDistanceCodes = 30;
    private const int EndOfBlock = 256;

    private static readonly HuffmanTable FixedLiterals = BuildFixedLiterals();
    private static readonly HuffmanTable FixedDistances = BuildFixedDistances();

    private readonly byte[] _window = new byte[WindowSize];
    private readonly byte[] _lengths = new byte[MaxLiteralCodes + MaxDistanceCodes];
    private readonly HuffmanTable _codeLengths = new(19);
    private readonly HuffmanTable _literals = new(288);
    private readonly HuffmanTable _distances = new(32);

    private ByteReader _input = null!;
    private InflateSink? _sink;
    private ulong _bits;
    private int _bitCount;
    private bool _inputExhausted;
    private long _produced;
    private long _flushed;
    private long _limit;
    private uint _adler;

    private static ReadOnlySpan<byte> CodeLengthOrder =>
        [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    private static ReadOnlySpan<ushort> LengthBase =>
        [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];

    private static ReadOnlySpan<byte> LengthExtraBits =>
        [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    private static ReadOnlySpan<ushort> DistanceBase =>
        [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];

    private static ReadOnlySpan<byte> DistanceExtraBits =>
        [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];

    /// <summary>
    /// Decodes the zlib stream at the reader's position. On success the reader is left on
    /// the first byte after the stream; otherwise its position is unspecified.
    /// </summary>
    /// <param name="sink">Receives the decoded data. Null decodes and validates only.</param>
    /// <param name="maxDecodedSize">Stops with <see cref="InflateStatus.OutputLimitExceeded"/> beyond this.</param>
    public InflateResult Inflate(ByteReader input, InflateSink? sink = null, long maxDecodedSize = long.MaxValue)
    {
        long start = input.Position;
        _input = input;
        _sink = sink;
        _bits = 0;
        _bitCount = 0;
        _inputExhausted = false;
        _produced = 0;
        _flushed = 0;
        _limit = maxDecodedSize;
        _adler = Adler32.Seed;

        try
        {
            InflateStatus status = Run();
            if (status != InflateStatus.Ok)
            {
                return new InflateResult(status, 0, _flushed);
            }

            // The bit buffer reads ahead; give back the whole bytes it did not use.
            long end = input.Position - (_bitCount >> 3);
            input.Seek(end);
            return new InflateResult(InflateStatus.Ok, end - start, _produced);
        }
        finally
        {
            _input = null!;
            _sink = null;
        }
    }

    private InflateStatus Run()
    {
        if (!TryReadBits(8, out uint cmf) || !TryReadBits(8, out uint flg))
        {
            return InflateStatus.Truncated;
        }

        if (!Zlib.IsValidHeader((byte)cmf, (byte)flg))
        {
            return InflateStatus.InvalidHeader;
        }

        bool final;
        do
        {
            if (!TryReadBits(3, out uint blockHeader))
            {
                return InflateStatus.Truncated;
            }

            final = (blockHeader & 1) != 0;
            InflateStatus status;
            switch (blockHeader >> 1)
            {
                case 0:
                    status = ReadStoredBlock();
                    break;
                case 1:
                    status = ReadCompressedBlock(FixedLiterals, FixedDistances);
                    break;
                case 2:
                    status = ReadDynamicTables();
                    if (status == InflateStatus.Ok)
                    {
                        status = ReadCompressedBlock(_literals, _distances);
                    }

                    break;
                default:
                    status = InflateStatus.InvalidData;
                    break;
            }

            if (status != InflateStatus.Ok)
            {
                return status;
            }
        }
        while (!final);

        SkipToByteBoundary();
        uint expected = 0;
        for (int i = 0; i < 4; i++)
        {
            if (!TryReadBits(8, out uint value))
            {
                return InflateStatus.Truncated;
            }

            expected = (expected << 8) | value;
        }

        if (!Flush())
        {
            return InflateStatus.OutputLimitExceeded;
        }

        return expected == _adler ? InflateStatus.Ok : InflateStatus.ChecksumMismatch;
    }

    private InflateStatus ReadStoredBlock()
    {
        SkipToByteBoundary();
        if (!TryReadBits(16, out uint length) || !TryReadBits(16, out uint complement))
        {
            return InflateStatus.Truncated;
        }

        if ((length ^ 0xFFFF) != complement)
        {
            return InflateStatus.InvalidData;
        }

        for (; length > 0; length--)
        {
            if (!TryReadBits(8, out uint value))
            {
                return InflateStatus.Truncated;
            }

            _window[(int)_produced & WindowMask] = (byte)value;
            _produced++;
            if (_produced - _flushed >= FlushThreshold && !Flush())
            {
                return InflateStatus.OutputLimitExceeded;
            }
        }

        return InflateStatus.Ok;
    }

    private InflateStatus ReadDynamicTables()
    {
        if (!TryReadBits(5, out uint literalBits)
            || !TryReadBits(5, out uint distanceBits)
            || !TryReadBits(4, out uint codeLengthBits))
        {
            return InflateStatus.Truncated;
        }

        int literalCount = (int)literalBits + 257;
        int distanceCount = (int)distanceBits + 1;
        int codeLengthCount = (int)codeLengthBits + 4;
        if (literalCount > MaxLiteralCodes || distanceCount > MaxDistanceCodes)
        {
            return InflateStatus.InvalidData;
        }

        Span<byte> codeLengthLengths = stackalloc byte[19];
        codeLengthLengths.Clear();
        for (int i = 0; i < codeLengthCount; i++)
        {
            if (!TryReadBits(3, out uint value))
            {
                return InflateStatus.Truncated;
            }

            codeLengthLengths[CodeLengthOrder[i]] = (byte)value;
        }

        if (!_codeLengths.Build(codeLengthLengths, allowSingleCode: false))
        {
            return InflateStatus.InvalidData;
        }

        Span<byte> lengths = _lengths.AsSpan(0, literalCount + distanceCount);
        int index = 0;
        while (index < lengths.Length)
        {
            Refill();
            int symbol = _codeLengths.Decode(_bits, out int size);
            if (symbol < 0 || size > _bitCount)
            {
                return Failure();
            }

            DropBits(size);
            if (symbol < 16)
            {
                lengths[index++] = (byte)symbol;
                continue;
            }

            byte fill = 0;
            int extraBits;
            int repeatBase;
            switch (symbol)
            {
                case 16:
                    if (index == 0)
                    {
                        return InflateStatus.InvalidData;
                    }

                    fill = lengths[index - 1];
                    extraBits = 2;
                    repeatBase = 3;
                    break;
                case 17:
                    extraBits = 3;
                    repeatBase = 3;
                    break;
                default:
                    extraBits = 7;
                    repeatBase = 11;
                    break;
            }

            if (extraBits > _bitCount)
            {
                return Failure();
            }

            int repeat = repeatBase + (int)TakeBits(extraBits);
            if (index + repeat > lengths.Length)
            {
                return InflateStatus.InvalidData;
            }

            lengths.Slice(index, repeat).Fill(fill);
            index += repeat;
        }

        if (lengths[EndOfBlock] == 0)
        {
            return InflateStatus.InvalidData;
        }

        return _literals.Build(lengths[..literalCount], allowSingleCode: true)
            && _distances.Build(lengths[literalCount..], allowSingleCode: true)
            ? InflateStatus.Ok
            : InflateStatus.InvalidData;
    }

    private InflateStatus ReadCompressedBlock(HuffmanTable literals, HuffmanTable distances)
    {
        byte[] window = _window;
        while (true)
        {
            // One refill covers a whole length/distance pair: 15 + 5 + 15 + 13 bits.
            Refill();

            int symbol = literals.Decode(_bits, out int size);
            if (symbol < 0 || size > _bitCount)
            {
                return Failure();
            }

            DropBits(size);

            if (symbol < EndOfBlock)
            {
                window[(int)_produced & WindowMask] = (byte)symbol;
                _produced++;
            }
            else if (symbol == EndOfBlock)
            {
                return InflateStatus.Ok;
            }
            else
            {
                symbol -= EndOfBlock + 1;
                if (symbol >= LengthBase.Length)
                {
                    return InflateStatus.InvalidData;
                }

                int extraBits = LengthExtraBits[symbol];
                if (extraBits > _bitCount)
                {
                    return Failure();
                }

                int length = LengthBase[symbol] + (int)TakeBits(extraBits);

                int distanceSymbol = distances.Decode(_bits, out size);
                if (distanceSymbol < 0 || size > _bitCount)
                {
                    return Failure();
                }

                DropBits(size);
                if (distanceSymbol >= DistanceBase.Length)
                {
                    return InflateStatus.InvalidData;
                }

                extraBits = DistanceExtraBits[distanceSymbol];
                if (extraBits > _bitCount)
                {
                    return Failure();
                }

                int distance = DistanceBase[distanceSymbol] + (int)TakeBits(extraBits);
                if (distance > _produced)
                {
                    return InflateStatus.InvalidData;
                }

                int to = (int)_produced & WindowMask;
                int from = (to - distance) & WindowMask;
                if (distance >= length && to + length <= WindowSize && from + length <= WindowSize)
                {
                    window.AsSpan(from, length).CopyTo(window.AsSpan(to, length));
                }
                else
                {
                    // Overlapping or wrapping: a match may repeat bytes it has just written.
                    for (int i = 0; i < length; i++)
                    {
                        window[(to + i) & WindowMask] = window[(from + i) & WindowMask];
                    }
                }

                _produced += length;
            }

            if (_produced - _flushed >= FlushThreshold && !Flush())
            {
                return InflateStatus.OutputLimitExceeded;
            }
        }
    }

    private bool Flush()
    {
        long count = _produced - _flushed;
        if (count == 0)
        {
            return true;
        }

        if (_produced > _limit)
        {
            return false;
        }

        int start = (int)_flushed & WindowMask;
        int first = (int)Math.Min(count, WindowSize - start);
        Emit(_window.AsSpan(start, first));
        if (first < count)
        {
            Emit(_window.AsSpan(0, (int)count - first));
        }

        _flushed = _produced;
        return true;
    }

    private void Emit(ReadOnlySpan<byte> data)
    {
        _adler = Adler32.Update(_adler, data);
        _sink?.Invoke(data);
    }

    private void Refill()
    {
        while (_bitCount <= 56)
        {
            int next = _input.ReadByte();
            if (next < 0)
            {
                _inputExhausted = true;
                return;
            }

            _bits |= (ulong)(uint)next << _bitCount;
            _bitCount += 8;
        }
    }

    private bool TryReadBits(int count, out uint value)
    {
        if (_bitCount < count)
        {
            Refill();
            if (_bitCount < count)
            {
                value = 0;
                return false;
            }
        }

        value = TakeBits(count);
        return true;
    }

    private uint TakeBits(int count)
    {
        uint value = (uint)(_bits & ((1UL << count) - 1));
        DropBits(count);
        return value;
    }

    private void DropBits(int count)
    {
        _bits >>= count;
        _bitCount -= count;
    }

    private void SkipToByteBoundary() => DropBits(_bitCount & 7);

    // Running out of bits at the end of the source is truncation; anywhere else it is bad data.
    private InflateStatus Failure() => _inputExhausted ? InflateStatus.Truncated : InflateStatus.InvalidData;

    private static HuffmanTable BuildFixedLiterals()
    {
        Span<byte> lengths = stackalloc byte[288];
        lengths[..144].Fill(8);
        lengths[144..256].Fill(9);
        lengths[256..280].Fill(7);
        lengths[280..].Fill(8);
        var table = new HuffmanTable(288);
        table.Build(lengths, allowSingleCode: false);
        return table;
    }

    private static HuffmanTable BuildFixedDistances()
    {
        Span<byte> lengths = stackalloc byte[32];
        lengths.Fill(5);
        var table = new HuffmanTable(32);
        table.Build(lengths, allowSingleCode: false);
        return table;
    }
}
