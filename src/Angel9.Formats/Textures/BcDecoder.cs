using System.Buffers.Binary;

namespace Angel9.Formats.Textures;

/// <summary>
/// Decoders for the classic block-compressed formats BC1 to BC5, written from the public
/// Direct3D format description. Each block covers 4x4 texels; output is RGBA, 8 bits per channel.
/// </summary>
internal static class BcDecoder
{
    /// <summary>Decodes one BC1 colour block into 16 RGBA texels.</summary>
    /// <param name="alwaysFourColours">BC2 and BC3 colour blocks never use the three-colour mode.</param>
    public static void DecodeColourBlock(ReadOnlySpan<byte> block, Span<byte> rgba, bool alwaysFourColours)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block);
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);
        uint indices = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);

        Span<byte> palette = stackalloc byte[16];
        Expand565(c0, palette[..4]);
        Expand565(c1, palette[4..8]);
        if (c0 > c1 || alwaysFourColours)
        {
            for (int c = 0; c < 3; c++)
            {
                palette[8 + c] = (byte)(((2 * palette[c]) + palette[4 + c] + 1) / 3);
                palette[12 + c] = (byte)((palette[c] + (2 * palette[4 + c]) + 1) / 3);
            }

            palette[11] = 255;
            palette[15] = 255;
        }
        else
        {
            for (int c = 0; c < 3; c++)
            {
                palette[8 + c] = (byte)((palette[c] + palette[4 + c] + 1) / 2);
            }

            palette[11] = 255;
            palette[12..16].Clear(); // transparent black
        }

        for (int i = 0; i < 16; i++)
        {
            int index = (int)((indices >> (2 * i)) & 3);
            palette.Slice(index * 4, 4).CopyTo(rgba.Slice(i * 4, 4));
        }
    }

    /// <summary>Decodes a BC4-style block (two endpoints, 3-bit indices) into 16 values.</summary>
    public static void DecodeAlphaBlock(ReadOnlySpan<byte> block, Span<byte> values, bool signed)
    {
        Span<int> palette = stackalloc int[8];
        int a0 = signed ? Math.Max(-127, (int)(sbyte)block[0]) : block[0];
        int a1 = signed ? Math.Max(-127, (int)(sbyte)block[1]) : block[1];
        palette[0] = a0;
        palette[1] = a1;
        if (a0 > a1)
        {
            for (int i = 1; i <= 6; i++)
            {
                palette[i + 1] = Divide(((7 - i) * a0) + (i * a1), 7);
            }
        }
        else
        {
            for (int i = 1; i <= 4; i++)
            {
                palette[i + 1] = Divide(((5 - i) * a0) + (i * a1), 5);
            }

            palette[6] = signed ? -127 : 0;
            palette[7] = signed ? 127 : 255;
        }

        ulong bits = 0;
        for (int i = 0; i < 6; i++)
        {
            bits |= (ulong)block[2 + i] << (8 * i);
        }

        for (int i = 0; i < 16; i++)
        {
            int value = palette[(int)((bits >> (3 * i)) & 7)];
            values[i] = signed ? SignedToByte(value) : (byte)value;
        }
    }

    /// <summary>BC2's explicit alpha: 4 bits per texel, expanded to 8.</summary>
    public static void DecodeExplicitAlpha(ReadOnlySpan<byte> block, Span<byte> values)
    {
        for (int i = 0; i < 16; i++)
        {
            int nibble = (block[i / 2] >> (4 * (i & 1))) & 0xF;
            values[i] = (byte)(nibble * 17);
        }
    }

    /// <summary>Maps a signed normalised value in [-127, 127] to [0, 255].</summary>
    public static byte SignedToByte(int value) => (byte)((((Math.Clamp(value, -127, 127) + 127) * 255) + 127) / 254);

    private static int Divide(int value, int divisor) =>
        value >= 0 ? (value + (divisor / 2)) / divisor : -((-value + (divisor / 2)) / divisor);

    private static void Expand565(ushort colour, Span<byte> rgba)
    {
        int r = (colour >> 11) & 0x1F;
        int g = (colour >> 5) & 0x3F;
        int b = colour & 0x1F;
        rgba[0] = (byte)((r << 3) | (r >> 2));
        rgba[1] = (byte)((g << 2) | (g >> 4));
        rgba[2] = (byte)((b << 3) | (b >> 2));
        rgba[3] = 255;
    }
}
