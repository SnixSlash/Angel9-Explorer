// BC6H and BC7 decoding is ported from OpenRPF9 (https://github.com/shrewbrewsh/OpenRPF9),
// MIT licence, Copyright (c) 2026 ShrewBrew. See THIRD-PARTY-NOTICES.md.
// Changed: endpoint expansion now replicates high bits into the low bits as the format
// requires (OpenRPF9 left them zero, so full intensity came out as 248 or 254).

using System.Buffers.Binary;

namespace Angel9.Formats.Textures;

/// <summary>Reads a 128-bit block from its least significant bit up.</summary>
internal struct BlockBits(ReadOnlySpan<byte> block)
{
    private ulong _low = BinaryPrimitives.ReadUInt64LittleEndian(block);
    private ulong _high = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);

    public int Read(int bits)
    {
        if (bits <= 0)
        {
            return 0;
        }

        ulong mask = (1UL << bits) - 1;
        int value = (int)(_low & mask);
        _low = (_low >> bits) | ((_high & mask) << (64 - bits));
        _high >>= bits;
        return value;
    }

    /// <summary>Reads bits stored most significant first.</summary>
    public int ReadReversed(int bits)
    {
        int value = Read(bits);
        int result = 0;
        for (int i = 0; i < bits; i++)
        {
            result = (result << 1) | ((value >> i) & 1);
        }

        return result;
    }
}

/// <summary>BC7: eight modes of one to three colour subsets, 4x4 texels per 16-byte block.</summary>
internal static class Bc7Decoder
{
    internal static readonly int[] Weights2 = [0, 21, 43, 64];
    internal static readonly int[] Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    internal static readonly int[] Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static readonly int[] ColourBits = [4, 6, 5, 7, 5, 7, 7, 5];
    private static readonly int[] AlphaBits = [0, 0, 0, 0, 6, 8, 7, 5];

    /// <summary>Decodes one block into 16 RGBA texels. A reserved mode gives transparent black.</summary>
    public static void DecodeBlock(ReadOnlySpan<byte> block, Span<byte> rgba)
    {
        var bits = new BlockBits(block);
        int mode = 0;
        while (mode < 8 && bits.Read(1) == 0)
        {
            mode++;
        }

        if (mode == 8)
        {
            rgba[..64].Clear();
            return;
        }

        int subsets = 1;
        int partition = 0;
        int rotation = 0;
        int indexSelection = 0;
        if (mode is 0 or 1 or 2 or 3 or 7)
        {
            subsets = mode is 0 or 2 ? 3 : 2;
            partition = bits.Read(mode == 0 ? 4 : 6);
        }

        if (mode is 4 or 5)
        {
            rotation = bits.Read(2);
            if (mode == 4)
            {
                indexSelection = bits.Read(1);
            }
        }

        int endpointCount = subsets * 2;
        int colourBits = ColourBits[mode];
        int alphaBits = AlphaBits[mode];
        Span<int> endpoints = stackalloc int[6 * 4]; // [endpoint * 4 + channel]
        for (int c = 0; c < 3; c++)
        {
            for (int e = 0; e < endpointCount; e++)
            {
                endpoints[(e * 4) + c] = bits.Read(colourBits);
            }
        }

        if (alphaBits > 0)
        {
            for (int e = 0; e < endpointCount; e++)
            {
                endpoints[(e * 4) + 3] = bits.Read(alphaBits);
            }
        }

        bool hasPBits = ((0xCB >> mode) & 1) != 0; // modes 0, 1, 3, 6, 7
        if (hasPBits)
        {
            for (int i = 0; i < endpointCount * 4; i++)
            {
                endpoints[i] <<= 1;
            }

            if (mode == 1)
            {
                // One shared P-bit per subset.
                int p0 = bits.Read(1);
                int p1 = bits.Read(1);
                for (int c = 0; c < 3; c++)
                {
                    endpoints[c] |= p0;
                    endpoints[4 + c] |= p0;
                    endpoints[8 + c] |= p1;
                    endpoints[12 + c] |= p1;
                }
            }
            else
            {
                for (int e = 0; e < endpointCount; e++)
                {
                    int p = bits.Read(1);
                    for (int c = 0; c < 4; c++)
                    {
                        endpoints[(e * 4) + c] |= p;
                    }
                }
            }
        }

        int extra = hasPBits ? 1 : 0;
        for (int e = 0; e < endpointCount; e++)
        {
            for (int c = 0; c < 3; c++)
            {
                endpoints[(e * 4) + c] = Expand(endpoints[(e * 4) + c], colourBits + extra);
            }

            endpoints[(e * 4) + 3] = alphaBits == 0 ? 255 : Expand(endpoints[(e * 4) + 3], alphaBits + extra);
        }

        int indexBits = mode is 0 or 1 ? 3 : mode == 6 ? 4 : 2;
        int secondaryBits = mode == 4 ? 3 : mode == 5 ? 2 : 0;
        int[] weights = indexBits == 2 ? Weights2 : indexBits == 3 ? Weights3 : Weights4;
        int[] secondaryWeights = secondaryBits == 2 ? Weights2 : Weights3;

        Span<int> indices = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            int subset = Bc7Partitions.Subset(subsets, partition, i);
            indices[i] = bits.Read((subset & 0x80) != 0 ? indexBits - 1 : indexBits);
        }

        for (int i = 0; i < 16; i++)
        {
            int subset = Bc7Partitions.Subset(subsets, partition, i);
            int e = (subset & 3) * 2 * 4;
            int index = indices[i];
            int r, g, b, a;
            if (secondaryBits == 0)
            {
                r = Interpolate(endpoints[e], endpoints[e + 4], weights, index);
                g = Interpolate(endpoints[e + 1], endpoints[e + 5], weights, index);
                b = Interpolate(endpoints[e + 2], endpoints[e + 6], weights, index);
                a = Interpolate(endpoints[e + 3], endpoints[e + 7], weights, index);
            }
            else
            {
                int secondary = bits.Read(i == 0 ? secondaryBits - 1 : secondaryBits);
                (int[] colourWeights, int colourIndex, int[] alphaWeights, int alphaIndex) = indexSelection == 0
                    ? (weights, index, secondaryWeights, secondary)
                    : (secondaryWeights, secondary, weights, index);
                r = Interpolate(endpoints[e], endpoints[e + 4], colourWeights, colourIndex);
                g = Interpolate(endpoints[e + 1], endpoints[e + 5], colourWeights, colourIndex);
                b = Interpolate(endpoints[e + 2], endpoints[e + 6], colourWeights, colourIndex);
                a = Interpolate(endpoints[e + 3], endpoints[e + 7], alphaWeights, alphaIndex);
            }

            switch (rotation)
            {
                case 1: (a, r) = (r, a); break;
                case 2: (a, g) = (g, a); break;
                case 3: (a, b) = (b, a); break;
            }

            rgba[i * 4] = (byte)r;
            rgba[(i * 4) + 1] = (byte)g;
            rgba[(i * 4) + 2] = (byte)b;
            rgba[(i * 4) + 3] = (byte)a;
        }
    }

    internal static int Interpolate(int a, int b, int[] weights, int index) =>
        ((a * (64 - weights[index])) + (b * weights[index]) + 32) >> 6;

    /// <summary>Widens an n-bit value to 8 bits by repeating its top bits in the gap.</summary>
    private static int Expand(int value, int bits)
    {
        value <<= 8 - bits;
        return value | (value >> bits);
    }
}
