// Ported from OpenRPF9 (https://github.com/shrewbrewsh/OpenRPF9), MIT licence,
// Copyright (c) 2026 ShrewBrew. See THIRD-PARTY-NOTICES.md.
// Changed: outputs linear floats instead of tone-mapped bytes; tone mapping is done separately.

namespace Angel9.Formats.Textures;

/// <summary>BC6H: half-float RGB, 14 modes, one or two subsets, 4x4 texels per 16-byte block.</summary>
internal static class Bc6HDecoder
{
    // Per mode: endpoint bits, then the delta bits of red, green and blue.
    private static readonly int[] EndpointBits = [10, 7, 11, 11, 11, 9, 8, 8, 8, 6, 10, 11, 12, 16];
    private static readonly int[] DeltaRed = [5, 6, 5, 4, 4, 5, 6, 5, 5, 6, 10, 9, 8, 4];
    private static readonly int[] DeltaGreen = [5, 6, 4, 5, 4, 5, 5, 6, 5, 6, 10, 9, 8, 4];
    private static readonly int[] DeltaBlue = [5, 6, 4, 4, 5, 5, 5, 5, 6, 6, 10, 9, 8, 4];

    /// <summary>Decodes one block into 16 RGB triples of linear floats. A reserved mode gives black.</summary>
    public static void DecodeBlock(ReadOnlySpan<byte> block, Span<float> rgb, bool signed)
    {
        var bits = new BlockBits(block);
        Span<int> r = stackalloc int[4];
        Span<int> g = stackalloc int[4];
        Span<int> b = stackalloc int[4];
        int partition = 0;
        int code = bits.Read(2);
        if (code > 1)
        {
            code |= bits.Read(3) << 2;
        }

        int mode = ReadEndpoints(ref bits, code, r, g, b, ref partition);
        if (mode < 0)
        {
            rgb[..48].Clear();
            return;
        }

        bool twoSubsets = mode < 10;
        int endpointBits = EndpointBits[mode];
        int endpointCount = twoSubsets ? 4 : 2;

        if (signed)
        {
            r[0] = ExtendSign(r[0], endpointBits);
            g[0] = ExtendSign(g[0], endpointBits);
            b[0] = ExtendSign(b[0], endpointBits);
        }

        // Modes 9 and 10 store every endpoint in full; the others store deltas from the first.
        bool transformed = mode is not (9 or 10);
        if (transformed || signed)
        {
            for (int i = 1; i < endpointCount; i++)
            {
                r[i] = ExtendSign(r[i], DeltaRed[mode]);
                g[i] = ExtendSign(g[i], DeltaGreen[mode]);
                b[i] = ExtendSign(b[i], DeltaBlue[mode]);
            }
        }

        if (transformed)
        {
            for (int i = 1; i < endpointCount; i++)
            {
                r[i] = InverseTransform(r[i], r[0], endpointBits, signed);
                g[i] = InverseTransform(g[i], g[0], endpointBits, signed);
                b[i] = InverseTransform(b[i], b[0], endpointBits, signed);
            }
        }

        for (int i = 0; i < endpointCount; i++)
        {
            r[i] = Unquantize(r[i], endpointBits, signed);
            g[i] = Unquantize(g[i], endpointBits, signed);
            b[i] = Unquantize(b[i], endpointBits, signed);
        }

        int[] weights = twoSubsets ? Bc7Decoder.Weights3 : Bc7Decoder.Weights4;
        int indexBits = twoSubsets ? 3 : 4;
        for (int texel = 0; texel < 16; texel++)
        {
            int subset = twoSubsets ? Bc7Partitions.Subset(2, partition, texel) : (texel == 0 ? 0x80 : 0);
            int index = bits.Read((subset & 0x80) != 0 ? indexBits - 1 : indexBits);
            int e = (subset & 1) * 2;
            rgb[texel * 3] = ToFloat(Bc7Decoder.Interpolate(r[e], r[e + 1], weights, index), signed);
            rgb[(texel * 3) + 1] = ToFloat(Bc7Decoder.Interpolate(g[e], g[e + 1], weights, index), signed);
            rgb[(texel * 3) + 2] = ToFloat(Bc7Decoder.Interpolate(b[e], b[e + 1], weights, index), signed);
        }
    }

    /// <summary>Reads the mode's endpoint bits. Returns the mode number 0–13, or -1 if reserved.</summary>
    private static int ReadEndpoints(ref BlockBits bits, int code, Span<int> r, Span<int> g, Span<int> b, ref int partition)
    {
        switch (code)
        {
            case 0x00:
                g[2] |= bits.Read(1) << 4; b[2] |= bits.Read(1) << 4; b[3] |= bits.Read(1) << 4;
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(5); g[3] |= bits.Read(1) << 4; g[2] |= bits.Read(4);
                g[1] |= bits.Read(5); b[3] |= bits.Read(1); g[3] |= bits.Read(4);
                b[1] |= bits.Read(5); b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4);
                r[2] |= bits.Read(5); b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(5);
                b[3] |= bits.Read(1) << 3; partition = bits.Read(5);
                return 0;
            case 0x01:
                g[2] |= bits.Read(1) << 5; g[3] |= bits.Read(1) << 4; g[3] |= bits.Read(1) << 5;
                r[0] |= bits.Read(7); b[3] |= bits.Read(1); b[3] |= bits.Read(1) << 1;
                b[2] |= bits.Read(1) << 4; g[0] |= bits.Read(7); b[2] |= bits.Read(1) << 5;
                b[3] |= bits.Read(1) << 2; g[2] |= bits.Read(1) << 4; b[0] |= bits.Read(7);
                b[3] |= bits.Read(1) << 3; b[3] |= bits.Read(1) << 5; b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(6); g[2] |= bits.Read(4); g[1] |= bits.Read(6);
                g[3] |= bits.Read(4); b[1] |= bits.Read(6); b[2] |= bits.Read(4);
                r[2] |= bits.Read(6); r[3] |= bits.Read(6); partition = bits.Read(5);
                return 1;
            case 0x02:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(5); r[0] |= bits.Read(1) << 10; g[2] |= bits.Read(4);
                g[1] |= bits.Read(4); g[0] |= bits.Read(1) << 10; b[3] |= bits.Read(1);
                g[3] |= bits.Read(4); b[1] |= bits.Read(4); b[0] |= bits.Read(1) << 10;
                b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4); r[2] |= bits.Read(5);
                b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(5); b[3] |= bits.Read(1) << 3;
                partition = bits.Read(5);
                return 2;
            case 0x06:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(4); r[0] |= bits.Read(1) << 10; g[3] |= bits.Read(1) << 4;
                g[2] |= bits.Read(4); g[1] |= bits.Read(5); g[0] |= bits.Read(1) << 10;
                g[3] |= bits.Read(4); b[1] |= bits.Read(4); b[0] |= bits.Read(1) << 10;
                b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4); r[2] |= bits.Read(4);
                b[3] |= bits.Read(1); b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(4);
                g[2] |= bits.Read(1) << 4; b[3] |= bits.Read(1) << 3; partition = bits.Read(5);
                return 3;
            case 0x0A:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(4); r[0] |= bits.Read(1) << 10; b[2] |= bits.Read(1) << 4;
                g[2] |= bits.Read(4); g[1] |= bits.Read(4); g[0] |= bits.Read(1) << 10;
                b[3] |= bits.Read(1); g[3] |= bits.Read(4); b[1] |= bits.Read(5);
                b[0] |= bits.Read(1) << 10; b[2] |= bits.Read(4); r[2] |= bits.Read(4);
                b[3] |= bits.Read(1) << 1; b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(4);
                b[3] |= bits.Read(1) << 4; b[3] |= bits.Read(1) << 3; partition = bits.Read(5);
                return 4;
            case 0x0E:
                r[0] |= bits.Read(9); b[2] |= bits.Read(1) << 4; g[0] |= bits.Read(9);
                g[2] |= bits.Read(1) << 4; b[0] |= bits.Read(9); b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(5); g[3] |= bits.Read(1) << 4; g[2] |= bits.Read(4);
                g[1] |= bits.Read(5); b[3] |= bits.Read(1); g[3] |= bits.Read(4);
                b[1] |= bits.Read(5); b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4);
                r[2] |= bits.Read(5); b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(5);
                b[3] |= bits.Read(1) << 3; partition = bits.Read(5);
                return 5;
            case 0x12:
                r[0] |= bits.Read(8); g[3] |= bits.Read(1) << 4; b[2] |= bits.Read(1) << 4;
                g[0] |= bits.Read(8); b[3] |= bits.Read(1) << 2; g[2] |= bits.Read(1) << 4;
                b[0] |= bits.Read(8); b[3] |= bits.Read(1) << 3; b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(6); g[2] |= bits.Read(4); g[1] |= bits.Read(5);
                b[3] |= bits.Read(1); g[3] |= bits.Read(4); b[1] |= bits.Read(5);
                b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4); r[2] |= bits.Read(6);
                r[3] |= bits.Read(6); partition = bits.Read(5);
                return 6;
            case 0x16:
                r[0] |= bits.Read(8); b[3] |= bits.Read(1); b[2] |= bits.Read(1) << 4;
                g[0] |= bits.Read(8); g[2] |= bits.Read(1) << 5; g[2] |= bits.Read(1) << 4;
                b[0] |= bits.Read(8); g[3] |= bits.Read(1) << 5; b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(5); g[3] |= bits.Read(1) << 4; g[2] |= bits.Read(4);
                g[1] |= bits.Read(6); g[3] |= bits.Read(4); b[1] |= bits.Read(5);
                b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(4); r[2] |= bits.Read(5);
                b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(5); b[3] |= bits.Read(1) << 3;
                partition = bits.Read(5);
                return 7;
            case 0x1A:
                r[0] |= bits.Read(8); b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(1) << 4;
                g[0] |= bits.Read(8); b[2] |= bits.Read(1) << 5; g[2] |= bits.Read(1) << 4;
                b[0] |= bits.Read(8); b[3] |= bits.Read(1) << 5; b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(5); g[3] |= bits.Read(1) << 4; g[2] |= bits.Read(4);
                g[1] |= bits.Read(5); b[3] |= bits.Read(1); g[3] |= bits.Read(4);
                b[1] |= bits.Read(6); b[2] |= bits.Read(4); r[2] |= bits.Read(5);
                b[3] |= bits.Read(1) << 2; r[3] |= bits.Read(5); b[3] |= bits.Read(1) << 3;
                partition = bits.Read(5);
                return 8;
            case 0x1E:
                r[0] |= bits.Read(6); g[3] |= bits.Read(1) << 4; b[3] |= bits.Read(1);
                b[3] |= bits.Read(1) << 1; b[2] |= bits.Read(1) << 4; g[0] |= bits.Read(6);
                g[2] |= bits.Read(1) << 5; b[2] |= bits.Read(1) << 5; b[3] |= bits.Read(1) << 2;
                g[2] |= bits.Read(1) << 4; b[0] |= bits.Read(6); g[3] |= bits.Read(1) << 5;
                b[3] |= bits.Read(1) << 3; b[3] |= bits.Read(1) << 5; b[3] |= bits.Read(1) << 4;
                r[1] |= bits.Read(6); g[2] |= bits.Read(4); g[1] |= bits.Read(6);
                g[3] |= bits.Read(4); b[1] |= bits.Read(6); b[2] |= bits.Read(4);
                r[2] |= bits.Read(6); r[3] |= bits.Read(6); partition = bits.Read(5);
                return 9;
            case 0x03:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(10); g[1] |= bits.Read(10); b[1] |= bits.Read(10);
                return 10;
            case 0x07:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(9); r[0] |= bits.Read(1) << 10; g[1] |= bits.Read(9);
                g[0] |= bits.Read(1) << 10; b[1] |= bits.Read(9); b[0] |= bits.Read(1) << 10;
                return 11;
            case 0x0B:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(8); r[0] |= bits.ReadReversed(2) << 10; g[1] |= bits.Read(8);
                g[0] |= bits.ReadReversed(2) << 10; b[1] |= bits.Read(8); b[0] |= bits.ReadReversed(2) << 10;
                return 12;
            case 0x0F:
                r[0] |= bits.Read(10); g[0] |= bits.Read(10); b[0] |= bits.Read(10);
                r[1] |= bits.Read(4); r[0] |= bits.ReadReversed(6) << 10; g[1] |= bits.Read(4);
                g[0] |= bits.ReadReversed(6) << 10; b[1] |= bits.Read(4); b[0] |= bits.ReadReversed(6) << 10;
                return 13;
            default:
                return -1;
        }
    }

    /// <summary>The mode codes of modes 0–13: two bits for modes 0 and 1, five for the rest.</summary>
    internal static ReadOnlySpan<byte> ModeCodes => [0x00, 0x01, 0x02, 0x06, 0x0A, 0x0E, 0x12, 0x16, 0x1A, 0x1E, 0x03, 0x07, 0x0B, 0x0F];

    internal static int ModeBits(int mode) => mode < 2 ? 2 : 5;

    /// <summary>Bits of the first endpoint (w) of a mode.</summary>
    internal static int EndpointBitsOf(int mode) => EndpointBits[mode];

    /// <summary>Bits of the other endpoints (x, y, z) of a mode in channel 0, 1 or 2.</summary>
    internal static int DeltaBitsOf(int mode, int channel) => channel switch
    {
        0 => DeltaRed[mode],
        1 => DeltaGreen[mode],
        _ => DeltaBlue[mode],
    };

    /// <summary>
    /// Where a mode keeps each bit of its endpoints and partition: (block bit, field, field bit),
    /// field = endpoint × 3 + channel (endpoints w, x, y, z as the reader numbers them), or 12
    /// for the partition. Found by reading blocks with a single bit set, so writing a block this
    /// way gives exactly what <see cref="DecodeBlock"/> reads back.
    /// </summary>
    internal static IReadOnlyList<(int BlockBit, int Field, int FieldBit)> Layout(int mode) => Layouts[mode];

    private static readonly (int BlockBit, int Field, int FieldBit)[][] Layouts = [.. Enumerable.Range(0, 14).Select(ProbeLayout)];

    private static (int BlockBit, int Field, int FieldBit)[] ProbeLayout(int mode)
    {
        var layout = new List<(int, int, int)>();
        byte[] block = new byte[16];
        int[] r = new int[4], g = new int[4], b = new int[4];
        for (int bit = ModeBits(mode); bit < 128; bit++)
        {
            Array.Clear(block);
            block[0] = ModeCodes[mode];
            block[bit / 8] |= (byte)(1 << (bit % 8));
            Array.Clear(r);
            Array.Clear(g);
            Array.Clear(b);
            var bits = new BlockBits(block);
            int code = bits.Read(2);
            if (code > 1)
            {
                code |= bits.Read(3) << 2;
            }

            int partition = 0;
            ReadEndpoints(ref bits, code, r, g, b, ref partition);
            for (int field = 0; field < 12; field++)
            {
                int value = (field % 3) switch { 0 => r[field / 3], 1 => g[field / 3], _ => b[field / 3] };
                if (value != 0)
                {
                    layout.Add((bit, field, System.Numerics.BitOperations.Log2((uint)value)));
                }
            }

            if (partition != 0)
            {
                layout.Add((bit, 12, System.Numerics.BitOperations.Log2((uint)partition)));
            }
        }

        return [.. layout];
    }

    private static int ExtendSign(int value, int bits) => (value << (32 - bits)) >> (32 - bits);

    private static int InverseTransform(int value, int anchor, int bits, bool signed)
    {
        value = (value + anchor) & ((1 << bits) - 1);
        return signed ? ExtendSign(value, bits) : value;
    }

    private static int Unquantize(int value, int bits, bool signed)
    {
        if (!signed)
        {
            if (bits >= 15)
            {
                return value;
            }

            return value == 0 ? 0 : value == (1 << bits) - 1 ? 0xFFFF : ((value << 16) + 0x8000) >> bits;
        }

        if (bits >= 16)
        {
            return value;
        }

        bool negative = value < 0;
        value = Math.Abs(value);
        int result = value == 0 ? 0 : value >= (1 << (bits - 1)) - 1 ? 0x7FFF : ((value << 15) + 0x4000) >> (bits - 1);
        return negative ? -result : result;
    }

    /// <summary>The final scaling to half-float bits, read as a float.</summary>
    private static float ToFloat(int value, bool signed)
    {
        ushort half;
        if (!signed)
        {
            half = (ushort)((value * 31) >> 6);
        }
        else
        {
            value = value < 0 ? -(((-value) * 31) >> 5) : (value * 31) >> 5;
            half = value < 0 ? (ushort)(0x8000 | -value) : (ushort)value;
        }

        return (float)BitConverter.UInt16BitsToHalf(half);
    }
}
